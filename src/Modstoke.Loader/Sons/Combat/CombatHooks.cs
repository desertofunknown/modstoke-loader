// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using Endnight.Extensions;
using HarmonyLib;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using Ballistics;
using global::Sons.Ai.Vail;
using global::Sons.Gameplay;
using global::Sons.Items.Core;
using global::Sons.Multiplayer;
using global::Sons.Weapon;
using TheForest.Utils;

namespace Modstoke.Sons.Combat;

/// <summary>The game hooks under CombatMath, DamageZones, ServerCombatRules and CombatFeedback, each set put on when first needed.</summary>
/// <remarks>
/// Attacker side (any machine with a player): <c>DamageNode.HandleImpact</c> marks the local player's own impact and
/// <c>GetDamageMultiplier</c> applies the zone's factor to the node's own multiplier. Authority side:
/// <c>ReceivedImpactFromClient</c> names a remote hit's sender, <c>ServerProcessImpact</c> judges every player hit before
/// the game applies it and reports it after, and <c>StaggerController.OnHitNode</c> takes the hit's stagger scale. These
/// run before <see cref="CombatEvidence"/>'s observer, which still sees the hit as applied. The local player's own rounds
/// meet plates and bodies as their ammunition says (CombatHooks.Rounds).
/// </remarks>
internal static partial class CombatHooks
{
    // How long a remote player's right-hand item read stays good for the bounds.
    private const long HeldItemMs = 1000, SweepMs = 1000;
    // A remote melee claim can't be checked against the attacker's strength or plating: the bound takes the most of each.
    private const int StrengthBound = 100;
    private const float PlatingBound = 2f;
    // Ceilings for remote hits the server has no table for: an explosion at twice a grenade's or a time bomb's damage, and
    // little for the impact types a player's weapon never makes.
    private const float ExplosionCeiling = 400f, OtherCeiling = 10f;
    // The World value test tools read: the server allows forged test hits, and it cuts inflated claims.
    private const int ForgeAllowed = 1, CutsClaims = 2;
    private static HarmonyLib.Harmony _harmony;
    private static bool _attacker, _authority, _hurt, _forge, _forgeAllowed, _warm;
    // Inside the game's landing damage on this thread; the hit it deals is a fall.
    [ThreadStatic] private static int _falling;
    private static int _forgeLeft, _published = -1;
    private static float _forgeFactor, _largestMeleeBound = -1f;
    private static NetStateKey<int> _testKey;
    private static long _nextSweep;
    private static readonly HashSet<uint> Live = new();
    private static readonly Dictionary<uint, (int ItemId, long At)> HeldItems = new();
    private static readonly Dictionary<int, (float MeleeBound, float AmmoScale)> Items = new();
    private static readonly CombatHit[] Hits = { new(), new(), new(), new() };
    // When each judged hit's prefix began (0: not judged) and how long our own part of it took before the game's.
    private static readonly long[] Started = new long[4], Own = new long[4];
    private static readonly bool[] WasDead = new bool[4];
    private static int _hitDepth;
    // The actor a hit just knocked down, for its hit reaction, which the game runs as an action within the second.
    private const float ToppleSeconds = 1f;
    private static readonly Type[] ReactArguments =
    {
        typeof(int), typeof(ImpactType), typeof(int), typeof(int), typeof(float), typeof(bool), typeof(UnityEngine.Vector3),
        typeof(Il2CppSystem.Collections.Generic.IReadOnlyList<StatusEffect>), typeof(bool),
    };
    private static IntPtr _toppling;
    private static float _toppledAt;

    // The local player's impact in progress: the outermost node it struck, its raw damage and the multiplier that node took.
    private static int _impactDepth;
    private static bool _local;
    private static DamageNode _impactNode;
    private static ImpactType _impactType;
    private static float _impactRaw, _impactMultiplier, _impactBefore;
    // A local round's speed as it lands and the share of its damage it keeps (BallisticTuning), set once per impact.
    private static float _impactSpeed, _impactShare = 1f;
    // Where the projectile whose receivers are being told struck, and its velocity there: the game's impact data carries
    // neither, and a player's zone is read from the round's path.
    private static int _receiversDepth;
    private static UnityEngine.Vector3 _receiversPoint, _receiversPath;
    private static ImpactProjectileType _impactProjectile;

    private sealed class Remote
    {
        internal VailHitEvent Event;
        internal ServerSession Session;
        internal uint Connection;
        internal ulong SteamId;
        internal int Depth;
    }

    private static readonly Remote RemoteHit = new();

    internal static void Initialize()
    {
        // The rest of the gameplay foundations start after this, so a failure here stays here.
        try
        {
            CombatFeedback.Initialize();
            _testKey = NetState.Register(GameplayNet.LoaderModule, "combat.test", NetScope.World, NetCodecs.Int32);
        }
        catch (Exception error) { RuntimeEntryPoint.LogSource?.LogWarning("Combat: hit confirms and test flags are off: " + error.Message); }
        // Every machine with a player reports its own player's hits as PlayerHurt.
        InstallHurt();
        BallisticTuning.RegisterCommand();
        Command("combat.zones", "combat.zones [list | survey | body | armour <npc id> [tier 0-4]]: the damage zone tables, write every actor "
            + "type's damage nodes and the zone each maps to to UserData/" + DamageZones.SurveyFile + ", the player bodies, or dress a creature in "
            + "one of the game's armour tiers for a test (without a tier, the plates it wears).", DamageZones.Command);
        Command("combat.rules", "combat.rules [status | trace on|off | forge allow on|off | forge <factor> [hits]]: server hit rules and "
            + "their cost; trace logs each judged hit. forge allow (server) lets joined clients send forged test hits, and forge (a joined "
            + "client) then inflates its next hits so the server's cut can be checked.", ServerCombatRules.Command);
        Command("combat.melee", "combat.melee [status | trace on|off | break [seconds] | stop [ms] | stamina <share> | npcguard <npc id> on|off]: "
            + "the local player's melee guard (parry window, blocks, guard breaks, hit-stops, charged swings and blocks broken through) and the "
            + "weapon in hand, a log line for each guard event, a guard break or hit-stop on demand, or for a test the player's stamina set or "
            + "a creature's block held up.", MeleeGuard.Command);
        GameRuntime.SceneChanged += OnScene;
    }

    // Once a frame, after the frame's hits: confirms go out, and on a server the connections that left are dropped.
    internal static void Tick()
    {
        try
        {
            using (Timings.MeasureCapture("Gameplay.Combat")) Step();
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("combat tick", error); }
    }

    private static void Step()
    {
        CombatFeedback.Flush();
        if (!BoltNetwork.isRunning || !BoltNetwork.isServer)
        {
            _published = -1;
            return;
        }
        var flags = (_forgeAllowed ? ForgeAllowed : 0) | (ServerCombatRules.ClampClaims ? CutsClaims : 0);
        if (flags != _published && _testKey != null && _testKey.TrySet(flags)) _published = flags;
        var now = Environment.TickCount64;
        if (now < _nextSweep) return;
        _nextSweep = now + SweepMs;
        Live.Clear();
        BoltNetwork.clients.ForEach((Action<BoltConnection>)(client =>
        {
            if (client != null && !client.WasCollected) Live.Add(client.ConnectionId);
        }));
        CombatFeedback.Retain(Live);
        DamageZones.Retain(Live);
        if (HeldItems.Count > 0)
            foreach (var connection in new List<uint>(HeldItems.Keys))
                if (!Live.Contains(connection)) HeldItems.Remove(connection);
    }

    private static void Command(string name, string description, Func<string[], ServerHostReply> run)
        => ServerHosting.RegisterCommand(name, description, request =>
            run(request.Arguments.Split((char[])null, StringSplitOptions.RemoveEmptyEntries)));

    private static void OnScene(SceneEvent scene)
    {
        if (scene.Phase != "Loaded" || scene.SceneKind is not (SceneKind.Title or SceneKind.Loading)) return;
        CombatFeedback.Reset();
        MeleeGuard.Reset();
        ServerCombatRules.Reset();
        DamageZones.ResetRemote();
        PlayerBodyZones.Clear();
        HeldItems.Clear();
        _knownAmmo = 0;
        _muzzle = new UnityEngine.Vector3(float.NaN, 0, 0);
        _forgeLeft = 0;
        _forgeAllowed = false;
        _published = -1;
    }

    private static HarmonyLib.Harmony Harmony()
    {
        if (_harmony != null) return _harmony;
        if (HarmonySupport.CreateState()?.SafeForHarmonyPatches != true) return null;
        return _harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-combat");
    }

    internal static void InstallAttacker()
    {
        if (_attacker || GameBuild.IsDedicatedServer) return;
        _attacker = true;
        Patch("zone damage and hit prediction", harmony =>
        {
            harmony.Patch(Method(typeof(DamageNode), nameof(DamageNode.HandleImpact)),
                prefix: Hook(nameof(BeforeHandleImpact)), finalizer: Hook(nameof(AfterHandleImpact)));
            harmony.Patch(Method(typeof(DamageNode), nameof(DamageNode.GetDamageMultiplier)),
                postfix: Hook(nameof(AfterDamageMultiplier)));
            harmony.Patch(Method(typeof(ProjectileImpactObject), nameof(ProjectileImpactObject.ProcessReceivers)),
                prefix: Hook(nameof(EnterReceivers)), finalizer: Hook(nameof(LeaveReceivers)));
        });
        WeaponHandling.ShotFired += Fired;
        Warm();
    }

    private static bool EnterReceivers(SurfaceImpactInfo __0)
    {
        if (_receiversDepth++ > 0) return true;
        _receiversPoint = __0 is null ? new UnityEngine.Vector3(float.NaN, 0, 0) : __0.rayHit.point;
        _receiversPath = __0 is null ? default : __0.impactVelocity;
        try { return Landed(__0); }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("round landing", error);
            return true;
        }
    }

    private static Exception LeaveReceivers(Exception __exception)
    {
        if (--_receiversDepth <= 0)
        {
            _receiversDepth = 0;
            try
            {
                if (__exception == null) PassOn();
            }
            catch (Exception error) { GameplayRuntime.ReportHandler("round passing on", error); }
            _receiversPoint = new UnityEngine.Vector3(float.NaN, 0, 0);
            _round = null;
            _struck = null;
        }
        return __exception;
    }

    // The node's zone; a player's from the round's path into them, while a projectile's receivers are being told.
    private static DamageZone ZoneOf(DamageNode node, out ZoneEffect effect, out int typeId)
    {
        var zone = DamageZones.OfLocal(node, out effect, out typeId);
        if (typeId != DamageZones.PlayerActor) return zone;
        if (_receiversDepth > 0 && !float.IsNaN(_receiversPoint.x))
            return DamageZones.OfPlayerAt(node, _receiversPoint, _receiversPath, out effect);
        effect = default;
        return DamageZone.Unknown;
    }

    private static string Struck() => string.Format(CultureInfo.InvariantCulture, "({0:0.00}, {1:0.00}, {2:0.00}) heading ({3:0.00}, {4:0.00}, {5:0.00})",
        _receiversPoint.x, _receiversPoint.y, _receiversPoint.z, _receiversPath.normalized.x, _receiversPath.normalized.y, _receiversPath.normalized.z);

    internal static void InstallAuthority()
    {
        // Single player and a listen host judge their own hits from the attacker's figures.
        InstallAttacker();
        if (_authority) return;
        _authority = true;
        Patch("server hit rules", harmony =>
        {
            harmony.Patch(Method(typeof(VailActor), nameof(VailActor.ReceivedImpactFromClient)),
                prefix: Hook(nameof(EnterRemote)), finalizer: Hook(nameof(LeaveRemote)));
            harmony.Patch(Method(typeof(VailActor), nameof(VailActor.ServerProcessImpact)),
                prefix: Hook(nameof(BeforeProcessImpact), HarmonyLib.Priority.High), postfix: Hook(nameof(AfterProcessImpact)),
                finalizer: Hook(nameof(FinishProcessImpact)));
            harmony.Patch(Method(typeof(StaggerController), nameof(StaggerController.OnHitNode)),
                prefix: Hook(nameof(BeforeStagger)));
            harmony.Patch(AccessTools.Method(typeof(VailActor), nameof(VailActor.ApplyImpactData), ReactArguments)
                ?? throw new MissingMethodException(nameof(VailActor), nameof(VailActor.ApplyImpactData)), prefix: Hook(nameof(BeforeHitReact)));
        });
        Warm();
    }

    // The first hit of a session would otherwise compile this path and bind the game types it reads, in its own frame.
    private static void Warm()
    {
        if (_warm) return;
        _warm = true;
        Warmup.PrepareSoon(typeof(CombatHooks), typeof(ServerCombatRules), typeof(DamageZones), typeof(CombatFeedback), typeof(CombatHit));
    }

    internal static void InstallHurt()
    {
        if (_hurt || GameBuild.IsDedicatedServer) return;
        _hurt = true;
        Patch("hits on the player", harmony =>
        {
            harmony.Patch(Method(typeof(PlayerStats), nameof(PlayerStats.Hit)), postfix: Hook(nameof(AfterPlayerHit)));
            // The game's landing damage is an Unknown hit from inside DoFallDamage; PlayerHurt names it a fall.
            harmony.Patch(Method(typeof(FirstPersonCharacter), nameof(FirstPersonCharacter.DoFallDamage)),
                prefix: Hook(nameof(EnterFall)), finalizer: Hook(nameof(LeaveFall)));
        });
    }

    private static void EnterFall() => _falling++;

    private static Exception LeaveFall(Exception __exception)
    {
        if (_falling > 0) _falling--;
        return __exception;
    }

    private static void Patch(string what, Action<HarmonyLib.Harmony> patch)
    {
        var harmony = Harmony();
        if (harmony == null)
        {
            RuntimeEntryPoint.LogSource?.LogWarning("Combat: " + what + " are off: Harmony patching is unavailable.");
            return;
        }
        try { patch(harmony); }
        catch (Exception error) { RuntimeEntryPoint.LogSource?.LogWarning("Combat: " + what + " are off: " + error.Message); }
    }

    // Each of these has one overload in the game.
    private static System.Reflection.MethodInfo Method(Type type, string name)
        => AccessTools.Method(type, name) ?? throw new MissingMethodException(type.Name, name);

    private static HarmonyMethod Hook(string name, int priority = HarmonyLib.Priority.Normal)
        => new(typeof(CombatHooks), name) { priority = priority };

    private static void BeforeHandleImpact(DamageNode __instance, IImpactData __1)
    {
        if (_impactDepth++ > 0)
        {
            if (_local && _plate != null && __1 is not null) BehindPlate(__1);
            return;
        }
        _local = false;
        if (__1 is null || __instance is null || __1.IsPlayerTrap) return;
        var type = __1.ImpactType;
        // Only melee impacts carry the player flag; for shots and throws the game itself asks the sender for its source,
        // and that source must be this machine's own player, not another player's round simulated here.
        if (type == ImpactType.Melee ? !__1.IsPlayer : !FromLocalPlayer(__1)) return;
        _local = true;
        _impactNode = __instance;
        _impactType = type;
        _impactRaw = __1.RemainingRawDamage;
        _impactBefore = __1.AccumulatedDamage;
        _impactMultiplier = float.NaN;
        _impactShare = 1f;
        if (type != ImpactType.Projectile) return;
        _impactProjectile = __1.ProjectileType;
        _impactSpeed = Speed(__1.Velocity);
        // Rounds the bullet simulation flies; arrows and thrown things keep the game's damage.
        if (BallisticTuning.DamageBySpeed && _impactProjectile is ImpactProjectileType.Bullet or ImpactProjectileType.HeavyBullet
            or ImpactProjectileType.ShotgunBuckshot or ImpactProjectileType.ShotgunSlug)
            _impactShare = BallisticTuning.DamageShare(_impactSpeed);
        if (_receiversDepth > 0) MeetPlate(__instance, __1);
    }

    private static float Speed(UnityEngine.Vector3 velocity) => velocity.magnitude;

    private static float Speed(float speed) => speed;

    private static bool FromLocalPlayer(IImpactData data)
    {
        var source = data.Sender?.GetSourceStimuli();
        if (source is null || source.WasCollected) return false;
        var local = LocalPlayer.PlayerStimuli;
        return local is not null && !local.WasCollected && local.Pointer == source.Pointer;
    }

    private static Exception AfterHandleImpact(DamageNode __instance, IImpactData __1, Exception __exception)
    {
        if (--_impactDepth > 0) return __exception;
        _impactDepth = 0;
        var local = _local;
        _local = false;
        _impactNode = null;
        if (_plate != null) LeavePlate();
        else if (local && __exception == null && _round != null && _receiversDepth > 0 && __instance is { WasCollected: false } && !__instance._isArmour)
            _struck = __instance;
        if (!local || __exception != null || !CombatFeedback.WantsPredictions || GameplayAuthority.Mode != GameplayMode.Client) return __exception;
        try
        {
            var damage = __1.AccumulatedDamage - _impactBefore;
            var zone = ZoneOf(__instance, out _, out var typeId);
            var marks = HitMarks.Hit;
            if (__instance._isArmour || __1.WasBlockedByArmor) marks |= HitMarks.Armour;
            if (__1.WasBlocked) marks |= HitMarks.Blocked;
            CombatFeedback.Predict(new HitConfirm(zone, marks, typeId, damage, true));
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("combat prediction", error); }
        return __exception;
    }

    private static void AfterDamageMultiplier(DamageNode __instance, bool __1, ref float __result)
    {
        if (_impactDepth == 0 || !_local || __instance is null) return;
        if (DamageZones.Enabled && _impactType == ImpactType.Projectile && !__1 && __result > 0)
        {
            ZoneOf(__instance, out var effect, out _);
            if (effect.Projectile > 0) __result *= effect.Projectile;
        }
        // Each node of the chain the impact passes is scaled alike, so the hit as a whole keeps the round's share.
        if (_impactType == ImpactType.Projectile && _impactShare < 1f && __result > 0) __result *= _impactShare;
        if (__instance.Pointer != _impactNode?.Pointer) return;
        _impactMultiplier = __result;
        if (BallisticTuning.Tracing && _impactType == ImpactType.Projectile)
            BallisticTuning.Trace(string.Format(CultureInfo.InvariantCulture, "{0} landed on {1} ({6}) at {2:0.#} m/s, damage share {3:0.###}, raw {4:0.##}, multiplier {5:0.###}",
                _impactProjectile, __instance._name, _impactSpeed, _impactShare, _impactRaw, __result, ZoneOf(__instance, out _, out var traced)
                    + (traced == DamageZones.PlayerActor ? " player" : "") + (_receiversDepth > 0 ? ", struck " + Struck() : ", no point")));
    }

    // As CombatEvidence names a remote hit: the connection's session, else the game's registration for it.
    private static void EnterRemote(VailHitEvent __0)
    {
        var remote = RemoteHit;
        if (remote.Depth++ > 0) return;
        remote.Event = __0;
        remote.Session = null;
        remote.Connection = 0;
        remote.SteamId = 0;
        var connection = __0?.RaisedBy;
        if (connection == null || connection.WasCollected) return;
        remote.Connection = connection.ConnectionId;
        remote.Session = ServerSessions.ResolveSource(connection);
        if (GameplayAuthority.TryGetKey(remote.Session, out var key)) remote.SteamId = key.SteamId;
        else if (GameServerManager.GetRegisteredClient(connection, out var steam)) remote.SteamId = steam.m_SteamID;
    }

    private static Exception LeaveRemote(Exception __exception)
    {
        if (--RemoteHit.Depth <= 0)
        {
            RemoteHit.Depth = 0;
            RemoteHit.Event = null;
            RemoteHit.Session = null;
        }
        return __exception;
    }

    // ServerProcessImpact(impactStimuli 0, damageNode 1, damage 2, sourceStimuli 3, senderDir 4, impactType 5, subImpactType 6,
    // statusEffects 7, impactVelocity 8, impactWeight 9, wasBlocked 10, blockedByArmor 11, criticalKnockdown 12, comboEnder 13,
    // hitHeadFromBehind 14, fromPlayer 15, fromPlayerTrap 16).
    private static void BeforeProcessImpact(VailActor __instance, DamageNode __1, ref float __2, ImpactType __5, int __6,
        Il2CppSystem.Collections.Generic.IReadOnlyList<StatusEffect> __7, float __9, bool __10, bool __11, ref bool __12, bool __13, bool __14,
        bool __15, bool __16, bool __runOriginal)
    {
        // A depth past the pool is a re-entrant hit; it passes as the game has it.
        if (_hitDepth >= Hits.Length) { _hitDepth++; return; }
        var slot = _hitDepth++;
        var hit = Hits[slot];
        hit.Reset();
        Started[slot] = 0;
        if (!__runOriginal || !__15 || __16 || __instance is null || __instance.WasCollected || !Wanted()) return;
        try
        {
            var started = Stopwatch.GetTimestamp();
            var remote = RemoteHit.Depth > 0 ? RemoteHit : null;
            if (remote != null)
            {
                hit.Session = remote.Connection;
                if (remote.SteamId != 0) hit.Attacker = new PlayerKey(remote.SteamId);
            }
            else
            {
                // A player hit on a dedicated server always comes from a client; one with no sender passes.
                if (GameplayAuthority.IsDedicated || !GameplayAuthority.TryGetLocalKey(out var local)) return;
                hit.Attacker = local;
                hit.ItemId = GameplayFeeders.HeldItem();
            }
            if (hit.Session == 0 && remote != null) return;
            hit.ActorTypeId = (int)__instance._id;
            hit.Impact = __5;
            hit.SubImpact = __6;
            hit.Claimed = __2;
            hit.Weight = __9;
            hit.Blocked = __10;
            hit.ComboEnder = __13;
            hit.FromBehind = __14;
            hit.Knockdown = __12;
            var node = __1 is { WasCollected: false } live ? live : null;
            if (node != null)
            {
                hit.Zone = DamageZones.Of(node, hit.ActorTypeId, out var effect, out _);
                hit.Effect = effect;
            }
            hit.Armour = __11 || node != null && node._isArmour;
            // A round that carries the KnockDown status (a bean bag) puts a creature down wherever it lands and however
            // little it hurts.
            if (__5 == ImpactType.Projectile && !__10 && __7 is not null && StatusEffect.ListContains(__7, StatusEffectType.KnockDown, out _))
                hit.KnockDownStatus = true;
            Expect(hit, node, __instance, remote);
            CombatEvidence.TryHealth(__instance, out var health);
            hit.HealthBefore = health;
            WasDead[slot] = __instance._isDead;
            ServerCombatRules.Judge(hit);
            __12 = hit.Knockdown;
            if (hit.KnockDownStatus && !__instance._isDead) Topple(__instance);
            if (hit.Damage != hit.Claimed)
            {
                __2 = hit.Damage;
                // The game applies the event's damage to the node again after this call; it takes the judged value too.
                if (remote?.Event is { WasCollected: false } hitEvent) hitEvent.Damage = hit.Damage;
            }
            Own[slot] = Stopwatch.GetTimestamp() - started;
            Started[slot] = started;
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("combat rules", error); }
    }

    private static void AfterProcessImpact(VailActor __instance, DamageNode __1)
    {
        var slot = _hitDepth - 1;
        if (slot < 0 || slot >= Hits.Length || Started[slot] == 0 || __instance is null || __instance.WasCollected) return;
        var hit = Hits[slot];
        var resumed = Stopwatch.GetTimestamp();
        try
        {
            var hasHealth = CombatEvidence.TryHealth(__instance, out var health);
            var dead = __instance._isDead;
            var killed = !WasDead[slot] && (dead || hasHealth && hit.HealthBefore > 0 && health <= 0);
            if (!dead) React(__instance, __1, hit);
            var marks = HitMarks.Hit;
            if (hit.Zone == DamageZone.Head) marks |= HitMarks.Head;
            if (hit.Armour) marks |= HitMarks.Armour;
            if (killed) marks |= HitMarks.Kill;
            if (hit.Blocked) marks |= HitMarks.Blocked;
            CombatFeedback.Confirm(hit.Session, new HitConfirm(hit.Zone, marks, hit.ActorTypeId, hit.Damage, false));
            ServerCombatRules.Report(hit, __instance.GetInstanceID(), health, killed,
                ServerCombatRules.Tracing && __1 is { WasCollected: false } node ? node._name : null, Own[slot] - resumed);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("combat report", error); }
    }

    private static Exception FinishProcessImpact(Exception __exception)
    {
        if (_hitDepth > 0) _hitDepth--;
        if (_hitDepth < Hits.Length) Started[_hitDepth] = 0;
        return __exception;
    }

    private static void BeforeStagger(ref float __1)
    {
        var slot = _hitDepth - 1;
        if (slot >= 0 && slot < Hits.Length && Started[slot] != 0) __1 *= Hits[slot].Stagger;
    }

    private static bool Wanted() => ServerCombatRules.Wanted || CombatFeedback.WantsConfirms;

    // What CombatMath says the hit should do. A local hit uses the attacker's own figures from the same impact. A remote
    // one always gets a finite ceiling from the server's own tables: the game's multiplier for the node (the zone's only
    // for a sender that applies the zones), the actor's largest when the client named no node it has, and fixed ceilings
    // for explosions and the impact types no player's weapon makes.
    private static void Expect(CombatHit hit, DamageNode node, VailActor actor, Remote remote)
    {
        if (remote == null)
        {
            // A local hit judged on another node than the one struck (the body behind a plate) has no figure to check.
            if (node == null || _impactDepth == 0 || !_local || _impactNode?.Pointer != node.Pointer || !float.IsFinite(_impactMultiplier)) return;
            if (hit.Impact == ImpactType.Projectile)
            {
                hit.Template = _impactRaw;
                hit.Multiplier = _impactMultiplier;
                hit.Expected = CombatMath.Projectile(new ProjectileInputs(hit.Template, hit.Multiplier));
            }
            else if (hit.Impact == ImpactType.Melee)
            {
                var factor = CombatMath.Factor(ModChannel.MeleeDamage, new CombatContext(hit.Attacker, hit.ItemId, CombatSide.Authority));
                hit.Template = CombatMath.TakeMeleeBase(_impactRaw);
                hit.Expected = CombatMath.Melee(new MeleeDamageInputs(hit.Template, Factors: factor, Node: _impactMultiplier));
                hit.Multiplier = _impactMultiplier * factor;
            }
            return;
        }
        switch (hit.Impact)
        {
            case ImpactType.Projectile:
                // The weapon may scale its ammunition's damage; the replicated right hand names it, and an unknown or
                // off-hand weapon (a bow) leaves the ammunition's own figure.
                hit.ItemId = RemoteHeldItem(remote);
                hit.Template = CombatMath.AmmoDamage((ImpactProjectileType)hit.SubImpact) * Item(hit.ItemId).AmmoScale;
                hit.Multiplier = node != null ? Native(node, hit.Impact, hit.SubImpact, hit.Blocked) * ZoneFactor(remote, hit.Effect)
                    : Largest(actor, hit.Impact, hit.SubImpact);
                hit.Expected = CombatMath.Projectile(new ProjectileInputs(hit.Template, hit.Multiplier)) + PlateShare(node);
                break;
            case ImpactType.Melee:
                hit.ItemId = RemoteHeldItem(remote);
                var bound = Item(hit.ItemId).MeleeBound;
                if (bound <= 0) bound = LargestMeleeBound();
                hit.Template = bound;
                var multiplier = node != null ? Native(node, hit.Impact, hit.SubImpact, hit.Blocked) : Largest(actor, hit.Impact, hit.SubImpact);
                hit.Expected = CombatMath.Melee(new MeleeDamageInputs(bound, PlatingBound, CombatMath.StrengthFactor(StrengthBound),
                    CombatMath.Factor(ModChannel.MeleeDamage, new CombatContext(hit.Attacker, hit.ItemId, CombatSide.Authority)), multiplier))
                    + PlateShare(node);
                hit.Multiplier = bound > 0 ? hit.Expected / bound : 0f;
                break;
            case ImpactType.Explosion:
                hit.Template = ExplosionCeiling;
                hit.Multiplier = node != null ? Native(node, hit.Impact, hit.SubImpact, hit.Blocked) : Largest(actor, hit.Impact, hit.SubImpact);
                hit.Expected = hit.Template * hit.Multiplier;
                break;
            default:
                hit.Template = OtherCeiling;
                hit.Multiplier = 1f;
                hit.Expected = OtherCeiling;
                break;
        }
    }

    // The node's multiplier as the game's GetDamageMultiplier picks it: blunt for non-lethal rounds, the larger of
    // projectile and sharp for spears, sharp for axes and blades, blunt for clubs, explosive for explosions; the blocking
    // multiplier is allowed too when the hit was blocked.
    private static float Native(DamageNode node, ImpactType impact, int sub, bool blocked)
    {
        var value = impact switch
        {
            ImpactType.Projectile => (ImpactProjectileType)sub switch
            {
                ImpactProjectileType.NonLethal => node._damageMultiplierBlunt,
                ImpactProjectileType.Spear => Math.Max(node._damageMultiplierProjectile, node._damageMultiplierSharp),
                _ => node._damageMultiplierProjectile
            },
            ImpactType.Melee => (ImpactMeleeType)sub switch
            {
                ImpactMeleeType.Blunt => node._damageMultiplierBlunt,
                ImpactMeleeType.Axe or ImpactMeleeType.Sharp => node._damageMultiplierSharp,
                _ => Math.Max(node._damageMultiplierBlunt, node._damageMultiplierSharp)
            },
            ImpactType.Explosion => node._damageMultiplierExplosive,
            _ => 1f
        };
        return blocked ? Math.Max(value, node._damageMultiplierBlocking) : value;
    }

    // A remote shot is priced with the zone's factor only for a sender whose game applies the zones; while one is being
    // withdrawn either figure passes.
    private static float ZoneFactor(Remote remote, ZoneEffect effect)
    {
        var factor = effect.Projectile > 0 ? effect.Projectile : 1f;
        return DamageZones.ForRemote(remote.Connection) switch
        {
            RemoteZones.Applies => factor,
            RemoteZones.Grace => Math.Max(1f, factor),
            _ => 1f
        };
    }

    // The client named a node the actor doesn't have: its largest multiplier for this kind of hit.
    private static float Largest(VailActor actor, ImpactType impact, int sub)
    {
        var controller = actor._damageController;
        var nodes = controller is null || controller.WasCollected ? null : controller._damageNodes;
        var largest = 0f;
        if (nodes is not null && !nodes.WasCollected)
            for (var i = 0; i < nodes.Count; i++)
                if (nodes[i] is { WasCollected: false } node) largest = Math.Max(largest, Native(node, impact, sub, true));
        return largest > 0 ? largest : 1f;
    }

    // A shot that meets an intact plate claims the plate's share as well as the body's.
    private static float PlateShare(DamageNode node)
    {
        var plate = node?._childDamageNode;
        if (plate is null || plate.WasCollected || !plate._isArmour || !plate._useBreak || plate._isBroken) return 0f;
        return Math.Max(0f, plate._breakAmount - plate._currentAppliedNodeDamage);
    }

    // The replicated right-hand item, read at most once a second per connection.
    private static int RemoteHeldItem(Remote remote)
    {
        if (remote?.Session == null) return 0;
        var now = Environment.TickCount64;
        if (HeldItems.TryGetValue(remote.Connection, out var held) && now - held.At < HeldItemMs) return held.ItemId;
        var item = ServerWorld.TryReadPlayerState(remote.Session, out var snapshot, out _) ? snapshot.RightHandHeldItemId : 0;
        HeldItems[remote.Connection] = (item, now);
        return item;
    }

    // Per weapon: the most it deals in one swing of any kind, before plating and strength, and its scale on ammunition
    // damage (never below 1 here, so the bound only ever widens).
    private static (float MeleeBound, float AmmoScale) Item(int itemId)
    {
        if (itemId <= 0) return (0f, 1f);
        if (Items.TryGetValue(itemId, out var known)) return known;
        known = Bounds(ItemDatabaseManager.ItemById(itemId));
        Items[itemId] = known;
        return known;
    }

    private static (float MeleeBound, float AmmoScale) Bounds(ItemData item)
    {
        var melee = item?.MeleeWeaponData;
        return (melee == null ? 0f : Math.Max(melee.Damage, Math.Max(melee.ChargeAttackDamage, melee.GroundSmashDamage)),
            item == null || !float.IsFinite(item.AmmoDamageMult) ? 1f : Math.Max(1f, item.AmmoDamageMult));
    }

    // The hardest swing of any weapon in the game, read once: the bound for a melee hit with no known weapon in hand.
    private static float LargestMeleeBound()
    {
        if (_largestMeleeBound >= 0) return _largestMeleeBound;
        var largest = 0f;
        var items = ItemDatabaseManager.Items;
        if (items is not null && !items.WasCollected)
            for (var i = 0; i < items.Count; i++)
                largest = Math.Max(largest, Bounds(items[i]).MeleeBound);
        return _largestMeleeBound = largest;
    }

    // Once the game has applied the hit: break the plate off, add the limp or the knockdown.
    private static void React(VailActor actor, DamageNode node, CombatHit hit)
    {
        if (hit.PopArmour && node is not null && !node.WasCollected)
        {
            var plate = node._isArmour ? node : node._childDamageNode;
            if (plate is not null && !plate.WasCollected && plate && plate._isArmour && plate._useBreak && !plate._isBroken) plate.ForceBreak();
        }
        if (hit.Limp <= 0 && !hit.KnockDownStatus) return;
        var effects = actor._statusEffectManager;
        if (effects is null || effects.WasCollected) return;
        if (hit.Limp > 0) effects.Add(StatusEffectType.Injured, hit.Limp);
        if (hit.KnockDownStatus) effects.Add(StatusEffectType.KnockDown, 1f);
    }

    // The game's hit reaction knocks a creature down when the hit staggers it while its knockdown level is up. A round
    // does neither by itself however hard it hits, so a hit that knocks down sets both as a power blow would; the
    // creature falls with its own animation and gets up as it does from one.
    private static void Topple(VailActor actor)
    {
        if (!actor._knockdownEnabled) return;
        actor._staggerLevel = Math.Max(actor._staggerLevel, actor._staggeredAmount);
        actor._knockdownLevel = Math.Max(actor._knockdownLevel, actor._knockdownAmount);
        (_toppling, _toppledAt) = (actor.Pointer, UnityEngine.Time.time);
    }

    // ApplyImpactData(location 0, impactType 1, subImpactType 2, ...), which the actor's hit action runs after the hit. The
    // game plays any non-lethal round as a light flinch, so the one that knocks down reacts as the slug it is fired as.
    private static void BeforeHitReact(VailActor __instance, ref int __2)
    {
        if (_toppling == IntPtr.Zero || __instance is null || __instance.Pointer != _toppling) return;
        _toppling = IntPtr.Zero;
        if (__2 != (int)ImpactProjectileType.NonLethal || UnityEngine.Time.time - _toppledAt > ToppleSeconds) return;
        __2 = (int)ImpactProjectileType.ShotgunSlug;
        if (BallisticTuning.Tracing) BallisticTuning.Trace(__instance.name + " reacts to the non-lethal round that knocks it down as a slug hit");
    }

    // Hit(damage 0, ignoreArmour 1, impactType 2, weight 3, isDemonic 4, attackerPos 5, blocked 6, checkHitDetectionState 7).
    private static void AfterPlayerHit(float __0, ImpactType __2, UnityEngine.Vector3 __5, bool __6)
    {
        if (__0 <= 0) return;
        var from = new System.Numerics.Vector3(__5.x, __5.y, __5.z);
        if (GameplayAuthority.TryGetLocalKey(out var local))
            GameplayEvents.Record(new GameplayEvent
            {
                Kind = GameplayEventKind.PlayerHurt, Actor = local, Trust = GameplayAuthority.LocalTrust, Amount = __0,
                ItemId = __6 ? 1 : 0, Position = from, Key = _falling > 0 ? "fall" : HurtKey(__2)
            });
        if (__5 == UnityEngine.Vector3.zero || !CombatFeedback.WantsHurt) return;
        CombatFeedback.RaiseHurt(new IncomingHit(from, __0, __2, __6));
    }

    // How a hit on a player was dealt, as PlayerHurt names it. Poison, fire and traps reach the game as Unknown; falls too,
    // which the local route tells apart by the landing that deals them.
    internal static string HurtKey(ImpactType type) => type switch
    {
        ImpactType.Melee => "melee",
        ImpactType.Projectile => "ranged",
        ImpactType.Explosion => "explosion",
        ImpactType.Demonic => "demonic",
        _ => "other"
    };

    // A test of the server's cut. The server's operator allows it (forge allow on), and only while the server cuts claims
    // can a joined client send its next shots or swings with their damage raised; nothing else is ever forged.
    internal static ServerHostReply Forge(string[] args)
    {
        if (args.Length >= 2 && args[1] == "allow")
        {
            if (!GameplayAuthority.IsAuthority)
                return ServerHostReply.Fail("unavailable", "combat.rules forge allow is the server's: run it on the host or the dedicated server.");
            if (args.Length != 3 || args[2] is not ("on" or "off")) return ServerHostReply.Fail("invalid-arguments", "combat.rules forge allow on|off");
            _forgeAllowed = args[2] == "on";
            RuntimeEntryPoint.LogSource?.LogWarning("Combat: forged test hits from joined clients are " + (_forgeAllowed ? "allowed" : "refused") + ".");
            return ServerHostReply.Ok(null, "Forged test hits " + (_forgeAllowed ? "allowed until the world ends." : "refused."));
        }
        if (GameplayAuthority.Mode != GameplayMode.Client || !GameplayNet.Welcomed)
            return ServerHostReply.Fail("unavailable", "combat.rules forge runs on a client joined to a Modstoke server, which judges the hits.");
        if (!ServerAllowsForge())
            return ServerHostReply.Fail("unavailable", "The server hasn't allowed forged test hits (combat.rules forge allow on), or it isn't cutting claims.");
        if (args.Length < 2 || !float.TryParse(args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var factor) || factor <= 1 || factor > 100)
            return ServerHostReply.Fail("invalid-arguments", "combat.rules forge <factor 1-100> [hits]");
        var hits = args.Length > 2 && int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? Math.Clamp(n, 1, 20) : 5;
        if (!_forge)
        {
            _forge = true;
            Patch("forged test hits", harmony => harmony.Patch(Method(typeof(VailActor), nameof(VailActor.OnImpactClient)),
                prefix: Hook(nameof(BeforeClientHit))));
        }
        _forgeFactor = factor;
        _forgeLeft = hits;
        RuntimeEntryPoint.LogSource?.LogWarning("Combat: the next " + hits + " shots or swings on NPCs go to the server with "
            + factor.ToString(CultureInfo.InvariantCulture) + "x their damage (combat.rules forge).");
        return ServerHostReply.Ok(null, "The next " + hits + " shots or swings are sent with " + factor.ToString(CultureInfo.InvariantCulture)
            + "x damage; the server's log says what it allowed.");
    }

    private static bool ServerAllowsForge()
        => _testKey != null && _testKey.TryGet(out var flags) && (flags & (ForgeAllowed | CutsClaims)) == (ForgeAllowed | CutsClaims);

    private static void BeforeClientHit(IImpactData __1)
    {
        if (_forgeLeft <= 0 || __1 is null) return;
        if (__1.ImpactType is not (ImpactType.Projectile or ImpactType.Melee)) return;
        if (!ServerAllowsForge() || !GameplayNet.Welcomed)
        {
            _forgeLeft = 0;
            return;
        }
        _forgeLeft--;
        var damage = __1.AccumulatedDamage;
        __1.AccumulateDamage(damage * (_forgeFactor - 1f));
        RuntimeEntryPoint.LogSource?.LogInfo(string.Format(CultureInfo.InvariantCulture, "Combat: forged hit sent with {0:0.##} damage instead of {1:0.##}.",
            __1.AccumulatedDamage, damage));
    }
}
