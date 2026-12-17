// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Modstoke.Loader;
using Vector3 = System.Numerics.Vector3;

namespace Modstoke.Sons.Gameplay;

/// <summary>What a server sees its joined players do: felled trees, finished builds, pickups, revives, Kelvin's finished
/// orders, sleep, days, deaths, movement, and the hits it routes to them.</summary>
/// <remarks>
/// Server only, game thread. Each event names the account the game registered for the player's connection, carries that
/// connection as its session, and is ServerObserved. A hook call with no remote connection is the listen host's own
/// action (its local feeders report it) or the world's (lightning, Kelvin), and is never published here. Requests that
/// another server policy may still refuse are held to the end of the frame and published only if none did. Handlers
/// never throw into the hooks: a policy hook treats a throwing handler as a refusal and would skip the game's own call.
/// A request's payload is the client's word, so evidence is published only when the server's own state backs it (a
/// tree near the player at a believable pace, a pickup the server holds, a revive of a downed player); the game's own
/// handling of the request is never touched, and what isn't counted is logged once a minute per player.
/// Movement, life and loading are sampled once a second from the server's own copy of each joined player.
/// </remarks>
internal static class RemoteFeeders
{
    private const float SamplePeriod = 1f, StillMetres = 0.25f, RunPace = 3.6f, TeleportPace = 30f;
    // The replicated locomotion speed below which a player isn't stepping; riding and gliding show none. The height
    // change in a second that, beyond the ground covered, makes a climb; the distance without steps that makes a ride.
    private const float SteppingSpeed = 0.05f, ClimbMetres = 0.6f, CarriedMetres = 1.5f;
    // A tree or a finished build happens once; a pickup or revive can repeat only after a moment.
    private const float OnceWindow = 600f, RepeatWindow = 5f;
    // A felled tree stands within this of the player who felled it, a second's walk included; felling takes several
    // swings, so one every four seconds with a few in hand is already quick.
    private const float TreeReach = 15f, TreeSeconds = 4f, TreeBurst = 3f;
    // An order Kelvin is given stays his giver's this long; one that ends sooner after starting failed rather than
    // finished. A sleep and its time jump arrive within SleepWindow of each other.
    private const float OrderMemory = 600f, OrderSeconds = 5f, SleepWindow = 300f;
    private const float DoubtLogSeconds = 60f;
    private const int DoubtKinds = 16;
    private static readonly List<(GameplayEvent Event, Func<bool> Refused)> Held = new();
    private static readonly List<Order> HeldOrders = new();
    private static readonly List<SleepRequest> HeldSleeps = new();
    private static readonly Dictionary<PlayerKey, Joined> Samples = new();
    private static readonly Dictionary<ulong, Order> Orders = new();
    private static readonly Dictionary<PlayerKey, Doubts> Uncounted = new();
    private static readonly List<PlayerKey> Gone = new();
    private static float _nextSample, _sleptAt = float.NegativeInfinity, _jumpedAt = float.NegativeInfinity;
    private static double _jumpHours;
    private static int _sampleRound;
    private static long _published;

    private sealed class Joined
    {
        internal uint Connection;
        internal Vector3 Position;
        internal float PositionAt;
        internal bool HasPosition;
        // Unknown until the first life read; a failed read keeps the last known state and its gate reasons.
        internal PlayerLifeState? Life;
        internal GateReason Reasons;
        // This player's replicated locomotion speed has been seen moving, so its absence means riding.
        internal bool StepsSeen;
        internal double TreeTokens = TreeBurst;
        internal float TreesAt;
        internal int Round;
        internal MoveMode Mode;
        internal float Metres;

        internal bool Alive => Life is null or PlayerLifeState.Alive;
    }

    // A joined player's order to Kelvin, and the order the game started for it.
    private sealed class Order
    {
        internal CompanionRequest Request;
        internal PlayerKey Player;
        internal uint Connection;
        internal float At;
        internal CompanionOrderReference Reference;
        // Kelvin stopped to rest and will take it up again; the order he restarts is still this one.
        internal bool Resting;
    }

    private sealed class Doubts
    {
        internal readonly SortedDictionary<string, int> Counts = new(StringComparer.Ordinal);
        internal float LoggedAt = float.NegativeInfinity;
    }

    internal static long Published => _published;

    internal static void Install()
    {
        ServerTreeSpawns.Receiving += OnTreeSpawn;
        ServerConstruction.CompletionObserved += OnCompletion;
        ServerPickups.Destroying += OnPickup;
        ServerPlayerRevives.Receiving += OnRevive;
        ServerPlayerHits.Receiving += OnPlayerHit;
        ServerCompanions.Receiving += OnCompanionOrder;
        ServerCompanions.Observed += OnCompanionObserved;
        ServerSleep.Receiving += OnSleep;
        GameClock.Jumped += OnJumped;
        GameClock.DayStarted += OnDay;
    }

    internal static void Reset()
    {
        Held.Clear();
        HeldOrders.Clear();
        HeldSleeps.Clear();
        Samples.Clear();
        Orders.Clear();
        Uncounted.Clear();
        GameplayDedupe.Clear();
        _sleptAt = _jumpedAt = float.NegativeInfinity;
    }

    /// <summary>The last position the server sampled for a joined player.</summary>
    internal static bool TryGetPosition(PlayerKey player, out Vector3 position)
    {
        position = default;
        if (!Samples.TryGetValue(player, out var sample) || !sample.HasPosition) return false;
        position = sample.Position;
        return true;
    }

    /// <summary>Publishes what nothing refused this frame. Runs just before the end-of-frame batch.</summary>
    internal static void Confirm()
    {
        if (Held.Count == 0 && HeldOrders.Count == 0 && HeldSleeps.Count == 0) return;
        foreach (var (e, refused) in Held)
            if (!refused() && Fresh(e)) Publish(e);
        Held.Clear();
        foreach (var order in HeldOrders)
            if (!order.Request.IsRejected && order.Reference != null) Orders[order.Request.RequestedTargetNetworkId] = order;
        HeldOrders.Clear();
        foreach (var request in HeldSleeps)
            if (!request.IsRejected) Slept(true, 0);
        HeldSleeps.Clear();
    }

    internal static void Sample(float now)
    {
        if (now < _nextSample) return;
        _nextSample = now + SamplePeriod;
        if (!BoltNetwork.isRunning || !BoltNetwork.isServer || (GameplayGate.World & GateReason.Loading) != 0)
        {
            if (Samples.Count > 0) Forget();
            return;
        }
        var round = ++_sampleRound;
        var immortal = GameplayGate.ImmortalPlayers();
        foreach (var player in ServerSessions.Players)
        {
            var session = player.Session;
            if (session.Status == ServerSessionStatus.Closed || !GameplayAuthority.TryGetKey(session, out var key)) continue;
            if (!Samples.TryGetValue(key, out var sample) || sample.Connection != session.ConnectionId)
                Samples[key] = sample = new Joined { Connection = session.ConnectionId, TreesAt = now };
            sample.Round = round;
            try { Observe(key, player.Binding, sample, immortal, now); }
            catch (Exception error) { GameplayRuntime.ReportHandler("remote sampler", error); }
        }
        foreach (var (key, sample) in Samples)
            if (sample.Round != round) Gone.Add(key);
        foreach (var key in Gone)
        {
            Samples.Remove(key);
            GameplayGate.SetRemote(key, GateReason.None);
        }
        Gone.Clear();
        LogDoubts(now);
    }

    internal static IEnumerable<string> Lines()
    {
        yield return BoltNetwork.isRunning && BoltNetwork.isServer
            ? Samples.Count + " joined player(s) sampled, " + _published + " remote events published"
            : "not a server";
        foreach (var (key, sample) in Samples)
            yield return key + " connection " + sample.Connection + " " + (sample.Life?.ToString() ?? "life unknown") + ", last move "
                + sample.Mode + " " + sample.Metres.ToString("0.0", CultureInfo.InvariantCulture) + " m, gate "
                + GameplayGate.Describe(GameplayGate.Closed(key));
    }

    // Life first: a player down or loading in neither moves nor gains, and the gate tells every mod so. Dying is down,
    // not dead: a revive costs nothing, and only reaching Dead from a known other state is a death.
    private static void Observe(PlayerKey key, PlayerHandle binding, Joined sample, bool immortal, float now)
    {
        if (ServerWorld.TryReadPlayerLife(binding, out var life, out _) && life.LifeState is { } state)
        {
            var was = sample.Life;
            sample.Life = state;
            sample.Reasons = state == PlayerLifeState.Alive ? GateReason.None : GateReason.Dead;
            if (life.KnownView is PlayerView.Loading) sample.Reasons |= GateReason.Loading;
            else if (life.KnownView is PlayerView.PlaneCrash or PlayerView.WakingUp) sample.Reasons |= GateReason.Cutscene;
            if (state == PlayerLifeState.Dead && was is { } before && before != PlayerLifeState.Dead)
                Publish(Remote(GameplayEventKind.PlayerDied, key, sample.Connection));
        }
        GameplayGate.SetRemote(key, sample.Reasons | (immortal ? GateReason.Immortal : GateReason.None));
        if (!ServerWorld.TryReadPlayerPose(binding, out var pose, out _)) return;
        var had = sample.HasPosition;
        var travel = pose.Position - sample.Position;
        var seconds = Math.Max(SamplePeriod / 4, now - sample.PositionAt);
        sample.Position = pose.Position;
        sample.PositionAt = now;
        sample.HasPosition = true;
        sample.Metres = 0;
        if (!had || (sample.Reasons & (GateReason.Dead | GateReason.Loading)) != 0) return;
        var mode = MoveMode.Walk;
        var stepping = true;
        var across = new System.Numerics.Vector2(travel.X, travel.Z).Length();
        if (ServerWorld.TryReadPlayerMovement(binding, out var move, out _))
        {
            if (move.ZipLineAttached || move.DrivingGolfCart || move.PassengerGolfCart || move.OnRaft) mode = MoveMode.Ride;
            else if (move.InWater) mode = MoveMode.Swim;
            // The replicated climb speed isn't zero on foot, so a climb is told by the pose: more up or down than across.
            else if (Math.Abs(travel.Y) > Math.Max(ClimbMetres, across)) mode = MoveMode.Climb;
            stepping = Math.Abs(move.RawOverallSpeed) > SteppingSpeed || Math.Abs(move.RawHorizontalSpeed) > SteppingSpeed;
            sample.StepsSeen |= stepping;
        }
        // On foot only the ground covered counts, and its pace tells a walk from a run (2.6 and 5.4 m/s in the game).
        // Covering ground without stepping is being carried: a vehicle, a glider, a sled. A player slowing to a stop
        // reads as not stepping for the last of it, so only a real distance counts as carried.
        var metres = mode is MoveMode.Walk ? across : travel.Length();
        var pace = metres / seconds;
        if (mode is MoveMode.Walk && sample.StepsSeen && !stepping && metres >= CarriedMetres) mode = MoveMode.Ride;
        else if (mode is MoveMode.Walk && pace > RunPace) mode = MoveMode.Run;
        if (pace > MaxPace(mode)) mode = MoveMode.Ride;
        sample.Mode = mode;
        sample.Metres = metres;
        if (metres < StillMetres || pace > TeleportPace) return;
        Publish(Remote(GameplayEventKind.Moved, key, sample.Connection) with
        {
            Amount = metres, Key = mode.ToString(), Position = pose.Position
        });
    }

    // As the local sampler's limits, in metres a second: above the game's own speeds with room for buffs and slopes.
    private static float MaxPace(MoveMode mode) => mode switch
    {
        MoveMode.Walk => 4.5f,
        MoveMode.Run => 9f,
        MoveMode.Swim => 6f,
        MoveMode.Climb => 4f,
        _ => TeleportPace
    };

    private static void Forget()
    {
        foreach (var key in Samples.Keys) Gone.Add(key);
        foreach (var key in Gone) GameplayGate.SetRemote(key, GateReason.None);
        Gone.Clear();
        Samples.Clear();
    }

    private static void OnTreeSpawn(TreeSpawnRequest request)
    {
        try
        {
            if (!TryActor(request.SourceSession, request.RegisteredSteamId, request.SourceConnectionId, out var key, out var connection)) return;
            // The game spawns one falling tree per tree; a repeat of the same tree's event is dropped there and here.
            var node = request.RequestedGuidParsed ? Node(Guid.Parse(request.RequestedGuid)) : 0;
            var doubt = node == 0 ? "without a tree id"
                : !Samples.TryGetValue(key, out var sample) || !sample.HasPosition ? "before the server placed the player"
                : Vector3.Distance(sample.Position, request.RequestedPosition) > TreeReach ? "far from the player"
                : !TakeTree(sample) ? "faster than one every " + TreeSeconds + " s"
                : null;
            if (doubt != null)
            {
                Doubt(key, GameplayEventKind.TreeFelled, doubt);
                return;
            }
            Held.Add((Remote(GameplayEventKind.TreeFelled, key, connection) with
            {
                NodeId = node, Position = request.RequestedPosition
            }, () => request.IsRejected));
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("remote trees", error); }
    }

    private static bool TakeTree(Joined sample)
    {
        var now = UnityEngine.Time.unscaledTime;
        sample.TreeTokens = Math.Min(TreeBurst, sample.TreeTokens + (now - sample.TreesAt) / TreeSeconds);
        sample.TreesAt = now;
        if (sample.TreeTokens < 1) return false;
        sample.TreeTokens--;
        return true;
    }

    private static void OnCompletion(BlueprintCompletionObservation observation)
    {
        try
        {
            var source = observation.Source;
            if (observation.Outcome != ConstructionCallOutcome.Returned || source == null
                || !TryActor(source.SourceSession, source.RegisteredSteamId, source.SourceConnectionId, out var key, out var connection)) return;
            // Observed after the game's own call returned, so there is nothing left to refuse it.
            var e = Remote(GameplayEventKind.StructureCompleted, key, connection) with
            {
                ItemId = observation.RecipeId ?? 0, NodeId = observation.BlueprintNetworkId ?? 0
            };
            if (Fresh(e)) Publish(e);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("remote construction", error); }
    }

    // Only a pickup the server itself holds, of the item the request names; read before the game removes it.
    private static void OnPickup(PickupDestroyRequest request)
    {
        try
        {
            if (request.RequestedFakeDrop || request.RequestedItemId <= 0
                || !TryActor(request.SourceSession, request.RegisteredSteamId, request.SourceConnectionId, out var key, out var connection)) return;
            var item = request.RequestedItemId;
            var doubt = request.RequestedPickupNetworkId == 0 ? "without a pickup id"
                : !request.TryReadTargetPickup(out var pickup, out var status) ? "of a pickup the server doesn't hold (" + status + ")"
                : pickup.ComponentItemId != item && pickup.InstanceItemId != item && pickup.PrefabItemId != item ? "of another item"
                : null;
            if (doubt != null)
            {
                Doubt(key, GameplayEventKind.ItemPickedUp, doubt);
                return;
            }
            Held.Add((Remote(GameplayEventKind.ItemPickedUp, key, connection) with
            {
                ItemId = item, Amount = 1, NodeId = request.RequestedPickupNetworkId
            }, () => request.IsRejected));
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("remote pickups", error); }
    }

    // Only a revive of another player the server sees down, read before the game revives them.
    private static void OnRevive(PlayerReviveRequest request)
    {
        try
        {
            if (!TryActor(request.SourceSession, request.RegisteredSteamId, request.SourceConnectionId, out var key, out var connection)) return;
            var target = request.RequestedTargetNetworkId;
            var doubt = target == 0 ? "without a player id"
                : !TryFindPlayer(target, out var binding) ? "of no player in the world"
                : binding.PlayerSession != null && ReferenceEquals(binding.PlayerSession, request.SourceSession) ? "of themselves"
                : !ServerWorld.TryReadPlayerLife(binding, out var life, out _) || life.LifeState != PlayerLifeState.Dying ? "of a player who wasn't down"
                : null;
            if (doubt != null)
            {
                Doubt(key, GameplayEventKind.PlayerRevived, doubt);
                return;
            }
            Held.Add((Remote(GameplayEventKind.PlayerRevived, key, connection) with { NodeId = target }, () => request.IsRejected));
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("remote revives", error); }
    }

    // A hit the server routes to a joined player, as asked for: the player's own machine then decides whether it was
    // blocked and what it costs. The listen host's own player is told by its own machine's hit instead.
    private static void OnPlayerHit(PlayerHitRequest request)
    {
        try
        {
            if (request.RequestedDamage <= 0) return;
            var target = request.RoutedEntityNetworkId ?? request.RequestedTargetNetworkId;
            if (target == 0 || !TryFindPlayer(target, out var binding) || binding.IsLocalPlayer || binding.PlayerSession is not { } session
                || !GameplayAuthority.TryGetKey(session, out var key)) return;
            Held.Add((new GameplayEvent
            {
                Kind = GameplayEventKind.PlayerHurt, Actor = key, Session = session.ConnectionId, Trust = Trust.ServerObserved,
                Amount = request.RequestedDamage, Key = Combat.CombatHooks.HurtKey((ImpactType)request.RequestedImpactType),
                Position = request.ClaimedAttackerPosition
            }, () => request.IsRejected));
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("remote player hits", error); }
    }

    private static bool TryFindPlayer(ulong networkId, out PlayerHandle binding)
    {
        foreach (var player in ServerSessions.Players)
            if (player.Binding is { } joined && joined.NetworkId == networkId)
            {
                binding = joined;
                return true;
            }
        return ServerWorld.TryCaptureLocalPlayerBinding(out binding, out _) && binding.NetworkId == networkId;
    }

    // Kelvin's orders pass this hook only from joined players. The order the game starts for one is remembered, and only
    // that order finishing is theirs; the host's own orders never pass here and are never pinned on anyone.
    private static void OnCompanionOrder(CompanionRequest request)
    {
        try
        {
            if (TryActor(request.SourceSession, request.SourceSession?.RegisteredSteamId, request.SourceConnectionId, out var key, out var connection))
                HeldOrders.Add(new Order
                {
                    Request = request, Player = key, Connection = connection, At = UnityEngine.Time.unscaledTime
                });
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("remote companions", error); }
    }

    private static void OnCompanionObserved(CompanionObservation observation)
    {
        try
        {
            if (observation.Kind is CompanionObservationKind.OrderSelectionReturned or CompanionObservationKind.OrderRunReturned)
            {
                // Only an order this call started; a refusal or Follow leaves the earlier one running, and that isn't theirs.
                if (observation.After is not { ActiveOrder.Reference: { } started } after
                    || observation.Before?.ActiveOrder?.Reference?.RefersToSameOrder(started) == true) return;
                // Runs inside the order's own dispatch, before the end of the frame confirms it.
                var given = HeldOrders.FindLast(o => o.Request.RequestedTargetNetworkId == after.NetworkId);
                if (given != null) given.Reference = started;
                else if (Orders.TryGetValue(after.NetworkId, out var resting) && resting.Resting)
                {
                    resting.Reference = started;
                    resting.Resting = false;
                    resting.At = UnityEngine.Time.unscaledTime;
                }
                return;
            }
            if (observation.Kind != CompanionObservationKind.CompletionReturned || observation.Before is not { ActiveOrder: { } ended } before
                || !Orders.TryGetValue(before.NetworkId, out var order) || order.Reference == null
                || ended.Reference?.RefersToSameOrder(order.Reference) != true) return;
            // A rest pause ends the order only to start it again; the giver keeps it.
            if (observation.RestartAfterRest == true)
            {
                order.Resting = true;
                return;
            }
            Orders.Remove(before.NetworkId);
            if (UnityEngine.Time.unscaledTime - order.At > OrderMemory || UnityEngine.Time.time - ended.NativeStartTime < OrderSeconds) return;
            Publish(Remote(GameplayEventKind.CompanionOrderCompleted, order.Player, order.Connection) with
            {
                NodeId = before.NetworkId, Key = ended.Kind.ToString()
            });
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("remote companions", error); }
    }

    // The game's sleep event and the time jump it causes together are a night's sleep for everyone joined; either alone
    // (a vote that failed, a clock set by a command) is not.
    private static void OnSleep(SleepRequest request) => HeldSleeps.Add(request);

    private static void OnJumped(TimeJump jump)
    {
        if (BoltNetwork.isRunning && BoltNetwork.isServer) Slept(false, jump.Hours);
    }

    private static void Slept(bool sleepEvent, double hours)
    {
        var now = UnityEngine.Time.unscaledTime;
        if (sleepEvent) _sleptAt = now;
        else
        {
            _jumpedAt = now;
            _jumpHours = hours;
        }
        if (now - _sleptAt > SleepWindow || now - _jumpedAt > SleepWindow) return;
        // The game cuts a sleep short between the sleep event and the jump it makes instead.
        var interrupted = GameplayFeeders.InterruptedSince(Math.Min(_sleptAt, _jumpedAt) - 1f) ? GameplayFeeders.Interrupted : null;
        _sleptAt = _jumpedAt = float.NegativeInfinity;
        foreach (var (key, sample) in Samples)
            if (sample.Alive) Publish(Remote(GameplayEventKind.Slept, key, sample.Connection) with { Amount = (float)_jumpHours, Key = interrupted });
    }

    private static void OnDay(int day)
    {
        if (!BoltNetwork.isRunning || !BoltNetwork.isServer) return;
        foreach (var (key, sample) in Samples)
            if (sample.Alive) Publish(Remote(GameplayEventKind.DaySurvived, key, sample.Connection) with { ItemId = day });
    }

    // The same remote action reported twice is one action: a tree or a build happens once, a pickup or a revive can
    // only repeat after a moment.
    private static bool Fresh(in GameplayEvent e) => e.NodeId == 0 || GameplayDedupe.First(e.Kind, e.Actor, e.NodeId,
        UnityEngine.Time.unscaledTime, e.Kind is GameplayEventKind.TreeFelled or GameplayEventKind.StructureCompleted ? OnceWindow : RepeatWindow);

    // Evidence the server's own state didn't back, counted per player and reason for the log.
    private static void Doubt(PlayerKey player, GameplayEventKind kind, string reason)
    {
        if (!Uncounted.TryGetValue(player, out var doubts)) Uncounted[player] = doubts = new Doubts();
        var line = kind + " " + reason;
        if (!doubts.Counts.ContainsKey(line) && doubts.Counts.Count >= DoubtKinds) line = "other";
        doubts.Counts[line] = doubts.Counts.GetValueOrDefault(line) + 1;
    }

    private static void LogDoubts(float now)
    {
        foreach (var (player, doubts) in Uncounted)
        {
            if (doubts.Counts.Count == 0 || now - doubts.LoggedAt < DoubtLogSeconds) continue;
            doubts.LoggedAt = now;
            RuntimeEntryPoint.LogSource?.LogInfo("Gameplay: not counted for " + player + " (their game's request went ahead): "
                + string.Join(", ", doubts.Counts.Select(d => d.Value + " " + d.Key)) + ".");
            doubts.Counts.Clear();
        }
    }

    // A call with no remote connection is the host's own or the world's, never a joined player's.
    private static bool TryActor(ServerSession session, ulong? registered, uint? connection, out PlayerKey key, out uint id)
    {
        key = PlayerKey.None;
        id = connection ?? 0;
        if (id == 0) return false;
        if (!GameplayAuthority.TryGetKey(session, out key) && registered is { } steam and not 0) key = new PlayerKey(steam);
        return key.IsValid;
    }

    private static GameplayEvent Remote(GameplayEventKind kind, PlayerKey key, uint connection) => new()
    {
        Kind = kind, Actor = key, Session = connection, Trust = Trust.ServerObserved,
        Position = TryGetPosition(key, out var position) ? position : default
    };

    private static void Publish(in GameplayEvent e)
    {
        _published++;
        GameplayEvents.Record(e);
    }

    // The tree's GUID folded into a node id, so the same tree reads the same on every report.
    private static ulong Node(Guid guid)
    {
        Span<byte> bytes = stackalloc byte[16];
        guid.TryWriteBytes(bytes);
        return BitConverter.ToUInt64(bytes[..8]) ^ BitConverter.ToUInt64(bytes[8..]);
    }
}
