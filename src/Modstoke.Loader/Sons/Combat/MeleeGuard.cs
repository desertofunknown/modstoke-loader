// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Globalization;
using System.Text;
using HarmonyLib;
using Modstoke.Loader;
using global::Sons.Ai.Vail;
using global::Sons.Weapon;
using TheForest.Utils;
using UnityEngine;

namespace Modstoke.Sons.Combat;

/// <summary>A block or parry by the local player's melee guard.</summary>
/// <param name="ItemId">The weapon in hand.</param>
/// <param name="Weight">The attack's weight as the game gives it; a blocked hit costs that much stamina and a little more.</param>
/// <param name="Stamina">The player's stamina after it, as a share of the most.</param>
public readonly record struct GuardEvent(int ItemId, float Weight, float Stamina);

/// <summary>A swing of the local player's melee weapon that met a creature.</summary>
/// <param name="ItemId">The weapon in hand.</param>
/// <param name="WeaponWeight">The weapon's weight from its melee data (about 0.5 for a knife to 3 for a heavy axe).</param>
/// <param name="ComboEnder">The last swing of a combo.</param>
/// <param name="Charged">The weapon's charged swing, the one the attack button held down starts.</param>
public readonly record struct MeleeLanded(int ItemId, float WeaponWeight, bool ComboEnder, bool Charged);

/// <summary>
/// The local player's melee guard, built on the game's own block and parry. A block started fresh opens a parry window
/// on the player's damage nodes, the state the game's own parry animations set: a hit the game counts as parriable that
/// arrives within it does no damage, and the attacker plays its parried reaction. The guard can be broken: the block drops
/// and a new one starts only once the button is pressed again after the break. A hit-stop holds the player's animator
/// nearly still for a moment. Single player and the host see the attacker's reaction; a joined client's parry stops the
/// damage on its side only, as the game's own does. Creatures block swings too: with <see cref="ChargeBreaksBlocks"/> a
/// charged swing goes through their block as if there were none.
/// </summary>
public static class MeleeGuard
{
    private static HarmonyLib.Harmony _harmony;
    private static bool _wanted, _installed, _setting, _ourParry, _nativeParry, _breakPending, _trace, _chargeBreaks;
    private static float _parryWindow, _parryRecovery = 0.5f;
    private static float _parryUntil, _lastBlockEnd = float.NegativeInfinity, _brokenUntil, _stopUntil, _stopSpeed = 1, _chargeUntil;
    private static MeleeWeaponController _guard;
    private static GenericMeleeWeaponController _swinging;
    private static DamageController _parrying;
    private static Animator _stopped;
    private static int _lastParried, _lastThrough;
    private static (int Frame, IntPtr Pointer) _startSeen, _endSeen, _blockSeen, _landedSeen, _swingBlockedSeen;
    private static int _windows, _parries, _nativeWindows, _blocks, _breaks, _refused, _stops, _landed, _charges, _swingsBlocked, _through, _reeled;
    private static Action<GuardEvent> _parried, _blocked, _broken;
    private static Action<MeleeLanded> _landedEvent, _swingBlockedEvent, _brokeThrough;

    // A charged swing's hits come within this of its start; the game ends it sooner with the swing's own end.
    private const float ChargeSwingSeconds = 2.5f;

    /// <summary>
    /// Seconds after a fresh block starts in which a parriable hit is parried; 0 leaves only the game's own parry states.
    /// </summary>
    public static float ParryWindow
    {
        get => _parryWindow;
        set => _parryWindow = float.IsFinite(value) ? Mathf.Clamp(value, 0, 1) : 0;
    }

    /// <summary>A block started sooner than this after the last one ended opens no parry window, so tapping block can't keep one open.</summary>
    public static float ParryRecovery
    {
        get => _parryRecovery;
        set => _parryRecovery = float.IsFinite(value) ? Mathf.Clamp(value, 0, 5) : 0.5f;
    }

    /// <summary>The guard is broken: no block starts until this ends and the block button is pressed again.</summary>
    public static bool Broken => Time.time < _brokenUntil;

    /// <summary>
    /// The local player's charged swings go through a creature's block: the game counts the hit as unblocked, with its
    /// full damage and the creature's own reaction to it. Off by default.
    /// </summary>
    public static bool ChargeBreaksBlocks
    {
        get => _chargeBreaks;
        set
        {
            if (value) Install();
            _chargeBreaks = value;
        }
    }

    /// <summary>A charged swing of the local player's is under way.</summary>
    public static bool ChargedSwing => Time.time < _chargeUntil;

    /// <summary>A parriable hit landed within the parry window and the game parried it.</summary>
    public static event Action<GuardEvent> Parried
    {
        add { Install(); _parried += value; }
        remove => _parried -= value;
    }

    /// <summary>A hit landed on the raised guard and the game blocked it, after it took the block's stamina.</summary>
    public static event Action<GuardEvent> Blocked
    {
        add { Install(); _blocked += value; }
        remove => _blocked -= value;
    }

    /// <summary>The guard was broken with <see cref="BreakGuard"/> and the block dropped.</summary>
    public static event Action<GuardEvent> GuardBroken
    {
        add { Install(); _broken += value; }
        remove => _broken -= value;
    }

    /// <summary>A swing struck a creature.</summary>
    public static event Action<MeleeLanded> Landed
    {
        add { Install(); _landedEvent += value; }
        remove => _landedEvent -= value;
    }

    /// <summary>A creature blocked a swing, and the game bounced the arms off its guard.</summary>
    public static event Action<MeleeLanded> SwingBlocked
    {
        add { Install(); _swingBlockedEvent += value; }
        remove => _swingBlockedEvent -= value;
    }

    /// <summary>A charged swing went through a creature's block (<see cref="ChargeBreaksBlocks"/>), before its damage.</summary>
    public static event Action<MeleeLanded> BrokeThrough
    {
        add { Install(); _brokeThrough += value; }
        remove => _brokeThrough -= value;
    }

    /// <summary>Puts the guard's game hooks on, for a mod that only sets <see cref="ParryWindow"/>. Nothing on a dedicated server.</summary>
    public static void Use() => Install();

    /// <summary>Drops the block at the end of the frame and refuses a new one for this long, and until the button is pressed again.</summary>
    public static void BreakGuard(float seconds)
    {
        if (!float.IsFinite(seconds) || seconds <= 0) return;
        _brokenUntil = Math.Max(_brokenUntil, Time.time + Math.Min(seconds, 5));
        _breakPending = true;
        _breaks++;
        Trace("guard broken for " + Number(seconds) + " s");
        CloseParry();
    }

    /// <summary>
    /// Holds the player's animator at this speed (0 to 1) for this long, then gives it back to the game: a hit-stop on a
    /// landed swing, or a stagger. A weapon's own on-hit slowdown picks up where it ends.
    /// </summary>
    public static void HitStop(float seconds, float speed)
    {
        if (!float.IsFinite(seconds) || seconds <= 0 || !float.IsFinite(speed)) return;
        var controller = Live(_swinging) ? (HeldControllerBase)_swinging : Live(_guard) ? _guard : null;
        var animator = controller is not null ? controller._playerAnimator : null;
        if (!Live(animator)) return;
        if (Live(_stopped) && _stopped.Pointer != animator.Pointer) Release();
        _stopped = animator;
        _stopSpeed = Mathf.Clamp(speed, 0.01f, 1);
        _stopUntil = Math.Max(_stopUntil, Time.time + Math.Min(seconds, 1));
        _stops++;
        Trace("hit-stop " + Number(seconds * 1000) + " ms at " + Number(_stopSpeed));
        animator.speed = _stopSpeed;
    }

    /// <summary>The guard's state and counts, for the console.</summary>
    public static string Status()
    {
        var text = new StringBuilder("Melee guard: ").Append(_installed ? "hooks on" : "hooks off")
            .Append(", parry window ").Append(Number(_parryWindow)).Append(" s after ").Append(Number(_parryRecovery)).Append(" s off guard")
            .Append(Broken ? ", guard broken" : "").Append(_ourParry ? ", parry window open" : "").Append(_nativeParry ? ", the game's parry on" : "")
            .Append(". Windows ").Append(_windows).Append(", parries ").Append(_parries).Append(", the game's own parry states ").Append(_nativeWindows)
            .Append(", blocks ").Append(_blocks).Append(", breaks ").Append(_breaks).Append(", blocks refused ").Append(_refused)
            .Append(", hits landed ").Append(_landed).Append(", hit-stops ").Append(_stops)
            .Append(", attackers reeled ").Append(_reeled)
            .Append(". Charged swings ").Append(_charges).Append(", swings blocked ").Append(_swingsBlocked).Append(", blocks broken through ").Append(_through)
            .Append(_chargeBreaks ? " (charged swings break blocks)" : "").Append('.');
        var swinging = Live(_swinging) ? _swinging : null;
        var data = swinging is not null ? swinging._meleeWeaponData : Live(_guard) ? _guard._meleeWeaponData : null;
        if (data is not null)
            text.Append("\nWeapon ").Append(swinging is not null ? swinging.ItemId : _guard.ItemId).Append(": weight ").Append(Number(data.Weight))
                .Append(", block damage ").Append(Number(data.BlockDamagePercent)).Append(", stamina a swing ").Append(Number(data.StaminaCost));
        if (swinging is not null)
            text.Append(swinging._hasChargeAttack ? ", has a charged swing" : ", no charged swing").Append(", the game's own hit slowdown ").Append(swinging._useOnHitCurve ? "on" : "off").Append(" (after ")
                .Append(Number(swinging._onHitDelay)).Append(" s, ").Append(Number(swinging._curveDuration)).Append(" s, to ")
                .Append(Number(swinging._onHitMinSpeed)).Append(')');
        return text.ToString();
    }

    // combat.melee [status | trace on|off | break [seconds] | stop [ms] | stamina <share> | npcguard <npc id> on|off]: the
    // guard's state, a log line for each guard event, a guard break or hit-stop on demand, or for a test, the player's
    // stamina set or a creature's block held up.
    internal static ServerHostReply Command(string[] args)
    {
        if (GameBuild.IsDedicatedServer)
            return ServerHostReply.Fail("unavailable", "The melee guard is a player's own; a dedicated server has none.");
        var verb = args.Length > 0 ? args[0] : "status";
        var amount = args.Length > 1 && float.TryParse(args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : float.NaN;
        switch (verb)
        {
            case "status":
                return ServerHostReply.Ok(null, Status());
            case "trace" when args.Length == 2 && args[1] is "on" or "off":
                _trace = args[1] == "on";
                if (_trace) Install();
                return ServerHostReply.Ok(null, "Melee guard trace " + args[1] + ".");
            case "break":
                Install();
                var seconds = float.IsNaN(amount) ? 1 : amount;
                BreakGuard(seconds);
                return ServerHostReply.Ok(null, "Guard broken for " + Number(seconds) + " s: the block drops, and a new one needs the button again.");
            case "stop":
                Install();
                var ms = float.IsNaN(amount) ? 60 : amount;
                var before = _stops;
                HitStop(ms / 1000f, 0.05f);
                return _stops > before
                    ? ServerHostReply.Ok(null, "Hit-stop for " + Number(ms) + " ms.")
                    : ServerHostReply.Fail("unavailable", "No melee weapon has been swung or raised to block yet.");
            case "stamina" when !float.IsNaN(amount):
                var stat = LocalPlayer.Vitals?._stamina;
                if (stat is null || stat.WasCollected || stat._max <= 0) return ServerHostReply.Fail("unavailable", "No player is in the world.");
                stat.Adjust(Mathf.Clamp01(amount) * stat._max - stat._currentValue);
                return ServerHostReply.Ok(null, "Stamina set to " + Number(Stamina) + " of the most.");
            case "npcguard" when args.Length == 3 && args[2] is "on" or "off" && int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var npc):
                var actor = Npc.NpcDirectory.FindActor(npc);
                if (!Live(actor)) return ServerHostReply.Fail("not-found", "npc " + npc + " is not near.");
                actor.UpdateBlocking(args[2] == "on");
                return ServerHostReply.Ok(null, "npc " + npc + "'s block " + (args[2] == "on" ? "held up until its own animation next changes it." : "dropped."));
            default:
                return ServerHostReply.Fail("invalid-arguments",
                    "combat.melee [status | trace on|off | break [seconds] | stop [ms] | stamina <share> | npcguard <npc id> on|off]");
        }
    }

    // A world ending ends what the guard holds.
    internal static void Reset()
    {
        CloseParry();
        Release();
        _guard = null;
        _swinging = null;
        _brokenUntil = 0;
        _chargeUntil = 0;
        _breakPending = false;
        _lastBlockEnd = float.NegativeInfinity;
    }

    // Once a frame, at the end of it: windows close on time, a break drops the block, a hit-stop ends.
    internal static void Tick()
    {
        if (_wanted && !_installed && GameRuntime.IsInWorld) Install();
        if (!_installed) return;
        var now = Time.time;
        if (_ourParry && now >= _parryUntil) CloseParry();
        if (_breakPending)
        {
            _breakPending = false;
            if (Live(_guard))
            {
                try { _guard.BlockEnd(); }
                catch (Exception error) { RuntimeEntryPoint.LogSource?.LogWarning("Melee guard: the block could not be dropped: " + error.Message); }
                Raise(_broken, new GuardEvent(_guard.ItemId, 0, Stamina), "guard broken");
            }
        }
        if (_stopped is not null && now >= _stopUntil) Release();
    }

    // The hooks go on with the first world after something asks for them: nothing in the menus needs them.
    private static void Install()
    {
        if (_installed || GameBuild.IsDedicatedServer) return;
        _wanted = true;
        if (!GameRuntime.IsInWorld) return;
        _installed = true;
        if (HarmonySupport.CreateState()?.SafeForHarmonyPatches != true)
        {
            RuntimeEntryPoint.LogSource?.LogWarning("Melee guard: off, as Harmony patching is unavailable.");
            return;
        }
        _harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-melee");
        try
        {
            // A weapon's own controller can override these (the spear and a severed limb block their own way, the torch
            // and the taser stick add to a hit), so each override is hooked too; one that calls the base is counted once.
            var hooked = new System.Collections.Generic.List<string>();
            foreach (var type in Controllers())
            {
                PatchDeclared(type, nameof(MeleeWeaponController.BlockStart), Hook(nameof(BeforeBlockStart)), Hook(nameof(AfterBlockStart)), hooked);
                PatchDeclared(type, nameof(MeleeWeaponController.BlockEnd), null, Hook(nameof(AfterBlockEnd)), hooked);
                PatchDeclared(type, nameof(MeleeWeaponController.HandleBlockedImpact), null, Hook(nameof(AfterBlockedImpact)), hooked);
                PatchDeclared(type, nameof(GenericMeleeWeaponController.OnDamageSuccess), null, Hook(nameof(AfterDamageSuccess)), hooked);
            }
            foreach (var type in Controllers())
            {
                PatchDeclared(type, nameof(GenericMeleeWeaponController.OnAttackBlocked), null, Hook(nameof(AfterSwingBlocked)), hooked);
                PatchDeclared(type, nameof(GenericMeleeWeaponController.OnChargeAttackStart), null, Hook(nameof(AfterChargeStart)), hooked);
                PatchDeclared(type, nameof(GenericMeleeWeaponController.OnChargeAttackEnd), null, Hook(nameof(AfterSwingEnd)), hooked);
                PatchDeclared(type, nameof(GenericMeleeWeaponController.OnAttackEnd), null, Hook(nameof(AfterSwingEnd)), hooked);
            }
            PatchDeclared(typeof(DamageController), nameof(DamageController.SetParrying), Hook(nameof(BeforeSetParrying)), null, hooked);
            PatchDeclared(typeof(DamageNode), nameof(DamageNode.HandleImpact), Hook(nameof(BeforeImpact)), null, hooked);
            PatchDeclared(typeof(DamageNode), nameof(DamageNode.WasImpactBlocked), null, Hook(nameof(AfterWasBlocked)), hooked);
            PatchDeclared(typeof(VailActor), nameof(VailActor.OnAttackParried), null, Hook(nameof(AfterAttackParried)), hooked);
            PatchDeclared(typeof(GenericMeleeWeaponController), nameof(GenericMeleeWeaponController.UpdateSwingSpeedAfterHit),
                Hook(nameof(BeforeSwingSpeed)), null, hooked);
            RuntimeEntryPoint.LogSource?.LogInfo("Melee guard: hooked " + string.Join(", ", hooked) + ".");
        }
        catch (Exception error)
        {
            RuntimeEntryPoint.LogSource?.LogWarning("Melee guard: off, a game hook failed: " + error.Message);
            _harmony.UnpatchSelf();
        }
    }

    private static Type[] Controllers()
    {
        Type[] types;
        try { types = typeof(MeleeWeaponController).Assembly.GetTypes(); }
        catch (System.Reflection.ReflectionTypeLoadException partial) { types = Array.FindAll(partial.Types, t => t != null); }
        return Array.FindAll(types, t => typeof(MeleeWeaponController).IsAssignableFrom(t));
    }

    // Looked up without AccessTools, which warns in the log for every type that doesn't declare the method. An empty
    // body is never hooked.
    private static void PatchDeclared(Type type, string name, HarmonyMethod prefix, HarmonyMethod postfix, System.Collections.Generic.List<string> hooked)
    {
        const System.Reflection.BindingFlags Declared = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly;
        foreach (var method in type.GetMethods(Declared))
        {
            if (method.Name != name || method.IsAbstract) continue;
            // The melee controller's own OnDamageSuccess is empty, its code shared with thousands of methods.
            if (HarmonySupport.IsEmptyGameMethod(method)) continue;
            _harmony.Patch(method, prefix: prefix, postfix: postfix);
            hooked.Add(type.Name + "." + name);
        }
    }

    private static HarmonyMethod Hook(string name) => new(typeof(MeleeGuard), name);

    private static bool BeforeBlockStart(MeleeWeaponController __instance)
    {
        if (!Broken || !IsLocal(__instance)) return true;
        _refused++;
        Trace("block refused: the guard is broken");
        return false;
    }

    private static void AfterBlockStart(MeleeWeaponController __instance)
    {
        if (!IsLocal(__instance) || Repeat(ref _startSeen, __instance.Pointer)) return;
        _guard = __instance;
        var now = Time.time;
        if (_parryWindow <= 0 || now - _lastBlockEnd < _parryRecovery) return;
        var controller = __instance._damageController;
        if (!Live(controller)) return;
        if (_ourParry && Live(_parrying) && _parrying.Pointer != controller.Pointer) CloseParry();
        _parrying = controller;
        SetParrying(controller, true);
        _ourParry = true;
        _parryUntil = now + _parryWindow;
        _windows++;
        Trace("parry window open for " + Number(_parryWindow) + " s");
    }

    private static void AfterBlockEnd(MeleeWeaponController __instance)
    {
        if (!IsLocal(__instance) || Repeat(ref _endSeen, __instance.Pointer)) return;
        _lastBlockEnd = Time.time;
        CloseParry();
    }

    private static void AfterBlockedImpact(MeleeWeaponController __instance, float __1)
    {
        if (!IsLocal(__instance) || Repeat(ref _blockSeen, __instance.Pointer)) return;
        _guard = __instance;
        _blocks++;
        Trace("blocked: weight " + Number(__1) + ", stamina " + Number(Stamina));
        Raise(_blocked, new GuardEvent(__instance.ItemId, __1, Stamina), "blocked");
    }

    // The game's own parry states (its parry animations' events) are counted, and while a window of ours is open, the
    // game's own end of one doesn't close it.
    private static bool BeforeSetParrying(DamageController __instance, bool __0)
    {
        if (_setting || __instance is null || !Live(_guard) || _guard._damageController is not { } own || own.Pointer != __instance.Pointer)
            return true;
        if (__0) _nativeWindows++;
        _nativeParry = __0;
        Trace("the game's parry state " + (__0 ? "on" : "off"));
        return __0 || !_ourParry;
    }

    // The game parries a parriable hit on a parrying node before anything else: no damage, the attacker told. Only the
    // local player's nodes parry (creatures' parry states are only ever cleared), and a player's own swing is left out.
    private static void BeforeImpact(DamageNode __instance, IImpactData __1)
    {
        if (__instance is null || __1 is null) return;
        if (_trace && Live(_guard) && _guard._isHoldingBlocking && !__1.IsPlayer)
            Trace("impact under guard: node parrying " + __instance._isParrying + ", can parry " + __1.CanParry + ", weight " + Number(__1.Weight)
                + ", our window " + _ourParry + ", the game's " + _nativeParry);
        if (!__instance._isParrying || __1.IsPlayer || !__1.CanParry) return;
        var id = __1.GetUniqueId();
        if (id == _lastParried) return;
        _lastParried = id;
        _parries++;
        var weight = __1.Weight;
        Trace("parried: weight " + Number(weight) + ", stamina " + Number(Stamina));
        Raise(_parried, new GuardEvent(Live(_guard) ? _guard.ItemId : 0, weight, Stamina), "parried");
    }

    private static void AfterDamageSuccess(MeleeWeaponController __instance, DamageNode __0, IImpactData __1)
    {
        if (!IsLocal(__instance) || !Live(__0) || Repeat(ref _landedSeen, __0.Pointer)) return;
        _swinging = __instance.TryCast<GenericMeleeWeaponController>();
        if (!Live(__0.GetComponentInParent<VailActor>())) return;
        _landed++;
        var data = __instance._meleeWeaponData;
        if (_trace)
        {
            var impact = __1?.TryCast<MeleeImpactData>();
            Trace("landed: weapon " + __instance.ItemId + ", weight " + Number(data is not null ? data.Weight : 1) + (Charged(__1) ? ", charged" : "")
                + (impact is not null ? ", damage " + Number(impact._originalRawDamage) + " at stamina " + Number(Stamina) : ""));
        }
        Raise(_landedEvent, Swing(__instance, Charged(__1)), "landed");
    }

    private static void AfterSwingBlocked(MeleeWeaponController __instance, IImpactData __1)
    {
        if (!IsLocal(__instance) || Repeat(ref _swingBlockedSeen, __instance.Pointer)) return;
        _swingsBlocked++;
        var charged = Charged(__1);
        Trace("swing blocked" + (charged ? " (charged)" : ""));
        Raise(_swingBlockedEvent, Swing(__instance, charged), "swing blocked");
    }

    private static void AfterChargeStart(MeleeWeaponController __instance)
    {
        if (!IsLocal(__instance)) return;
        if (!ChargedSwing) _charges++;
        _swinging = __instance.TryCast<GenericMeleeWeaponController>();
        _chargeUntil = Time.time + ChargeSwingSeconds;
        Trace("charged swing");
    }

    private static void AfterSwingEnd(MeleeWeaponController __instance)
    {
        if (IsLocal(__instance)) _chargeUntil = 0;
    }

    // The game asks each struck node whether its creature's guard took the hit. A charged swing of the local player's
    // answers no; a player's swing is only ever judged on the attacker's own machine.
    private static void AfterWasBlocked(DamageNode __instance, IImpactData __0, ref bool __result)
    {
        if (!__result || !_chargeBreaks || __instance is null || __0 is null || !__0.IsPlayer || !Charged(__0)) return;
        if (!Live(_swinging) || !IsLocal(_swinging) || !Live(__instance.GetComponentInParent<VailActor>())) return;
        __result = false;
        var id = __0.GetUniqueId();
        if (id == _lastThrough) return;
        _lastThrough = id;
        _through++;
        Trace("charged swing broke through a block");
        Raise(_brokeThrough, Swing(_swinging, true), "broke through");
    }

    // The game's attacker reaction to a parry: alone or on the host, the creature plays it here.
    private static void AfterAttackParried(VailActor __instance)
    {
        if (!Live(__instance)) return;
        _reeled++;
        Trace("the attacker plays its parried reaction");
    }

    // The game marks a charged swing's hit as a power attack; the charge's own start and end are the fallback.
    private static bool Charged(IImpactData impact)
        => impact?.TryCast<MeleeImpactData>() is { _isPowerAttack: true } || ChargedSwing;

    private static MeleeLanded Swing(MeleeWeaponController controller, bool charged)
    {
        var data = controller._meleeWeaponData;
        var generic = controller.TryCast<GenericMeleeWeaponController>();
        return new MeleeLanded(controller.ItemId, data is not null ? data.Weight : 1, generic is { _comboEnderActive: true }, charged);
    }

    // While a hit-stop holds, the game's own on-hit slowdown waits; when it ends the animator is the game's again.
    private static bool BeforeSwingSpeed(GenericMeleeWeaponController __instance)
    {
        if (_stopped is null) return true;
        var animator = __instance._playerAnimator;
        if (!Live(animator) || animator.Pointer != _stopped.Pointer) return true;
        if (Time.time >= _stopUntil)
        {
            Release();
            return true;
        }
        animator.speed = _stopSpeed;
        return false;
    }

    // An override that calls the base runs the hook twice in one frame for the same object.
    private static bool Repeat(ref (int Frame, IntPtr Pointer) seen, IntPtr pointer)
    {
        var frame = Time.frameCount;
        if (seen.Frame == frame && seen.Pointer == pointer) return true;
        seen = (frame, pointer);
        return false;
    }

    private static void Release()
    {
        if (Live(_stopped) && Math.Abs(_stopped.speed - _stopSpeed) < 0.001f) _stopped.speed = 1;
        _stopped = null;
        _stopUntil = 0;
    }

    private static void CloseParry()
    {
        if (!_ourParry) return;
        _ourParry = false;
        if (!_nativeParry && Live(_parrying)) SetParrying(_parrying, false);
        _parrying = null;
    }

    private static void SetParrying(DamageController controller, bool on)
    {
        _setting = true;
        try { controller.SetParrying(on); }
        catch (Exception error) { RuntimeEntryPoint.LogSource?.LogWarning("Melee guard: the parry state could not be set: " + error.Message); }
        finally { _setting = false; }
    }

    // Held controllers belong to the local player; the stats check keeps a stray one (a cutscene's, a mannequin's) out.
    private static bool IsLocal(MeleeWeaponController controller)
    {
        if (controller is null || controller.WasCollected) return false;
        var mine = LocalPlayer.Vitals;
        var stats = controller._playerStats;
        return mine is not null && stats is not null && mine.Pointer == stats.Pointer;
    }

    /// <summary>The local player's stamina as a share of the most (0 to 1); 1 with no player in the world.</summary>
    public static float Stamina
    {
        get
        {
            var stat = LocalPlayer.Vitals?._stamina;
            return stat is not null && !stat.WasCollected && stat._max > 0 ? Mathf.Clamp01(stat._currentValue / stat._max) : 1;
        }
    }

    private static bool Live(UnityEngine.Object value) => value is not null && !value.WasCollected && value;

    private static void Raise<T>(Action<T> handlers, T value, string what)
    {
        if (handlers == null) return;
        foreach (Action<T> handler in handlers.GetInvocationList())
        {
            try { handler(value); }
            catch (Exception error)
            {
                // A failing listener is dropped, so it can't fail inside every hit after this one.
                RuntimeEntryPoint.LogSource?.LogWarning("Melee guard: a " + what + " listener failed and was removed: " + error.Message);
                _parried -= handler as Action<GuardEvent>;
                _blocked -= handler as Action<GuardEvent>;
                _broken -= handler as Action<GuardEvent>;
                _landedEvent -= handler as Action<MeleeLanded>;
                _swingBlockedEvent -= handler as Action<MeleeLanded>;
                _brokeThrough -= handler as Action<MeleeLanded>;
            }
        }
    }

    private static void Trace(string line)
    {
        if (_trace) RuntimeEntryPoint.LogSource?.LogInfo("Melee guard: " + line);
    }

    private static string Number(float value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
