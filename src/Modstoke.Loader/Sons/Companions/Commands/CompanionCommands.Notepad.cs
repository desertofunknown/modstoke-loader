// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Gameplay;
using UnityEngine;

namespace Modstoke.Sons
{
    // The game's own notepad passes the same policy chain. A joined player's notepad order arrives as a Bolt event,
    // which ServerCompanions.Receiving shows before the game handles it. Single player and a listen host's own notepad
    // never send one: Robby.LocalPlayerGiveOrdersFromTactipad calls ServerGiveOrders directly (see the day-1 read), so
    // that call is gated while the local notepad is closing. Equip is decided a step earlier, when the notepad closes,
    // because a refused Equip must not open the grab bag either.
    public static partial class CompanionCommands
    {
        private const float GrabBagMetres = 4f;
        private static readonly List<(ulong Companion, PlayerKey Player, Transform From)> PendingRefusals = new();
        private static readonly Dictionary<Guid, ulong> PendingEquips = new();
        [ThreadStatic] private static IntPtr _localPad, _padRefused, _padApproved;
        [ThreadStatic] private static Giver _padGiver;
        private static Giver _remotePad;
        private static int _remotePadFrame = -1;
        private static string _padState = "not installed";

        /// <summary>On the authority: a player helped an injured Kelvin up (the game's <c>ServerHelpUp</c>).</summary>
        public static event Action<PlayerKey, ulong> HelpedUp;

        internal static void Install(HarmonySupportSnapshot support, Action<string> warning)
        {
            if (_installed) return;
            _installed = true;
            try
            {
                StartNet();
                ServerCompanions.Receiving += OnReceiving;
                ServerCompanions.Observed += OnObserved;
                Gameplay.GameClock.Stepped += _ => DrainRefusals();
                Gameplay.GameClock.Jumped += _ => DrainRefusals();
                HookLanguages();
                ServerHosting.RegisterCommand("companions.sdk", "companions.sdk: the Loader's companion commands: policies, companions "
                    + "loaded here, who gave their orders, and open queues.", _ => ServerHostReply.Ok(null, string.Join("\n", Lines())));
                InputBindings.RegisterArbitrationCommand();
            }
            catch (Exception error)
            {
                warning?.Invoke("Companion commands did not start: " + error.Message);
                return;
            }
            if (support?.SafeForHarmonyPatches != true)
            {
                _padState = "off: native patches are unavailable";
                warning?.Invoke("Companion commands run without native hooks: " + (support?.Detail ?? "Harmony is unavailable.")
                    + " Kelvin is not found and notepad orders are not checked.");
                return;
            }
            var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-companion-commands");
            try
            {
                Patch(harmony, typeof(Robby), nameof(Robby.Start), Type.EmptyTypes, null, nameof(AfterStart));
                Patch(harmony, typeof(Robby), nameof(Robby.OnDestroy), Type.EmptyTypes, nameof(BeforeDestroy), null);
                Patch(harmony, typeof(Robby), nameof(Robby.ServerHelpUp), new[] { typeof(Transform) }, nameof(BeforeHelpUp), null);
            }
            catch (Exception error)
            {
                warning?.Invoke("Companion commands could not find Kelvin's component: " + error.Message);
            }
            try
            {
                Patch(harmony, typeof(Robby), nameof(Robby.OnLocalPlayerGiveOrderFinished), Type.EmptyTypes, nameof(BeforePadFinished), null);
                Patch(harmony, typeof(Robby), nameof(Robby.LocalPlayerGiveOrdersFromTactipad), Type.EmptyTypes, nameof(BeforePadOrders), null,
                    nameof(AfterPadOrders));
                Patch(harmony, typeof(Robby), nameof(Robby.ServerGiveOrders),
                    new[] { typeof(Robby.OrderType), typeof(int), typeof(int), typeof(Transform) }, nameof(BeforeServerGiveOrders), null);
                _padState = "on";
            }
            catch (Exception error)
            {
                // The wheel and joined players' notepads are still checked; this machine's own notepad is not.
                _padState = "off: " + error.Message;
                warning?.Invoke("The local notepad gate for Kelvin was not installed; only the wheel is gated here: " + error.Message);
            }
            InputAllocations.Install(harmony, warning);
        }

        private static void Patch(HarmonyLib.Harmony harmony, Type type, string name, Type[] args, string prefix, string postfix,
            string finalizer = null)
        {
            var method = AccessTools.Method(type, name, args) ?? throw new MissingMethodException(type.FullName, name);
            HarmonyMethod Hook(string hook) => hook == null ? null : new HarmonyMethod(typeof(CompanionCommands).GetMethod(hook,
                BindingFlags.NonPublic | BindingFlags.Static));
            harmony.Patch(method, prefix: Hook(prefix), postfix: Hook(postfix), finalizer: Hook(finalizer));
        }

        private static void AfterStart(Robby __instance)
        {
            try { Track(__instance); }
            catch (Exception error) { Report("tracking", error); }
        }

        private static void BeforeDestroy(Robby __instance)
        {
            try { Forget(__instance); }
            catch (Exception error) { Report("tracking", error); }
        }

        private static void BeforeHelpUp(Robby __instance, Transform __0)
        {
            try
            {
                if (HelpedUp == null || !GameplayAuthority.IsAuthority || !Alive(__instance)
                    || __instance._injuredState != Robby.InjuredState.Injured || !TryKeyOf(__0, out var player)) return;
                Track(__instance);
                Raise(HelpedUp, player, IdOf(__instance));
            }
            catch (Exception error) { Report("help up", error); }
        }

        private static void Raise(Action<PlayerKey, ulong> handlers, PlayerKey player, ulong companion)
        {
            foreach (var handler in Delegate.EnumerateInvocationList(handlers))
            {
                try { handler(player, companion); }
                catch (Exception error) { GameplayRuntime.ReportHandler("companion commands", error); }
            }
        }

        // The local notepad closing with Equip chosen. Refused, it closes as for any other order, so no grab bag opens.
        private static bool BeforePadFinished(Robby __instance)
        {
            _padRefused = IntPtr.Zero;
            try
            {
                if (!GameplayAuthority.IsAuthority || Policies.Count == 0 || !Alive(__instance)) return true;
                var pad = __instance._tactiPad;
                if (!Alive(pad) || pad.GetSelection(0) != (int)Robby.OrderType.Equip) return true;
                var verdict = CheckLocalPad(__instance, CompanionOrder.Equip, 0, 0, out var known, out var sender);
                if (verdict.Allowed)
                {
                    _padApproved = __instance.Pointer;
                    return true;
                }
                // Kept until the closing notepad asks for its orders, which skips them; the next close starts afresh.
                _padRefused = __instance.Pointer;
                var dying = Alive(__instance._actor) && __instance._actor.IsDying();
                __instance.LocalPlayerCloseTactipad(dying ? Robby.PadState.Cancelling : Robby.PadState.GivingNote);
                RefuseLocalPad(known, sender, verdict.ReasonKey);
                return false;
            }
            catch (Exception error)
            {
                _padRefused = IntPtr.Zero;
                Report("notepad", error);
                return true;
            }
        }

        private static bool BeforePadOrders(Robby __instance)
        {
            if (__instance != null && _padRefused == __instance.Pointer)
            {
                _padRefused = IntPtr.Zero;
                return false;
            }
            _localPad = __instance?.Pointer ?? IntPtr.Zero;
            return true;
        }

        private static Exception AfterPadOrders(Exception __exception)
        {
            _localPad = IntPtr.Zero;
            _padApproved = IntPtr.Zero;
            _padGiver = null;
            return __exception;
        }

        // Only while the local notepad is closing: our own calls, queued jobs and joined players' orders pass untouched.
        private static bool BeforeServerGiveOrders(Robby __instance, Robby.OrderType __0, int __1, int __2, Transform __3)
        {
            if (_running || __instance == null || _localPad != __instance.Pointer) return true;
            try
            {
                if (!GameplayAuthority.IsAuthority) return true;
                var order = (CompanionOrder)__0;
                if (_padApproved == __instance.Pointer)
                {
                    _padApproved = IntPtr.Zero;
                    _padGiver = LocalGiver(order);
                    return true;
                }
                if (Policies.Count == 0)
                {
                    _padGiver = LocalGiver(order);
                    return true;
                }
                var verdict = CheckLocalPad(__instance, order, __1, __2, out var known, out var sender);
                if (verdict.Allowed)
                {
                    _padGiver = LocalGiver(order);
                    return true;
                }
                RefuseLocalPad(known, sender, verdict.ReasonKey, __3);
                return false;
            }
            catch (Exception error)
            {
                Report("notepad", error);
                return true;
            }
        }

        private static Giver LocalGiver(CompanionOrder order) => GameplayAuthority.TryGetLocalKey(out var key)
            ? new Giver { Player = key, Order = order, Kind = GiverKind.LocalOrder, At = Time.unscaledTime } : null;

        private static CompanionVerdict CheckLocalPad(Robby robby, CompanionOrder order, int sub1, int sub2, out Known known, out Sender sender)
        {
            Track(robby);
            known = Find(IdOf(robby));
            sender = LocalSender();
            if (known == null || !sender.Key.IsValid) return CompanionVerdict.Allow();
            var command = new CompanionCommand(order, sub1, sub2, CompanionLane.Now, CompanionTarget.None, default, IdOf(known));
            return Check(new CompanionCheck(sender.Key, true, CompanionSource.Notepad, command, command.Companion), out _);
        }

        private static void RefuseLocalPad(Known known, in Sender sender, string reason, Transform from = null)
        {
            _refused++;
            RuntimeEntryPoint.LogSource?.LogInfo("Companions: notepad order from " + sender.Key + " refused: " + reason + ".");
            Raise(Answered, new CompanionAnswer(Guid.Empty, false, reason));
            Refuse(known, sender.Key, from ?? sender.Transform);
        }

        // A joined player's notepad order, inside the game's event dispatch. A vanilla player is asked about only through
        // the policies, which decide whether they apply to vanilla players at all. Kelvin's refusal waits for the next
        // clock step, outside the dispatch.
        private static void OnReceiving(CompanionRequest request)
        {
            try
            {
                if (request.RequestedEventType != (int)Robby.OrderEventType.GiveOrders
                    || request.RequestedOrderType is < 0 or > (int)Robby.OrderType.MaintainBase) return;
                var session = request.SourceSession;
                if (!GameplayAuthority.TryGetKey(session, out var player)) return;
                var known = Find(request.RequestedTargetNetworkId);
                if (known == null) return;
                var id = IdOf(known);
                var command = new CompanionCommand((CompanionOrder)request.RequestedOrderType, request.RequestedSubType1,
                    request.RequestedSubType2, CompanionLane.Now, CompanionTarget.None, default, id);
                var modstoke = RunsModstoke(session);
                var verdict = Policies.Count == 0 ? CompanionVerdict.Allow()
                    : Check(new CompanionCheck(player, modstoke, CompanionSource.Notepad, command, id), out _);
                if (verdict.Allowed)
                {
                    _remotePad = new Giver { Player = player, Order = command.Order, Kind = GiverKind.RemoteNotepad,
                        Session = request.SourceConnectionId, At = Time.unscaledTime };
                    _remotePadFrame = Time.frameCount;
                    return;
                }
                request.Reject();
                _refused++;
                RuntimeEntryPoint.LogSource?.LogInfo("Companions: notepad " + command.Order + " from " + player + " (session "
                    + request.SourceConnectionId + (modstoke ? "" : ", vanilla") + ") dropped: " + verdict.ReasonKey + ".");
                if (modstoke) Notice(player, verdict.ReasonKey);
                Transform from = null;
                if (ServerWorld.TryCapturePlayerBinding(session, out var binding, out _) && Alive(binding.Player)) from = binding.Player.transform;
                if (PendingRefusals.Count < 16) PendingRefusals.Add((id, player, from));
            }
            catch (Exception error)
            {
                // A failed check leaves the order to the game, as if nobody were listening.
                Report("notepad", error);
            }
        }

        private static Giver PadGiver(ulong companion)
        {
            if (_padGiver != null) return _padGiver;
            return _remotePad != null && _remotePadFrame == Time.frameCount && Find(companion) != null ? _remotePad : null;
        }

        // A client that ever showed a loader gets notices; the rest are vanilla players and receive nothing.
        private static bool RunsModstoke(ServerSession session)
        {
            try
            {
                var connection = ServerSessions.ResolveCurrent(session);
                return connection != null && ClientSignals.ShowsLoader(connection) == true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void DrainRefusals()
        {
            if (PendingRefusals.Count == 0) return;
            try
            {
                foreach (var (companion, player, from) in PendingRefusals)
                {
                    var known = Find(companion);
                    if (known != null) Refuse(known, player, from);
                }
            }
            finally { PendingRefusals.Clear(); }
        }

        // Equip brings Kelvin over; when he is already at hand the giver's own grab bag opens, as the notepad's does.
        private static void OpenGrabBagNear(Known known)
        {
            try
            {
                if (known == null || !Alive(known.Robby) || GameplayAuthority.IsDedicated) return;
                var player = TheForest.Utils.LocalPlayer.Transform;
                if (!Alive(player) || (player.position - known.Transform.position).sqrMagnitude > GrabBagMetres * GrabBagMetres) return;
                known.Robby.LocalPlayerOpenGrabBag();
            }
            catch (Exception error) { Report("grab bag", error); }
        }
    }
}
