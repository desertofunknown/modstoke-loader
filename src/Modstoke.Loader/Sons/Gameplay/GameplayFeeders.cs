// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Globalization;
using HarmonyLib;
using Modstoke.Loader;
using global::Sons.Gameplay.TreeCutting;
using global::Sons.Inventory;
using global::Sons.Items.Core;
using global::Sons.Weapon;
using TheForest.Items.Inventory;
using TheForest.Items.Special;
using TheForest.Utils;
using SleepingManager = global::Sons.Gameplay.SleepingManager;
using Vector3 = System.Numerics.Vector3;

namespace Modstoke.Sons.Gameplay;

/// <summary>The local player's actions the game raises no event for: swings, shots, lifts, drops, drinks, felled trees, strength, sleep, movement.</summary>
/// <remarks>
/// Observation only: every patch is a postfix (or a prefix that only reads), and none changes an argument or result.
/// The strength mirror reads the stat around the game's own GainStrength and never calls it.
/// </remarks>
internal static class GameplayFeeders
{
    private const float MovePeriod = 1f, StillMetres = 0.25f, TeleportMetres = 60f, SawPeriod = 0.5f, ChopSeconds = 2f, ChopMetres = 6f;
    /// <summary><see cref="GameplayEventKind.WeaponSwung"/> keys: what the stamina paid for, when it wasn't a plain swing or stab.</summary>
    internal const string SwingTree = "tree", SwingGround = "ground", SwingSaw = "saw", SwingChainsaw = "chainsaw", SwingDig = "dig";
    [ThreadStatic] private static int _treeImpact, _npcTreeImpact;
    [ThreadStatic] private static string _swingKind;
    private const int EchoFrames = 2;
    private static float _sawCost, _nextSaw, _choppedAt = float.NegativeInfinity;
    private static int _lastSwingFrame = int.MinValue / 2, _lastShotFrame = -1, _lastDropFrame = -1, _lastDropItem;
    private static string _lastSwingKind;
    [ThreadStatic] private static float _strengthBefore, _requiredBefore;
    [ThreadStatic] private static int _levelBefore;
    private static double _sleptAt = double.NaN;
    private static float _sleptReal = float.PositiveInfinity;
    private static UnityEngine.Vector3 _lastPosition;
    private static (int Item, string State, int Frame) _consumed = (0, null, int.MinValue / 2);
    // PerishableItemData.State by value: None, Raw, Stale, Rotten, Dried, Cooked, Burnt.
    private static readonly string[] FoodStates = { null, "raw", "stale", "rotten", "dried", "cooked", "burnt" };
    private static bool _hasPosition;
    private static float _nextMove;

    internal static void Install(HarmonyLib.Harmony harmony, Action<string> warning)
    {
        Patch(harmony, warning, AccessTools.Method(typeof(PlayerStats), nameof(PlayerStats.OnSwingWeapon), new[] { typeof(float), typeof(float) }),
            postfix: nameof(AfterSwing));
        // OnSwingWeapon also pays for chops, ground attacks, digs and the running chainsaw; these name which it was.
        Patch(harmony, warning, AccessTools.Method(typeof(GenericMeleeWeaponController), nameof(GenericMeleeWeaponController.OnTreeChopStart),
            Type.EmptyTypes), nameof(EnterChop), finalizer: nameof(LeaveSwingKind));
        Patch(harmony, warning, AccessTools.Method(typeof(GenericMeleeWeaponController), nameof(GenericMeleeWeaponController.OnGroundAttackStart),
            Type.EmptyTypes), nameof(EnterGroundAttack), finalizer: nameof(LeaveSwingKind));
        Patch(harmony, warning, AccessTools.Method(typeof(SpearWeaponController), nameof(SpearWeaponController.OnGroundAttackStart),
            Type.EmptyTypes), nameof(EnterGroundAttack), finalizer: nameof(LeaveSwingKind));
        Patch(harmony, warning, AccessTools.Method(typeof(ChainsawWeaponController), nameof(ChainsawWeaponController.UpdateLocalPlayer),
            Type.EmptyTypes), nameof(EnterSaw), finalizer: nameof(LeaveSwingKind));
        Patch(harmony, warning, AccessTools.Method(typeof(global::ShovelAnimController), nameof(global::ShovelAnimController.OnDigStartEvent),
            Type.EmptyTypes), nameof(EnterDig), finalizer: nameof(LeaveSwingKind));
        Patch(harmony, warning, AccessTools.Method(typeof(HeldOnlyItemController), nameof(HeldOnlyItemController.Lift),
            new[] { typeof(int), typeof(ItemInstance) }), postfix: nameof(AfterLift));
        Patch(harmony, warning, AccessTools.Method(typeof(Vitals), nameof(Vitals.GainStrength), new[] { typeof(float) }),
            nameof(BeforeStrength), nameof(AfterStrength), first: true);
        // Only the player's impact paths and chops fell a tree for them; lightning, Kelvin, an NPC's weapon, loading, the
        // console and a fall asked through WorldTrees don't.
        Patch(harmony, warning, AccessTools.Method(typeof(TreeCutManager), nameof(TreeCutManager.OnImpact)), nameof(EnterTreeImpact),
            finalizer: nameof(LeaveTreeImpact));
        Patch(harmony, warning, AccessTools.Method(typeof(TreeSwapper), nameof(TreeSwapper.OnImpact)), nameof(EnterTreeImpact),
            finalizer: nameof(LeaveTreeImpact));
        // Its lambda fells each TreeCutManager on the struck collider, synchronously inside this call.
        Patch(harmony, warning, AccessTools.Method(typeof(weaponInfo), nameof(weaponInfo.CheckTreeImpact)), nameof(EnterWeaponTreeImpact),
            finalizer: nameof(LeaveTreeImpact));
        Patch(harmony, warning, AccessTools.Method(typeof(TreeCutManager), nameof(TreeCutManager.FellTree), new[] { typeof(bool) }),
            postfix: nameof(AfterFell));
        Patch(harmony, warning, AccessTools.Method(typeof(HudGui), nameof(HudGui.SetCutsceneMode), new[] { typeof(bool) }),
            postfix: nameof(AfterCutsceneMode));
        // The game's own sleep, so a nap counts and a clock set by a command or a story moment doesn't.
        Patch(harmony, warning, AccessTools.Method(typeof(PlayerStats), nameof(PlayerStats.OnWentToSleep), Type.EmptyTypes),
            postfix: nameof(AfterWentToSleep));
        Patch(harmony, warning, AccessTools.Method(typeof(PlayerStats), nameof(PlayerStats.OnWokeUp), Type.EmptyTypes),
            postfix: nameof(AfterWokeUp));
        // Enemies finding a path to the sleeper, or a search party, cut a sleep short: the game jumps only the hours slept so
        // far. It runs where the world is kept (single player, a host, a server), ahead of the jump and the waking.
        Patch(harmony, warning, AccessTools.Method(typeof(SleepingManager), nameof(SleepingManager.InterruptSleep),
            new[] { typeof(int), typeof(string) }), nameof(BeforeInterruptSleep));
        // Bows, crossbows and the guns all fire through the base method.
        Patch(harmony, warning, AccessTools.Method(typeof(RangedWeaponController), nameof(RangedWeaponController.FireWeapon), Type.EmptyTypes),
            postfix: nameof(AfterFire));
        // The ways an item leaves the local inventory for the ground: the inventory's own drop, the drop of what is in
        // the hand, and the spawn both end in. One drop passes through more than one of them.
        Patch(harmony, warning, AccessTools.Method(typeof(PlayerInventory), nameof(PlayerInventory.DropItemFromInventory), new[]
            { typeof(int), typeof(UnityEngine.GameObject).MakeByRefType() }), postfix: nameof(AfterDropFromInventory));
        Patch(harmony, warning, AccessTools.Method(typeof(PlayerInventory), nameof(PlayerInventory.DropItemInternal), new[]
            { typeof(int), typeof(ItemInstance), typeof(bool), typeof(UnityEngine.GameObject).MakeByRefType(), typeof(int) }), postfix: nameof(AfterDrop));
        // Drinking from a lake, a river or a cooking pot runs the drink node's recipe; a flask in the inventory is drunk
        // through the consume action, with its contents' recipe.
        Patch(harmony, warning, AccessTools.Method(typeof(global::InteractableWaterNode), nameof(global::InteractableWaterNode.TriggerStatEffects),
            Type.EmptyTypes), nameof(BeforeDrinkNode));
        Patch(harmony, warning, AccessTools.Method(typeof(TheForest.Player.Actions.PlayerConsumeItemAction), "ApplyStats",
            new[] { typeof(ItemInstance) }), nameof(BeforeConsumeStats));
    }

    private static void Patch(HarmonyLib.Harmony harmony, Action<string> warning, System.Reflection.MethodInfo target,
        string prefix = null, string postfix = null, string finalizer = null, bool first = false)
    {
        try
        {
            if (target == null) throw new MissingMethodException("target not found");
            harmony.Patch(target,
                prefix: prefix == null ? null : new HarmonyMethod(typeof(GameplayFeeders), prefix)
                {
                    priority = first ? HarmonyLib.Priority.First + 100 : HarmonyLib.Priority.Normal
                },
                postfix: postfix == null ? null : new HarmonyMethod(typeof(GameplayFeeders), postfix),
                finalizer: finalizer == null ? null : new HarmonyMethod(typeof(GameplayFeeders), finalizer));
        }
        catch (Exception error)
        {
            warning?.Invoke("Gameplay feeder " + (target?.DeclaringType?.Name + "." + target?.Name) + " was not installed: " + error.Message);
        }
    }

    private static void AfterSwing(PlayerStats __instance, float __0)
    {
        if (!IsLocal(__instance)) return;
        var kind = _swingKind;
        // A swing's animation event can fire from both states of a crossfade, a frame apart; that is one swing.
        var frame = UnityEngine.Time.frameCount;
        var echo = frame - _lastSwingFrame <= EchoFrames && ReferenceEquals(kind, _lastSwingKind);
        _lastSwingFrame = frame;
        _lastSwingKind = kind;
        if (ReferenceEquals(kind, SwingTree) || ReferenceEquals(kind, SwingSaw)) _choppedAt = UnityEngine.Time.time;
        var sawing = ReferenceEquals(kind, SwingSaw) || ReferenceEquals(kind, SwingChainsaw);
        if (echo && !sawing) return;
        if (sawing)
        {
            // The chainsaw pays a little every frame it cuts; it is told as one event each half second.
            _sawCost += __0;
            var now = UnityEngine.Time.time;
            if (now < _nextSaw) return;
            _nextSaw = now + SawPeriod;
            __0 = _sawCost;
            _sawCost = 0;
        }
        Record(new GameplayEvent { Kind = GameplayEventKind.WeaponSwung, Amount = __0, ItemId = HeldItem(), Key = kind });
    }

    // The weapon in this player's own hands: a companion's and another player's copy fire through the same method.
    private static void AfterFire(RangedWeaponController __instance, bool __runOriginal)
    {
        if (!__runOriginal || !Live(__instance) || Restoring) return;
        var player = LocalPlayer._Transform_k__BackingField;
        if (!Live(player) || __instance.transform.root.Pointer != player.root.Pointer) return;
        var frame = UnityEngine.Time.frameCount;
        if (frame == _lastShotFrame) return;
        _lastShotFrame = frame;
        // The round goes as its id, which the server reads from its own item registry rather than taking a client's word
        // for what a round does.
        var ammo = Live(__instance._rangedWeapon) && __instance._rangedWeapon._ammo != null ? __instance._rangedWeapon._ammo._type : 0;
        Record(new GameplayEvent
        {
            Kind = GameplayEventKind.WeaponFired, ItemId = HeldItem(), Key = ammo > 0 ? ammo.ToString(CultureInfo.InvariantCulture) : ""
        });
    }

    // A drop the game only pretends (an item shown falling when the pack is full) puts nothing on the ground to find.
    private static void AfterDrop(int __0, bool __2, UnityEngine.GameObject __3, int __4, bool __runOriginal)
    {
        if (!__runOriginal || __2 || __0 <= 0 || Restoring) return;
        var frame = UnityEngine.Time.frameCount;
        if (frame == _lastDropFrame && __0 == _lastDropItem) return;
        (_lastDropFrame, _lastDropItem) = (frame, __0);
        var position = Live(__3) ? Copy(__3.transform.position) : default;
        Record(new GameplayEvent { Kind = GameplayEventKind.ItemDropped, ItemId = __0, Amount = Math.Max(1, __4), Position = position,
            NodeId = Live(__3) ? (ulong)(uint)__3.GetInstanceID() : 0 });
    }

    private static void AfterDropFromInventory(int __0, UnityEngine.GameObject __1, bool __runOriginal) => AfterDrop(__0, false, __1, 1, __runOriginal);

    // The node's recipe decides what a drink does, so it names the drink.
    private static void BeforeDrinkNode(global::InteractableWaterNode __instance)
    {
        if (!Live(__instance) || Restoring) return;
        var recipe = __instance._statRecipe;
        if (Live(recipe)) Drank(0, recipe);
    }

    // A flask carried in the inventory holds its contents' recipe. A spoiling food's state is noted for the consume event,
    // which the game raises around this call.
    private static void BeforeConsumeStats(ItemInstance __0)
    {
        if (__0 is null || __0.WasCollected || Restoring) return;
        if (__0.TryGetModule<VolumeContainerItemInstanceModule>(out var volume) && volume is { WasCollected: false } && Live(volume._statRecipe))
            Drank(__0._itemID, volume._statRecipe);
        _consumed = (__0._itemID, FoodState(__0), UnityEngine.Time.frameCount);
    }

    private static void Drank(int item, StatRecipe recipe)
    {
        CookingRecipes.Remember(recipe);
        var effects = recipe._statEffects;
        var hydration = 0f;
        for (var i = 0; effects != null && i < effects.Count; i++)
            if (effects[i] is { WasCollected: false } effect && effect._type == StatEffect.Types.Hydration) hydration += effect._amount;
        Record(new GameplayEvent { Kind = GameplayEventKind.Drank, ItemId = item, Key = recipe.name, Amount = hydration });
    }

    /// <summary>A spoiling food's state as <see cref="GameplayEventKind.ItemConsumed"/>'s key, or null for food that doesn't spoil.</summary>
    internal static string FoodState(ItemInstance item)
    {
        if (item is null || item.WasCollected) return null;
        if (item.TryGetModule<PerishableItemInstanceModule>(out var perishable) && perishable is { WasCollected: false })
        {
            var state = (int)perishable._currentState;
            return (uint)state < (uint)FoodStates.Length ? FoodStates[state] : null;
        }
        // The item may have given up its modules by the time the game raises its event: the state as the stats applied.
        var (id, noted, frame) = _consumed;
        return id == item._itemID && UnityEngine.Time.frameCount - frame <= 2 ? noted : null;
    }

    private static void EnterChop() => _swingKind = SwingTree;

    private static void EnterGroundAttack() => _swingKind = SwingGround;

    // The saw counts as cutting wood only while it is in a tree; running it in the air or into anything else is other work.
    private static void EnterSaw(ChainsawWeaponController __instance)
        => _swingKind = __instance != null && __instance._isTreeAttack ? SwingSaw : SwingChainsaw;

    private static void EnterDig() => _swingKind = SwingDig;

    private static Exception LeaveSwingKind(Exception __exception)
    {
        _swingKind = null;
        return __exception;
    }

    /// <summary>The item in the local player's right hand, or 0.</summary>
    internal static int HeldItem()
    {
        var inventory = LocalPlayer._Inventory_k__BackingField;
        var held = Live(inventory) ? inventory.RightHandItem : null;
        return held is { WasCollected: false } ? held._itemID : 0;
    }

    private static void AfterLift(int __0, bool __result)
    {
        // A load re-lifts the saved stack; that's the game restoring, not the player lifting.
        if (!__result || Restoring) return;
        Record(new GameplayEvent { Kind = GameplayEventKind.ItemLifted, ItemId = __0, Amount = 1 });
    }

    /// <summary>The world is loading or fading in, when the game replays saved state rather than the player acting.</summary>
    internal static bool Restoring => !GameRuntime.IsWorldLoaded || GameRuntime.IsWorldStarting;

    // Reads the game's own strength progress (not the HUD stat, which is scaled per level) around each call. The prefix
    // runs ahead of every other, including strict combat's, which applies the gain itself and skips the original.
    private static void BeforeStrength(Vitals __instance)
    {
        _levelBefore = -1;
        if (!IsLocal(__instance) || Restoring) return;
        _strengthBefore = __instance._currentStrength;
        _requiredBefore = __instance._requiredCurrentStrengthPerLevel;
        _levelBefore = __instance._currentStrengthLevel;
    }

    private static void AfterStrength(Vitals __instance)
    {
        if (_levelBefore < 0) return;
        var level = __instance._currentStrengthLevel;
        var now = __instance._currentStrength;
        // Across a level: the rest of the old level, then what the new one holds. A single gain spanning more than one
        // level would also cover the levels between; the game's gains are far too small for that.
        var gained = level == _levelBefore ? now - _strengthBefore : _requiredBefore - _strengthBefore + now;
        if (gained > 0 && float.IsFinite(gained))
            Record(new GameplayEvent { Kind = GameplayEventKind.StrengthGained, Amount = gained, Key = level != _levelBefore ? "level" : null,
                ItemId = level });
    }

    // An impact sent by something under an NPC is the NPC's, not the player's.
    private static void EnterTreeImpact(object __0, out bool __state)
    {
        __state = false;
        try
        {
            var sender = (__0 as Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase)?.TryCast<UnityEngine.Component>();
            __state = Live(sender) && Live(sender.GetComponentInParent<global::Sons.Ai.Vail.VailActor>());
        }
        catch (Exception) { }
        if (__state) _npcTreeImpact++;
        else _treeImpact++;
    }

    private static void EnterWeaponTreeImpact(out bool __state)
    {
        __state = false;
        _treeImpact++;
    }

    private static Exception LeaveTreeImpact(Exception __exception, bool __state)
    {
        if (__state) _npcTreeImpact--;
        else _treeImpact--;
        return __exception;
    }

    private static void AfterFell(TreeCutManager __instance)
    {
        if (WorldTrees.Felling) return;
        if (_npcTreeImpact > 0 && _treeImpact <= 0)
        {
            WorldTrees.FelledByNpc(__instance.transform.position);
            return;
        }
        var position = __instance.transform.position;
        if (_treeImpact <= 0 && !ChoppedNear(position)) return;
        Record(new GameplayEvent { Kind = GameplayEventKind.TreeFelled, NodeId = (ulong)(uint)__instance.GetInstanceID(), Position = Copy(position) });
    }

    // A chopped tree falls when a chop's cut takes its last cell (TreeCutBlock's trigger, through the locator's state),
    // outside every impact call above: it is this player's when they chopped at a tree a moment ago, right beside it.
    private static bool ChoppedNear(UnityEngine.Vector3 tree)
    {
        var player = LocalPlayer._Transform_k__BackingField;
        return UnityEngine.Time.time - _choppedAt <= ChopSeconds && Live(player) && (player.position - tree).sqrMagnitude <= ChopMetres * ChopMetres;
    }

    private static void AfterCutsceneMode(bool __0) => GameplayGate.CutsceneMode(__0);

    private static void AfterWentToSleep(PlayerStats __instance)
    {
        _sleptAt = IsLocal(__instance) && GameClock.TryRead(out var hours) ? hours : double.NaN;
        _sleptReal = UnityEngine.Time.unscaledTime;
    }

    private static void AfterWokeUp(PlayerStats __instance)
    {
        if (!IsLocal(__instance) || double.IsNaN(_sleptAt) || !GameClock.TryRead(out var hours)) return;
        var slept = Math.Max(0, hours - _sleptAt);
        _sleptAt = double.NaN;
        Record(new GameplayEvent { Kind = GameplayEventKind.Slept, Amount = (float)slept, Key = InterruptedSince(_sleptReal) ? Interrupted : null });
    }

    internal const string Interrupted = "interrupted";

    /// <summary>When the game last cut a sleep short, in unscaled seconds.</summary>
    private static float _interruptedAt = float.NegativeInfinity;

    /// <summary>Whether the game cut a sleep short at or after this moment (unscaled seconds).</summary>
    internal static bool InterruptedSince(float since) => _interruptedAt >= since;

    private static void BeforeInterruptSleep() => _interruptedAt = UnityEngine.Time.unscaledTime;

    /// <summary>One Moved event a second while the local player moves: on foot, swimming, climbing, or Ride when carried.</summary>
    internal static void SampleMovement(float now)
    {
        if (now < _nextMove) return;
        _nextMove = now + MovePeriod;
        if (GameplayAuthority.IsDedicated || (GameplayGate.Local & (GateReason.Loading | GateReason.Dead | GateReason.Cutscene)) != 0)
        {
            _hasPosition = false;
            return;
        }
        var transform = LocalPlayer._Transform_k__BackingField;
        if (!Live(transform)) return;
        var position = transform.position;
        var had = _hasPosition;
        var travel = position - _lastPosition;
        _lastPosition = position;
        _hasPosition = true;
        if (!had) return;
        var mode = Mode(transform);
        // On foot only the ground covered counts; swimming and climbing count every direction.
        var metres = mode is MoveMode.Walk or MoveMode.Run ? new UnityEngine.Vector2(travel.x, travel.z).magnitude : travel.magnitude;
        // Faster than the mode allows is something carrying the player: a slide, a shove, a mod's vehicle.
        if (metres > MaxMetres(mode)) mode = MoveMode.Ride;
        if (metres < StillMetres || metres > TeleportMetres) return;
        Record(new GameplayEvent { Kind = GameplayEventKind.Moved, Amount = metres, Key = mode.ToString(), Position = Copy(position) });
    }

    internal static void ResetMovement() => _hasPosition = false;

    // Gliding, falling, carts, ziplines, rafts, sleds and anything parenting the player are Ride: carried, not walked.
    private static MoveMode Mode(UnityEngine.Transform transform)
    {
        var stats = LocalPlayer._Stats_k__BackingField;
        var animation = LocalPlayer._AnimControl_k__BackingField;
        var character = LocalPlayer._FpCharacter_k__BackingField;
        if (!Live(stats) || !Live(animation) || !Live(character) || stats._isSeated || transform.parent != null) return MoveMode.Ride;
        if (animation._isSwimming) return MoveMode.Swim;
        if (animation.onRope || animation.cliffClimb) return MoveMode.Climb;
        if (!character._isGrounded || character.standingOnRaft || character.StandingOnDynamicObject || animation.onRaft
            || animation.IsSledding || animation.fullyAttachedToSled) return MoveMode.Ride;
        return character._isRunning ? MoveMode.Run : MoveMode.Walk;
    }

    // Above the game's own speeds (walk 2.6, run 5.4, swim 3 m/s) with room for buffs and slopes.
    private static float MaxMetres(MoveMode mode) => mode switch
    {
        MoveMode.Walk => 4.5f,
        MoveMode.Run => 9f,
        MoveMode.Swim => 6f,
        MoveMode.Climb => 4f,
        _ => TeleportMetres
    };

    internal static Vector3 LocalPosition()
    {
        var transform = LocalPlayer._Transform_k__BackingField;
        return Live(transform) ? Copy(transform.position) : default;
    }

    private static void Record(GameplayEvent e)
    {
        if (!GameplayAuthority.TryGetLocalKey(out var local)) return;
        GameplayEvents.Record(e with
        {
            Actor = local,
            Trust = GameplayAuthority.LocalTrust,
            Position = e.Position == default ? LocalPosition() : e.Position
        });
    }

    private static bool IsLocal(PlayerStats stats) => Live(stats) && stats.Pointer == LocalPlayer._Stats_k__BackingField?.Pointer;

    private static bool IsLocal(Vitals vitals) => Live(vitals) && vitals.Pointer == LocalPlayer._Vitals_k__BackingField?.Pointer;

    private static Vector3 Copy(UnityEngine.Vector3 value) => new(value.x, value.y, value.z);

    private static bool Live(UnityEngine.Object value) => value is not null && !value.WasCollected && value;
}
