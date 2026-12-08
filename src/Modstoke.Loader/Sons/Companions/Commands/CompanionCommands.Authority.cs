// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using global::Sons.Gameplay;
using UnityEngine;

namespace Modstoke.Sons
{
    // The authority's half: every order, from the wheel, the console or a notepad, passes the same checks and the same
    // policy chain before the game sees it. Now orders go straight to Robby.ServerGiveOrders; queued Get orders go to
    // CompanionJobs, which hands them to the game when Kelvin is idle. Finished follows the game's own completion
    // callback and names the player who gave the order.
    public static partial class CompanionCommands
    {
        /// <summary>The farthest a player may be from Kelvin to give him an order, in metres.</summary>
        public const float RangeMetres = 40f;
        private const double CommandsPerSecond = 2, CommandBurst = 2;
        private const int BaseQueue = 3, MaximumQueue = 8;
        // An order that ends sooner than this after starting failed rather than finished; one older than the memory
        // is no longer anyone's (the same limits RemoteFeeders keeps for joined players' notepad orders).
        private const float OrderSeconds = 5f, GiverMemory = 600f;
        private const string Prefix = GameplayNet.LoaderModule + ":companions.";
        internal const string RangeKey = Prefix + "range", InjuredKey = Prefix + "injured", BusyKey = Prefix + "busy",
            OrderKey = Prefix + "order", RateKey = Prefix + "rate", BoundKey = Prefix + "bound", NoneKey = Prefix + "none",
            QueueKey = Prefix + "queue", WorkingKey = Prefix + "working";

        private static readonly Dictionary<PlayerKey, Bucket> Buckets = new();
        private static readonly Dictionary<ulong, Giver> Givers = new();
        private static readonly Dictionary<PlayerKey, CompanionJobQueue> OpenQueues = new();
        // Our own call into the game, so the notepad gate doesn't check it again, and who it is for.
        [ThreadStatic] private static bool _running;
        [ThreadStatic] private static Giver _inFlight;
        private static bool _installed;
        private static long _accepted, _refused;

        private sealed class Bucket
        {
            internal double Tokens = CommandBurst;
            internal long Refilled = Environment.TickCount64;
        }

        private enum GiverKind : byte { LocalOrder, RemoteOrder, RemoteNotepad }

        private sealed class Giver
        {
            internal PlayerKey Player;
            internal CompanionOrder Order;
            internal GiverKind Kind;
            internal uint Session;
            internal CompanionOrderReference Reference;
            internal float At;
        }

        // Who an order is for: the local player, or a joined player as the server knows them.
        private readonly struct Sender
        {
            internal Sender(PlayerKey key, bool local, uint session, ServerSession source, Transform transform, bool modstoke)
            {
                Key = key;
                Local = local;
                Session = session;
                Source = source;
                Transform = transform;
                Modstoke = modstoke;
            }

            internal PlayerKey Key { get; }
            internal bool Local { get; }
            internal uint Session { get; }
            internal ServerSession Source { get; }
            internal Transform Transform { get; }
            internal bool Modstoke { get; }
            internal bool Bound => Key.IsValid && Alive(Transform);
        }

        /// <summary>Sends an order: an intent from a client, run at once on the authority.</summary>
        /// <returns>False with a problem when nothing was sent; the verdict itself arrives through <see cref="Answered"/>.</returns>
        public static bool TrySend(in CompanionCommand command, out Guid id, out string problem)
            => TrySend(command, CompanionSource.Wheel, out id, out problem);

        /// <summary>The same, naming where the order came from (the wheel or the console).</summary>
        public static bool TrySend(in CompanionCommand command, CompanionSource source, out Guid id, out string problem)
        {
            problem = null;
            if (!_installed)
            {
                id = Guid.Empty;
                problem = "Companion commands are not available.";
                return false;
            }
            var request = new OrderRequest(command, source == CompanionSource.Notepad ? CompanionSource.Wheel : source);
            if (NetIntents.TrySend(GameplayNet.LoaderModule, IntentName, request, out id))
            {
                // The authority answered already, inside the call; a client hears back later.
                if (command.Order == CompanionOrder.Equip && !GameplayAuthority.IsAuthority && PendingEquips.Count < 8)
                    PendingEquips[id] = command.Companion;
                return true;
            }
            problem = GameplayAuthority.IsAuthority ? "There is no local player to give the order." : "Not connected to a Modstoke server.";
            return false;
        }

        // The intent on the authority: the sender is the local player or a joined session.
        private static IntentVerdict HandleOrder(IntentContext<OrderRequest> context)
        {
            var sender = context.IsLocal ? LocalSender() : RemoteSender(context.Sender, context.Session, context.Source);
            var command = context.Request.Command;
            var verdict = Run(sender, command, context.Request.Source);
            if (!sender.Local && (verdict.Allowed || verdict.ReasonKey != RateKey))
                RuntimeEntryPoint.LogSource?.LogInfo("Companions: " + command.Order + Subs(command) + " from " + sender.Key + " (session "
                    + sender.Session + ") " + (verdict.Allowed ? "validated and given" : "refused: " + verdict.ReasonKey) + ".");
            return verdict.Allowed ? IntentVerdict.Accept() : IntentVerdict.Reject(verdict.ReasonKey);
        }

        private static string Subs(in CompanionCommand command) => command.Order is CompanionOrder.Follow or CompanionOrder.TakeBreak
            or CompanionOrder.Equip ? "" : " " + command.Sub1.ToString(CultureInfo.InvariantCulture) + "/"
            + command.Sub2.ToString(CultureInfo.InvariantCulture) + (command.Lane == CompanionLane.Queue ? " queued" : "");

        private static CompanionVerdict Run(in Sender sender, in CompanionCommand command, CompanionSource source)
        {
            var verdict = Validate(sender, command, source, out var known);
            if (!verdict.Allowed)
            {
                _refused++;
                return verdict;
            }
            var queueBonus = verdict.QueueBonus;
            verdict = Policies.Count == 0 ? CompanionVerdict.Allow()
                : Check(new CompanionCheck(sender.Key, sender.Modstoke, source, command, IdOf(known)), out queueBonus);
            if (!verdict.Allowed)
            {
                _refused++;
                Refuse(known, sender.Key, sender.Transform);
                return verdict;
            }
            verdict = command.Lane == CompanionLane.Queue ? Enqueue(sender, known, command, queueBonus) : Give(sender, known, command);
            if (verdict.Allowed) _accepted++;
            else _refused++;
            return verdict;
        }

        // Everything the server can see for itself, before any policy: the player, Kelvin, and the order's own data.
        private static CompanionVerdict Validate(in Sender sender, in CompanionCommand command, CompanionSource source, out Known known)
        {
            known = null;
            if (!_installed || !GameplayAuthority.IsAuthority) return CompanionVerdict.Refuse(NoneKey);
            if (!sender.Bound) return CompanionVerdict.Refuse(BoundKey);
            if (!Take(sender.Key)) return CompanionVerdict.Refuse(RateKey);
            if ((GameplayGate.Closed(sender.Key) & (GateReason.Dead | GateReason.Loading | GateReason.Cutscene)) != 0)
                return CompanionVerdict.Refuse(BoundKey);
            var from = sender.Transform.position;
            known = command.Companion == 0 ? Nearest(from, RangeMetres, out _) : Find(command.Companion);
            if (known == null) return CompanionVerdict.Refuse(command.Companion == 0 && Companions.Count > 0 ? RangeKey : NoneKey);
            if ((known.Transform.position - from).sqrMagnitude > RangeMetres * RangeMetres) return CompanionVerdict.Refuse(RangeKey);
            if (Injured(known.Robby)) return CompanionVerdict.Refuse(InjuredKey);
            if (source != CompanionSource.Notepad && Engaged(known.Robby, sender.Transform)) return CompanionVerdict.Refuse(BusyKey);
            if (command.Lane == CompanionLane.Queue && command.Order != CompanionOrder.Get || !Enabled(known.Robby, command))
                return CompanionVerdict.Refuse(OrderKey);
            return CompanionVerdict.Allow();
        }

        // Another player at his notepad or handing him things holds him; waiting with nobody known holds him too.
        private static bool Working(Robby robby)
        {
            try { return robby._activeOrder != null || robby._activeOverride != null || robby._currentOrderOverride != null; }
            catch (Exception) { return false; }
        }

        private static bool Engaged(Robby robby, Transform player)
        {
            var interacting = robby._interactingPlayer;
            if (!Alive(interacting)) return robby._waitingForOrders;
            return interacting.transform.root.Pointer != player.root.Pointer;
        }

        // Order and sub-order indices against the companion's own order data; the game's eligibility predicates are
        // never run, since they can act on the world.
        private static bool Enabled(Robby robby, in CompanionCommand command)
        {
            if ((int)command.Order > (int)CompanionOrder.MaintainBase) return false;
            if (command.Order is CompanionOrder.Follow or CompanionOrder.TakeBreak or CompanionOrder.Equip) return true;
            var data = robby._orderData;
            if (!Alive(data)) return false;
            return command.Order switch
            {
                CompanionOrder.Get => command.Sub2 is >= (int)CompanionDropMode.DropHere and <= (int)CompanionDropMode.FillLogSled
                    && Entry(data._getItemOrders, command.Sub1, true),
                CompanionOrder.Build => Entry(data._buildItemOrders, command.Sub1, false),
                CompanionOrder.StayHere => Entry(data._stayOrders, command.Sub1, false),
                CompanionOrder.ClearArea => Entry(data._clearAreaOrders, command.Sub1, false),
                // The game runs the first maintain entry whatever sub-order comes with it.
                CompanionOrder.MaintainBase => Entry(data._maintainOrders, 0, false),
                _ => false
            };
        }

        private static bool Entry<T>(Il2CppSystem.Collections.Generic.List<T> list, int index, bool needsController) where T : Robby.RobbyOrder
        {
            if (list == null || list.WasCollected || index < 0 || index >= list.Count || list.Count > 64) return false;
            var entry = list[index];
            if (entry == null || entry.WasCollected || !entry._enabled) return false;
            return !needsController || Alive(entry._controllerOverride);
        }

        // Two orders a second per player, refilled continuously; a refusal for rate costs nothing.
        private static bool Take(PlayerKey player)
        {
            if (!Buckets.TryGetValue(player, out var bucket)) Buckets[player] = bucket = new Bucket();
            var now = Environment.TickCount64;
            bucket.Tokens = Math.Min(CommandBurst, bucket.Tokens + (now - bucket.Refilled) / 1000.0 * CommandsPerSecond);
            bucket.Refilled = now;
            if (bucket.Tokens < 1) return false;
            bucket.Tokens -= 1;
            return true;
        }

        // The chain, lowest order first; the first refusal wins. A policy that throws is logged once and skipped, so a
        // broken mod never takes Kelvin away from everyone.
        private static CompanionVerdict Check(in CompanionCheck check, out int queueBonus)
        {
            queueBonus = 0;
            for (var i = 0; i < Policies.Count; i++)
            {
                CompanionVerdict verdict;
                try { verdict = Policies[i].Policy.Check(check); }
                catch (Exception error)
                {
                    Report("policy " + Policies[i].Policy.GetType().FullName, error);
                    continue;
                }
                if (!verdict.Allowed) return verdict.ReasonKey == null ? CompanionVerdict.Refuse(OrderKey) : verdict;
                queueBonus += verdict.QueueBonus;
            }
            return CompanionVerdict.Allow(queueBonus);
        }

        private static CompanionVerdict Give(in Sender sender, Known known, in CompanionCommand command)
        {
            var giver = new Giver { Player = sender.Key, Order = command.Order, Session = sender.Session, At = Time.unscaledTime,
                Kind = sender.Local ? GiverKind.LocalOrder : GiverKind.RemoteOrder };
            _running = true;
            _inFlight = giver;
            try
            {
                known.Robby.ServerGiveOrders((Robby.OrderType)command.Order, command.Sub1, command.Sub2, sender.Transform);
            }
            catch (Exception error)
            {
                Report("order", error);
                return CompanionVerdict.Refuse(OrderKey);
            }
            finally
            {
                _running = false;
                _inFlight = null;
            }
            // Equip brings him over to take things; the giver's own grab bag opens when he is already at hand.
            if (command.Order == CompanionOrder.Equip && sender.Local) OpenGrabBagNear(known);
            return CompanionVerdict.Allow();
        }

        // One queue per companion and player, opened on the first queued Get. The limit is 3, plus the player's
        // CompanionQueueSlots effect, plus what the policies grant, never over 8.
        private static CompanionVerdict Enqueue(in Sender sender, Known known, in CompanionCommand command, int bonus)
        {
            var id = IdOf(known);
            if (!OpenQueues.TryGetValue(sender.Key, out var queue) || queue.IsClosed || queue.NetworkId != id)
            {
                if (queue != null) CompanionJobs.Close(queue);
                OpenQueues.Remove(sender.Key);
                string problem;
                var opened = sender.Local
                    ? CompanionJobs.TryOpenLocal(id, out queue, out problem)
                    : ServerWorld.TryCapturePlayerBinding(sender.Source, out var binding, out _)
                        ? CompanionJobs.TryOpen(binding, id, out queue, out problem)
                        : Fail(out queue, out problem);
                if (!opened)
                {
                    RuntimeEntryPoint.LogSource?.LogInfo("Companions: no queue for " + sender.Key + ": " + problem);
                    // A list opens only while he is free; one running a job of his own isn't busy with anyone else.
                    return CompanionVerdict.Refuse(Working(known.Robby) ? WorkingKey : BusyKey);
                }
                OpenQueues[sender.Key] = queue;
            }
            var slots = Effects.Evaluate(sender.Key, ModChannel.CompanionQueueSlots, 0);
            var limit = Math.Clamp(BaseQueue + (int)Math.Floor(double.IsFinite(slots) ? slots : 0) + bonus, 0, MaximumQueue);
            if (CompanionJobs.TryReadPreconditions(queue, out var state) == CompanionReadStatus.Success && state.PendingJobs >= limit)
                return CompanionVerdict.Refuse(QueueKey);
            var player = sender.Key;
            var check = new CompanionCheck(player, sender.Modstoke, CompanionSource.Wheel, command, id);
            // Asked again before each job reaches the game: a player who lost Kelvin's trust meanwhile loses the rest.
            Func<bool> authorize = () => Policies.Count == 0 || Check(check, out _).Allowed;
            if (!CompanionJobs.TryEnqueue(queue, command.Sub1, (CompanionDropMode)command.Sub2, authorize, out _, out var refused))
            {
                RuntimeEntryPoint.LogSource?.LogInfo("Companions: queued order for " + player + " not taken: " + refused);
                return CompanionVerdict.Refuse(OrderKey);
            }
            return CompanionVerdict.Allow();

            static bool Fail(out CompanionJobQueue none, out string why)
            {
                none = null;
                why = "The player's binding is not current.";
                return false;
            }
        }

        // Kelvin's own refusal, as the game plays it when an order is refused: he stops taking orders, drops what he was
        // doing and shakes his head. Not while he works on or follows another player's order, so a refused player can't
        // cancel a friend's; then only the notepad he holds for this player is put away.
        private static void Refuse(Known known, PlayerKey player, Transform from)
        {
            if (known == null || !Alive(known.Robby)) return;
            try
            {
                var robby = known.Robby;
                var follow = robby._followTransform;
                var someoneElse = Givers.TryGetValue(IdOf(known), out var giver) && giver.Player != player && Running(robby, giver)
                    || Alive(follow) && Alive(from) && follow.root.Pointer != from.root.Pointer;
                if (robby._waitingForOrders && (!someoneElse || !Engaged(robby, Alive(from) ? from : known.Transform)))
                    robby.ServerStopTakingOrders();
                if (someoneElse) return;
                robby.ClearOrderStimuli();
                robby.OnOrderRefused(Alive(from) ? from : known.Transform);
            }
            catch (Exception error) { Report("refusal", error); }
        }

        private static bool Running(Robby robby, Giver giver)
        {
            if (giver.Reference == null) return false;
            var running = robby._activeOrder;
            return running != null && !running.WasCollected && giver.Reference.RefersToSameOrder(ReferenceTo(robby, running));
        }

        // A reference to compare with a captured one; built only to compare pointers, never retained.
        private static CompanionOrderReference ReferenceTo(Robby robby, Robby.RunningRobbyOrder running)
        {
            var entity = robby.GetComponentInParent<BoltEntity>();
            var attachment = BoltNetwork.isRunning && Alive(entity) ? entity._entity : null;
            return new CompanionOrderReference(BoltNetwork.isRunning ? entity : null, attachment, robby, running);
        }

        // An order this machine's code started is remembered against its giver: our own call, the local notepad, a
        // joined player's notepad in the same dispatch, or a queue's job.
        private static void OnObserved(CompanionObservation observation)
        {
            try
            {
                var before = observation.Before;
                if (before == null) return;
                switch (observation.Kind)
                {
                    case CompanionObservationKind.OrderSelectionReturned:
                    case CompanionObservationKind.OrderRunReturned:
                        Started(observation);
                        break;
                    case CompanionObservationKind.CompletionReturned:
                        Ended(before, observation.RestartAfterRest == true, true);
                        break;
                    case CompanionObservationKind.RefusalReturned:
                        Ended(before, false, false);
                        break;
                }
            }
            catch (Exception error) { Report("observation", error); }
        }

        private static void Started(CompanionObservation observation)
        {
            if (observation.After is not { ActiveOrder.Reference: { } started } after
                || observation.Before?.ActiveOrder?.Reference?.RefersToSameOrder(started) == true) return;
            var giver = _inFlight ?? PadGiver(after.NetworkId) ?? QueueGiver(after.NetworkId);
            if (giver == null) return;
            Givers[after.NetworkId] = new Giver
            {
                Player = giver.Player, Kind = giver.Kind, Session = giver.Session, Reference = started, At = Time.unscaledTime,
                Order = giver.Order != CompanionOrder.Follow ? giver.Order : OrderOf(after.ActiveOrder.Kind)
            };
        }

        private static Giver QueueGiver(ulong companion)
        {
            foreach (var (player, queue) in OpenQueues)
                if (!queue.IsClosed && queue.NetworkId == companion)
                    return new Giver
                    {
                        Player = player, Order = CompanionOrder.Get,
                        Kind = GameplayAuthority.TryGetLocalKey(out var local) && local == player ? GiverKind.LocalOrder : GiverKind.RemoteOrder
                    };
            return null;
        }

        private static void Ended(CompanionSnapshot before, bool resting, bool completed)
        {
            if (before.ActiveOrder is not { } ended || !Givers.TryGetValue(before.NetworkId, out var giver)
                || ended.Reference?.RefersToSameOrder(giver.Reference) != true) return;
            // A rest pause ends the order only to start it again; the giver keeps it.
            if (resting) return;
            Givers.Remove(before.NetworkId);
            var done = completed && Time.unscaledTime - giver.At <= GiverMemory && Time.time - ended.NativeStartTime >= OrderSeconds;
            Raise(Finished, new CompanionOrderDone(giver.Player, before.NetworkId, giver.Order, done));
            // A joined player's notepad orders are RemoteFeeders' to publish; everything else that passed here is ours.
            if (!done || giver.Kind == GiverKind.RemoteNotepad) return;
            var local = giver.Kind == GiverKind.LocalOrder;
            GameplayEvents.Publish(new GameplayEvent
            {
                Kind = GameplayEventKind.CompanionOrderCompleted, Actor = giver.Player, Session = local ? 0 : giver.Session,
                Trust = local ? Trust.LocalAuthority : Trust.ServerObserved, NodeId = before.NetworkId, Key = ended.Kind.ToString()
            });
        }

        private static Sender LocalSender()
        {
            if (!GameplayAuthority.TryGetLocalKey(out var key)) return default;
            Transform transform = null;
            try { transform = TheForest.Utils.LocalPlayer.Transform; }
            catch (Exception) { }
            return new Sender(key, true, 0, null, transform, true);
        }

        private static Sender RemoteSender(PlayerKey key, uint session, ServerSession source)
        {
            Transform transform = null;
            if (source != null && ServerWorld.TryCapturePlayerBinding(source, out var binding, out _)
                && ServerWorld.TryValidatePlayerBinding(binding, out _) && Alive(binding.Player))
                transform = binding.Player.transform;
            return new Sender(key, false, session, source, transform, true);
        }

        // The player a transform belongs to: the local player, or a joined one by the account the game registered.
        private static bool TryKeyOf(Transform player, out PlayerKey key)
        {
            key = PlayerKey.None;
            if (!Alive(player)) return false;
            if (!BoltNetwork.isRunning) return GameplayAuthority.TryGetLocalKey(out key);
            var local = TheForest.Utils.LocalPlayer.Transform;
            if (Alive(local) && local.root.Pointer == player.root.Pointer) return GameplayAuthority.TryGetLocalKey(out key);
            var entity = player.GetComponentInParent<BoltEntity>();
            if (!Alive(entity) || entity.source == null
                || !global::Sons.Multiplayer.GameServerManager.GetRegisteredClient(entity.source, out var steam) || steam.m_SteamID == 0)
                return false;
            key = new PlayerKey(steam.m_SteamID);
            return true;
        }

        private static void Raise<T>(Action<T> handlers, T value)
        {
            if (handlers == null) return;
            foreach (var handler in Delegate.EnumerateInvocationList(handlers))
            {
                try { handler(value); }
                catch (Exception error) { GameplayRuntime.ReportHandler("companion commands", error); }
            }
        }

        private static readonly HashSet<string> Reported = new(StringComparer.Ordinal);

        private static void Report(string area, Exception error)
        {
            if (!Reported.Add(area)) return;
            RuntimeEntryPoint.LogSource?.LogWarning("Companion commands (" + area + ") failed: " + error.GetType().Name + ": " + error.Message
                + "; further failures there are not logged.");
        }

        /// <summary>A world closed: rates, givers, queues and the companions it knew start again.</summary>
        internal static void Reset()
        {
            Buckets.Clear();
            Givers.Clear();
            OpenQueues.Clear();
            PendingRefusals.Clear();
            PendingEquips.Clear();
            Companions.Clear();
            _remotePad = null;
        }

        private static string Place(Vector3 at) => string.Format(CultureInfo.InvariantCulture, "{0:0} {1:0} {2:0}", at.x, at.y, at.z);

        internal static IEnumerable<string> Lines()
        {
            yield return (_installed ? "installed" : "not installed") + ", " + Policies.Count + " polic" + (Policies.Count == 1 ? "y" : "ies")
                + ", " + _accepted + " given, " + _refused + " refused, notepad gate " + _padState;
            foreach (var known in Companions)
            {
                if (!Alive(known.Robby)) continue;
                var id = IdOf(known);
                var line = "companion " + id.ToString(CultureInfo.InvariantCulture) + (Injured(known.Robby) ? " injured" : "")
                    + (known.Robby._waitingForOrders ? " taking orders" : "") + " at " + Place(known.Transform.position);
                if (GameplayAuthority.IsAuthority && ReadOrder(known) is { } order) line += ", running " + order;
                if (Givers.TryGetValue(id, out var giver)) line += ", given by " + giver.Player + " (" + giver.Kind + ")";
                yield return line;
            }
            foreach (var (player, queue) in OpenQueues)
                yield return "queue " + player + (queue.IsClosed ? " closed"
                    : CompanionJobs.TryReadPreconditions(queue, out var state) == CompanionReadStatus.Success
                        ? " " + state.PendingJobs + " waiting" + (state.ActiveJob != null ? ", one running" : "") : " unreadable");
        }
    }
}
