// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Modstoke.Loader;
using global::Sons.PlayerActions;
using NativeGameState = global::Sons.Save.GameState;
using NativePlayerState = global::Sons.Player.PlayerState;

namespace Modstoke.Sons.Gameplay;

// The authority's side: story progress in one world document, orientation and the tracked objective in each player's
// record, both moved on by events as they are delivered, by story values and codex marks read a few times a second,
// and by GPS places and nearness for the players who can be checked. A world read for the first time fills in from the
// save quietly, so a finished thread loads as done with nothing announced.
public static partial class Objectives
{
    private const float StateSeconds = 1f, NearSeconds = 0.5f;
    private const int PoiReadsPerTick = 256;
    // Evidence from a player held still by these counts for nothing; the inventory's pause is ordinary play.
    private const GateReason Holding = GateReason.Creative | GateReason.Dead | GateReason.Loading | GateReason.Cutscene;
    private static readonly List<IDisposable> Subscriptions = new();
    private static readonly HashSet<PlayerKey> Readers = new();
    private static IWorldState<WorldRecord> _world;
    private static IPlayerRecords<PlayerRecord> _players;
    private static float _nextState, _nextNear;
    private static bool _backfilled, _stateSoon, _quietPass, _placesSoon;
    // While the save is read back, the local view syncs once at the end rather than after every objective. A new game's
    // story opened in that read is told at the next tick, in a frame of its own: told inside the read, the views and the
    // toast they post shared its frame.
    private static bool _deferSync, _syncDeferred;
    private static readonly List<int> Untold = new();
    private static int _poiCursor = -1, _poiFound;
    private static string _poiPrefix;
    private static long _advanced, _refused;

    private static void InstallRecords()
    {
        _world = GameplayStore.RegisterWorld<WorldRecord>(ModId, "objectives", WorldRecord.Version, MigrateWorld, () => new WorldRecord());
        _players = GameplayStore.RegisterPlayers<PlayerRecord>(ModId, "objectives.player", PlayerRecord.Version, MigratePlayer,
            () => new PlayerRecord());
        // A long-unseen player keeps what they finished and where they are; the counts toward a step go.
        _players.SetCompaction(record =>
        {
            foreach (var progress in record.Objectives.Values) progress.Counts = null;
            return record;
        });
        _world.Loaded += () => _stateSoon = true;
        _players.Loaded += player => MarkPlayer(player, true);
    }

    // Started with the first objectives, once: claims of a joined player's own device use, and GPS places, are taken
    // on every side so a joined client sends its own.
    private static void StartEvidence()
    {
        // A reload in development can bring kinds the first objectives didn't use.
        foreach (var kind in ByKind.Keys.Append(GameplayEventKind.PointOfInterestDiscovered))
            if (SubscribedKinds.Add(kind)) Subscriptions.Add(GameplayEvents.Subscribe(kind, OnEvent));
        if (_claiming) return;
        _claiming = true;
        Subscriptions.Add(GameplayClaims.Accept(GameplayEventKind.Custom, new ClaimTerms(6, 60)));
        Subscriptions.Add(GameplayClaims.Accept(GameplayEventKind.PointOfInterestDiscovered, new ClaimTerms(4, 30)));
        Codex.Unlocked += OnCodex;
    }

    /// <summary>Reads story values and codex marks again at the next tick, as after a console change.</summary>
    internal static void Poke() => _stateSoon = true;

    private static readonly HashSet<GameplayEventKind> SubscribedKinds = new();
    private static bool _claiming;

    // A joined player's Journal said hello: their own orientation opens as this machine's player's did.
    private static void OpenFor(PlayerKey player)
    {
        if (!Ready || !_backfilled || !_world.TryRead(out var world)) return;
        var start = new GameplayEvent
        {
            Kind = GameplayEventKind.Custom, Key = world.Start == WorldRecord.New ? "world.new" : "world.old", Trust = Trust.ServerAuthored,
            Actor = player
        };
        foreach (var def in _defs)
            if (def.Scope == ObjectiveScope.Player && Find(def, player, true, out _) is { State: ObjectiveState.Hidden }) Open(def, player, start, true);
    }

    private static bool Ready => GameplayAuthority.IsAuthority && _world is { IsReady: true, IsReadOnly: false }
        && _players is { IsReady: true };

    private static void ResetAuthority()
    {
        Readers.Clear();
        Untold.Clear();
        _backfilled = _stateSoon = _placesSoon = false;
        _quietPass = true;
        _poiCursor = -1;
        _poiFound = 0;
    }

    private static void TickAuthority(float now)
    {
        if (!Ready) return;
        if (!_backfilled)
        {
            Backfill();
            return;
        }
        if (Untold.Count > 0)
        {
            foreach (var index in Untold) SyncLocal(index, false);
            Untold.Clear();
            return;
        }
        if (_placesSoon && GameplayAuthority.TryGetLocalKey(out var local))
        {
            _placesSoon = false;
            StatePass(_placePhases, local, quiet: false);
        }
        if (now >= _nextNear && _nearPhases.Length > 0)
        {
            _nextNear = now + NearSeconds;
            NearPass();
        }
        if (now < _nextState && !_stateSoon) return;
        _nextState = now + StateSeconds;
        _stateSoon = false;
        var quiet = _quietPass;
        _quietPass = false;
        foreach (var player in Candidates()) StatePass(_flagPhases, player, quiet);
        if (_variantDefs.Length > 0) VariantPass(quiet);
        if (_codexPhases.Length > 0)
            foreach (var player in Candidates()) StatePass(_codexPhases, player, quiet);
    }

    // Whose records the state passes look at: this machine's player and the joined players whose Journal said hello.
    private static IEnumerable<PlayerKey> Candidates()
    {
        if (GameplayAuthority.TryGetLocalKey(out var local)) yield return local;
        foreach (var reader in Readers)
            if (reader != local) yield return reader;
    }

    // ---- evidence ----

    private static void OnEvent(in GameplayEvent e)
    {
        if (e.Kind == GameplayEventKind.PointOfInterestDiscovered && e.Session == 0) _placesSoon = true;
        if (!Ready || !_backfilled || !ByKind.TryGetValue(e.Kind, out var index)) return;
        // world.new and world.old are the authority's own word on how the story starts; nobody else may say them.
        if (e.Kind == GameplayEventKind.Custom && e.Trust != Trust.ServerAuthored && e.Key != null
            && e.Key.StartsWith("world.", StringComparison.Ordinal)) return;
        // Mods publish their events without naming the player; one from this machine is its own player's.
        var actor = e.Actor;
        if (!actor.IsValid && e.Session == 0) GameplayAuthority.TryGetLocalKey(out actor);
        if (!actor.IsValid || (GameplayGate.Closed(actor) & Holding) != 0) return;
        Visit(index.Any, e, actor);
        if (e.Key != null && index.ByKey.TryGetValue(e.Key, out var keyed)) Visit(keyed, e, actor);
        if (e.ItemId != 0 && index.ByItem.TryGetValue(e.ItemId, out var items)) Visit(items, e, actor);
        if (e.ActorTypeId != 0 && index.ByActor.TryGetValue(e.ActorTypeId, out var actors)) Visit(actors, e, actor);
    }

    // Subs are filed opening first and in the order objectives load, so an event that opens an objective, or finishes
    // the one another waits on, also counts toward the step it opens on.
    private static void Visit(Sub[] subs, in GameplayEvent e, PlayerKey actor)
    {
        foreach (var sub in subs)
        {
            if (!sub.Leaf.Matches(e)) continue;
            var def = _defs[sub.Def];
            var progress = Find(def, actor, true, out var owner);
            if (progress == null) continue;
            var phase = progress.State == ObjectiveState.Hidden ? -1 : progress.State == ObjectiveState.Open ? progress.Step : -2;
            if (phase != sub.Phase || phase == -1 && !Openable(def, owner)) continue;
            var counts = Counts(def, progress);
            var slot = sub.Leaf.Slot;
            if (counts[slot] >= sub.Leaf.Count) continue;
            counts[slot]++;
            Settle(def, owner, progress, false, new Vector2(e.Position.X, e.Position.Z), e.Position != default);
            Written(def, owner, false);
        }
    }

    private static void OnCodex(CodexUnlocked unlocked)
    {
        if (Ready && _backfilled && _codexPhases.Length > 0) StatePass(_codexPhases, unlocked.Player, unlocked.Quiet);
    }

    // Story values, GPS places and codex marks: each leaf of the phases given, for a player (and the world's shared
    // threads), counted once seen true.
    private static void StatePass(int[] phases, PlayerKey player, bool quiet)
    {
        foreach (var code in phases)
        {
            var def = _defs[code / PhaseBits];
            var phase = code % PhaseBits == OpeningPhase ? -1 : code % PhaseBits;
            var progress = Find(def, player, def.Scope == ObjectiveScope.World || Reads(player), out var owner);
            if (progress == null || !InPhase(def, owner, progress, phase)) continue;
            var counts = Counts(def, progress);
            var changed = false;
            foreach (var leaf in Condition.Leaves(phase < 0 ? def.Opens : def.Steps[phase].Done))
            {
                if (counts[leaf.Slot] > 0 || !Seen(leaf, player)) continue;
                counts[leaf.Slot] = 1;
                changed = true;
            }
            if (!changed) continue;
            Settle(def, owner, progress, quiet, default, false);
            Written(def, owner, quiet);
        }
    }

    // How a finished thread ended, from the first of its last step's story values that is set; read until one is.
    private static void VariantPass(bool quiet)
    {
        foreach (var index in _variantDefs)
        {
            var def = _defs[index];
            foreach (var player in def.Scope == ObjectiveScope.World ? WorldOnly : Candidates())
            {
                var progress = Find(def, player, false, out var owner);
                if (progress is not { State: ObjectiveState.Done, Variant: 0 }) continue;
                var variants = def.Steps[^1].Variants;
                for (var i = 0; i < variants.Length; i++)
                    if (FlagSet(variants[i].Flag))
                    {
                        progress.Variant = (byte)(i + 1);
                        Written(def, owner, quiet);
                        break;
                    }
            }
        }
    }

    private static readonly PlayerKey[] WorldOnly = { PlayerKey.None };

    private static bool FlagSet(string name) => NativeGameState.TryGet(name, out var value) && value != null && value._SaveValue_k__BackingField > 0;

    private static bool Seen(Condition.Leaf leaf, PlayerKey player)
    {
        switch (leaf)
        {
            case Condition.FlagLeaf flag:
                return FlagSet(flag.Name);
            case Condition.ObjectiveLeaf other:
                return other.Index >= 0 && other.Index < _defs.Length && Find(_defs[other.Index], player, false, out _) is { State: ObjectiveState.Done };
            case Condition.CodexLeaf codex:
                return Codex.TryGetMark(player, codex.Entry, out _);
            case Condition.PlaceLeaf place:
                // The save's GPS places are this machine's player's own; a joined player's aren't readable here.
                return GameplayAuthority.TryGetLocalKey(out var local) && local == player
                    && PlayerPointsOfInterest.GetPointOfInterestState(place.Name);
            default:
                return false;
        }
    }

    private static void NearPass()
    {
        foreach (var player in Candidates())
        {
            if (!TryPosition(player, out var at) || (GameplayGate.Closed(player) & Holding) != 0) continue;
            foreach (var code in _nearPhases)
            {
                var def = _defs[code / PhaseBits];
                var phase = code % PhaseBits == OpeningPhase ? -1 : code % PhaseBits;
                var progress = Find(def, player, def.Scope == ObjectiveScope.World || Reads(player), out var owner);
                if (progress == null || !InPhase(def, owner, progress, phase)) continue;
                var counts = Counts(def, progress);
                var changed = false;
                foreach (var leaf in Condition.Leaves(phase < 0 ? def.Opens : def.Steps[phase].Done))
                    if (leaf is Condition.NearLeaf near && counts[leaf.Slot] == 0
                        && Vector2.DistanceSquared(near.Centre, at) <= near.Radius * near.Radius)
                    {
                        counts[leaf.Slot] = 1;
                        changed = true;
                    }
                if (!changed) continue;
                Settle(def, owner, progress, false, at, true);
                Written(def, owner, false);
            }
        }
    }

    private static bool TryPosition(PlayerKey player, out Vector2 at)
    {
        at = default;
        Vector3 position;
        if (GameplayAuthority.TryGetLocalKey(out var local) && local == player)
        {
            position = GameplayFeeders.LocalPosition();
            if (position == default) return false;
        }
        else if (!RemoteFeeders.TryGetPosition(player, out position)) return false;
        at = new Vector2(position.X, position.Z);
        return true;
    }

    // ---- progress ----

    // Moves an objective on as far as its counters allow: opening, then step after step, and on finishing, opens what
    // waited on it. A step marked "mark" keeps where its evidence happened, for a later step to point back to.
    private static void Settle(ObjectiveDefinition def, PlayerKey owner, Progress progress, bool quiet, Vector2 at, bool hasPosition)
    {
        var finished = false;
        for (var guard = 0; guard <= def.Steps.Count + 1; guard++)
        {
            if (progress.State == ObjectiveState.Hidden)
            {
                if (!Openable(def, owner) || def.Opens != null && !def.Opens.Met(progress.Counts)) break;
                progress.State = ObjectiveState.Open;
                progress.Step = 0;
                progress.Counts = new int[def.Steps[0].Slots];
                _stateSoon = true;
                Log(def, owner, "opened", quiet);
                continue;
            }
            if (progress.State != ObjectiveState.Open) break;
            var step = def.Steps[Math.Min(progress.Step, def.Steps.Count - 1)];
            if (!step.Done.Met(progress.Counts)) break;
            if (step.Mark && hasPosition) progress.Mark = new[] { at.X, at.Y };
            if (progress.Step + 1 < def.Steps.Count)
            {
                progress.Step++;
                progress.Counts = new int[def.Steps[progress.Step].Slots];
                _stateSoon = true;
                continue;
            }
            progress.State = ObjectiveState.Done;
            progress.Counts = null;
            progress.Hours = Math.Round(GameClock.GameHours, 2);
            finished = true;
            _stateSoon = true;
            Log(def, owner, "finished", quiet);
            break;
        }
        if (!finished) return;
        // What waited on this one opens now, in the same scope and for the same player, told after the finish itself.
        Written(def, owner, quiet);
        foreach (var waiting in _defs)
        {
            if (waiting.After != def.Index) continue;
            var next = Find(waiting, owner, true, out var nextOwner);
            if (next == null || next.State != ObjectiveState.Hidden) continue;
            Settle(waiting, nextOwner, next, quiet, at, hasPosition);
            Written(waiting, nextOwner, quiet);
        }
    }

    private static bool Openable(ObjectiveDefinition def, PlayerKey owner)
    {
        if (def.After < 0) return true;
        if (def.After >= _defs.Length) return false;
        var first = Find(_defs[def.After], owner, false, out _);
        return first is { State: ObjectiveState.Done };
    }

    private static bool InPhase(ObjectiveDefinition def, PlayerKey owner, Progress progress, int phase)
        => phase < 0 ? progress.State == ObjectiveState.Hidden && Openable(def, owner)
            : progress.State == ObjectiveState.Open && progress.Step == phase;

    private static int[] Counts(ObjectiveDefinition def, Progress progress)
    {
        var size = progress.State == ObjectiveState.Hidden ? def.OpensSlots : def.Steps[Math.Min(progress.Step, def.Steps.Count - 1)].Slots;
        if (progress.Counts == null || progress.Counts.Length != size) progress.Counts = new int[size];
        return progress.Counts;
    }

    // An objective's progress for a player: the world's one for a shared thread. A player record is started only for
    // this machine's player or a joined player whose Journal said hello, so vanilla visitors take no room in the save.
    private static Progress Find(ObjectiveDefinition def, PlayerKey player, bool create, out PlayerKey owner)
    {
        owner = def.Scope == ObjectiveScope.World ? PlayerKey.None : player;
        Dictionary<string, Progress> table;
        if (def.Scope == ObjectiveScope.World)
        {
            if (_world == null || !_world.TryRead(out var world)) return null;
            table = world.Objectives;
        }
        else
        {
            if (!player.IsValid || _players == null) return null;
            if (!_players.TryRead(player, out var record))
            {
                if (!create || !Reads(player)) return null;
                record = _players.GetOrCreate(player);
                _players.Write(player, record);
            }
            table = record.Objectives;
        }
        if (table.TryGetValue(def.Key, out var progress))
        {
            // A save from before a thread lost steps resumes on its last step, counting afresh.
            if (progress.State == ObjectiveState.Open && progress.Step >= def.Steps.Count)
            {
                progress.Step = (byte)(def.Steps.Count - 1);
                progress.Counts = null;
            }
            return progress;
        }
        if (!create) return null;
        return table[def.Key] = new Progress();
    }

    private static bool Reads(PlayerKey player) => Readers.Contains(player) || GameplayAuthority.TryGetLocalKey(out var local) && local == player;

    // A record changed: saved at the next game save, sent on, and shown here when it is this machine's player's.
    private static void Written(ObjectiveDefinition def, PlayerKey owner, bool quiet)
    {
        if (def.Scope == ObjectiveScope.World)
        {
            if (_world.TryRead(out var world)) _world.Write(world);
            _worldDirty = true;
            if (_deferSync && !quiet)
            {
                if (!Untold.Contains(def.Index)) Untold.Add(def.Index);
            }
            else SyncLocal(def.Index, quiet);
        }
        else
        {
            if (_players.TryRead(owner, out var record)) _players.Write(owner, record);
            MarkPlayer(owner, quiet);
        }
    }

    private static void MarkPlayer(PlayerKey player, bool quiet)
    {
        Dirty.Add(player);
        if (!GameplayAuthority.IsAuthority || !GameplayAuthority.TryGetLocalKey(out var local) || local != player) return;
        if (_deferSync && quiet) _syncDeferred = true;
        else SyncAllLocal(quiet);
    }

    private static void Log(ObjectiveDefinition def, PlayerKey owner, string what, bool quiet)
    {
        _advanced++;
        if (!quiet)
            RuntimeEntryPoint.LogSource?.LogInfo("Objectives: " + def.Id + " " + what + (owner.IsValid ? " for " + owner : " for the world")
                + " at game hour " + Hours(GameClock.GameHours) + ".");
    }

    // On an authority, this machine's player's view comes straight from the records.
    private static void SyncAllLocal(bool quiet)
    {
        for (var i = 0; i < _defs.Length; i++)
            if (!Untold.Contains(i)) SyncLocal(i, quiet);
        if (GameplayAuthority.IsAuthority && _players is { IsReady: true } && GameplayAuthority.TryGetLocalKey(out var local))
            SetTracked(_players.TryRead(local, out var record) && DefId.TryParse(record.Tracked, out var tracked) ? tracked : default, quiet);
    }

    private static void SyncLocal(int index, bool quiet)
    {
        if (!GameplayAuthority.IsAuthority || index >= _defs.Length || !GameplayAuthority.TryGetLocalKey(out var local)) return;
        var def = _defs[index];
        var progress = Find(def, local, false, out _);
        SetLocal(index, progress == null ? default : Entry(def, progress), quiet);
    }

    // The count a view shows is the counted leaf's, for a step that counts.
    private static LocalEntry Entry(ObjectiveDefinition def, Progress progress)
    {
        var step = def.Steps[Math.Min(progress.Step, def.Steps.Count - 1)];
        return new LocalEntry
        {
            State = progress.State,
            Step = progress.Step,
            Count = progress.State == ObjectiveState.Open && step.CountSlot >= 0 && progress.Counts is { } counts && step.CountSlot < counts.Length
                ? counts[step.CountSlot] : 0,
            DoneHours = progress.Hours,
            Mark = progress.Mark is { Length: 2 } mark ? new Vector2(mark[0], mark[1]) : null,
            Variant = progress.Variant
        };
    }

    // ---- backfill ----

    // A world read for the first time is placed: a first-day world with no GPS place found yet is a new game, anything
    // else was played before. Then the opening objectives open, the save's GPS places count toward the place steps,
    // and the story values and codex marks are read, all quietly.
    private static void Backfill()
    {
        // A new game's crash plays first: its opening toast waits for the player to wake on the beach.
        if ((GameplayGate.Local & (GateReason.Loading | GateReason.Cutscene)) != 0 || (GameplayGate.World & GateReason.Loading) != 0
            || !GameClock.IsRunning) return;
        var hasLocal = GameplayAuthority.TryGetLocalKey(out var local);
        if (hasLocal && !CountPlaces()) return;
        if (!_world.TryRead(out var world)) return;
        var fresh = world.Start == 0;
        if (fresh)
        {
            world.Start = GameClock.Day == 0 && _poiFound == 0 ? WorldRecord.New : WorldRecord.Old;
            _world.Write(world);
            RuntimeEntryPoint.LogSource?.LogInfo("Objectives: this world starts its story " + (world.Start == WorldRecord.New
                ? "as a new game." : "part way through, from what the save shows."));
        }
        _backfilled = true;
        var start = new GameplayEvent
        {
            Kind = GameplayEventKind.Custom, Key = world.Start == WorldRecord.New ? "world.new" : "world.old",
            Trust = Trust.ServerAuthored, Actor = hasLocal ? local : PlayerKey.None
        };
        // Only a new game's story opens aloud; the tasks, and anything a save already had, open quietly.
        var aloud = fresh && world.Start == WorldRecord.New;
        _deferSync = true;
        try
        {
            foreach (var def in _defs)
            {
                if (def.Scope == ObjectiveScope.World) Open(def, PlayerKey.None, start, !aloud);
                else if (hasLocal) Open(def, local, start, true);
            }
            if (hasLocal && _poiFound > 0) Floor(GameplayEventKind.PointOfInterestDiscovered, _poiFound, local);
            if (hasLocal) StatePass(_placePhases, local, quiet: true);
        }
        finally
        {
            _deferSync = false;
            if (_syncDeferred)
            {
                _syncDeferred = false;
                SyncAllLocal(true);
            }
        }
        _quietPass = true;
        _stateSoon = true;
        RuntimeEntryPoint.LogSource?.LogInfo("Objectives: read the save" + (hasLocal ? " for " + local + " (" + _poiFound + " GPS places)" : "")
            + ", " + _defs.Count(d => Find(d, local, false, out _) is { State: ObjectiveState.Done }) + " done.");
    }

    // Opens what has no opening of its own, and counts the world's start for what opens or finishes on it.
    private static void Open(ObjectiveDefinition def, PlayerKey player, in GameplayEvent start, bool quiet)
    {
        var progress = Find(def, player, true, out var owner);
        if (progress == null) return;
        for (var phase = progress.State == ObjectiveState.Hidden ? -1 : progress.Step; progress.State != ObjectiveState.Done; )
        {
            var condition = phase < 0 ? def.Opens : def.Steps[phase].Done;
            if (condition != null)
            {
                var counts = Counts(def, progress);
                foreach (var leaf in Condition.Leaves(condition))
                    if (leaf is Condition.EventLeaf e && e.Kind == start.Kind && e.Matches(start)) counts[e.Slot] = Math.Max(counts[e.Slot], 1);
            }
            var before = (progress.State, progress.Step);
            Settle(def, owner, progress, quiet, default, false);
            if ((progress.State, progress.Step) == before) break;
            phase = progress.State == ObjectiveState.Open ? progress.Step : -2;
        }
        Written(def, owner, quiet);
    }

    // A count the save already holds, as GPS places found, raised into the steps that count that kind.
    private static void Floor(GameplayEventKind kind, int count, PlayerKey local)
    {
        if (!ByKind.TryGetValue(kind, out var index)) return;
        for (var round = 0; round < 4; round++)
        {
            var moved = false;
            foreach (var sub in index.Any)
            {
                var def = _defs[sub.Def];
                var progress = Find(def, local, true, out var owner);
                if (progress == null || !InPhase(def, owner, progress, sub.Phase)) continue;
                var counts = Counts(def, progress);
                if (counts[sub.Leaf.Slot] >= Math.Min(count, sub.Leaf.Count)) continue;
                counts[sub.Leaf.Slot] = Math.Min(count, sub.Leaf.Count);
                Settle(def, owner, progress, true, default, false);
                Written(def, owner, true);
                moved = true;
            }
            if (!moved) break;
        }
    }

    // GPS places this machine's player found, counted from the player's save a few hundred entries a tick, as the game
    // names them "PointOfInterestFound_" and the place's link name; each is confirmed with the game's own read.
    private static bool CountPlaces()
    {
        try
        {
            var state = NativePlayerState._instance;
            var entries = state is not null && !state.WasCollected && state ? state._data?._entries : null;
            if (entries == null) return false;
            _poiPrefix ??= PlayerPointsOfInterest.PointOfInterestFound ?? "PointOfInterestFound_";
            if (_poiCursor < 0)
            {
                _poiCursor = 0;
                _poiFound = 0;
            }
            // Done at the tick after the last read, so the opening that follows has a tick of its own.
            var count = entries.Count;
            if (_poiCursor >= count) return true;
            var end = Math.Min(count, _poiCursor + PoiReadsPerTick);
            for (; _poiCursor < end; _poiCursor++)
            {
                var name = entries[_poiCursor]?.Name;
                if (name != null && name.StartsWith(_poiPrefix, StringComparison.Ordinal)
                    && PlayerPointsOfInterest.GetPointOfInterestState(name[_poiPrefix.Length..])) _poiFound++;
            }
            return false;
        }
        catch (Exception error)
        {
            // The story goes on from events alone.
            RuntimeEntryPoint.LogSource?.LogWarning("Objectives: the save's GPS places could not be read: " + error.Message);
            _poiCursor = int.MaxValue;
            return true;
        }
    }

    // ---- the authority's own requests ----

    /// <summary>Finishes a step of an objective for a player (the world, for a shared thread), and every step before it. Logged.</summary>
    /// <returns>False off the authority, for an unknown objective or step, or when that step is already behind it.</returns>
    public static bool TryAdvance(PlayerKey player, DefId id, string stepId, Trust trust)
    {
        if (!Ready || !ById.TryGetValue(id, out var def)) return false;
        var target = -1;
        for (var i = 0; i < def.Steps.Count; i++)
            if (def.Steps[i].Id == stepId) target = i;
        if (target < 0) return false;
        if (!player.IsValid && def.Scope == ObjectiveScope.Player && !GameplayAuthority.TryGetLocalKey(out player)) return false;
        if (def.Scope == ObjectiveScope.Player && !Reads(player)) Readers.Add(player);
        var progress = Find(def, player, true, out var owner);
        if (progress == null || progress.State == ObjectiveState.Done || progress.State == ObjectiveState.Open && progress.Step > target)
            return false;
        if (progress.State == ObjectiveState.Hidden)
        {
            progress.State = ObjectiveState.Open;
            progress.Step = 0;
        }
        progress.Step = (byte)target;
        var step = def.Steps[target];
        progress.Counts = new int[step.Slots];
        foreach (var leaf in Condition.Leaves(step.Done)) progress.Counts[leaf.Slot] = leaf.Need;
        // A step whose test has a "not" in it is finished by the advance whatever the test says.
        if (!step.Done.Met(progress.Counts)) progress.Step = (byte)Math.Min(target + 1, def.Steps.Count);
        if (progress.Step >= def.Steps.Count)
        {
            progress.State = ObjectiveState.Done;
            progress.Counts = null;
            progress.Hours = Math.Round(GameClock.GameHours, 2);
        }
        else Settle(def, owner, progress, false, default, false);
        Written(def, owner, false);
        RuntimeEntryPoint.LogSource?.LogInfo("Objectives: " + id + " advanced past " + stepId + (owner.IsValid ? " for " + owner : " for the world")
            + " (" + trust + ").");
        return true;
    }

    /// <summary>
    /// <c>gameplay.objectives [steamId]</c>, <c>track &lt;mod:id|none&gt;</c>, <c>advance &lt;mod:id&gt; &lt;step&gt; [steamId]</c>
    /// and, on a joined client, <c>forge</c>.
    /// </summary>
    private static ServerHostReply Command(ServerHostRequest request, string[] args)
    {
        var player = PlayerKey.None;
        if (args.Length > 0 && args[0] == "track")
        {
            if (args.Length != 2) return ServerHostReply.Fail("invalid-arguments", "gameplay.objectives track <mod:id|none>");
            var id = args[1] == "none" ? default : DefId.TryParse(args[1], out var parsed) ? parsed : new DefId("", "");
            if (args[1] != "none" && id.Mod == "") return ServerHostReply.Fail("invalid-arguments", "Name the objective as mod:id.");
            return TryTrack(id) ? ServerHostReply.Ok(null, args[1] == "none" ? "Tracking nothing." : "Tracking " + id + ".")
                : ServerHostReply.Fail("refused", "That objective isn't visible to this player.");
        }
        if (args.Length > 0 && args[0] == "advance")
        {
            if (args.Length is < 3 or > 4 || !DefId.TryParse(args[1], out var id) || args.Length == 4 && !PlayerKey.TryParse(args[3], out player))
                return ServerHostReply.Fail("invalid-arguments", "gameplay.objectives advance <mod:id> <step> [steamId]");
            if (!GameplayAuthority.IsAuthority) return ServerHostReply.Fail("refused", "Only single player or the server advances objectives.");
            if (!Ready) return ServerHostReply.Fail("not-ready", "The world's objective records aren't loaded yet.");
            return TryAdvance(player, id, args[2], Trust.ServerAuthored) ? ServerHostReply.Ok(null, id + " advanced past " + args[2] + ".")
                : ServerHostReply.Fail("refused", "No such objective or step, or that step is already behind it.");
        }
        if (args.Length > 0 && args[0] == "forge")
        {
            if (request.Origin is not ("pipe" or "game"))
                return ServerHostReply.Fail("unavailable", "Forged requests are sent from a joined client's desktop or in-game console.");
            return SendForged() ? ServerHostReply.Ok(null, "Sent a track request for an objective that doesn't exist and one for an objective "
                + "this player can't see; the server should refuse both and log it once.")
                : ServerHostReply.Fail("unavailable", "Not joined to a Modstoke server with objectives.");
        }
        if (args.Length > 1 || args.Length == 1 && !PlayerKey.TryParse(args[0], out player))
            return ServerHostReply.Fail("invalid-arguments", "gameplay.objectives [steamId] | track <mod:id|none> | advance <mod:id> <step> [steamId] | forge");
        return ServerHostReply.Ok(null, string.Join("\n", Lines(player)));
    }

    private static IEnumerable<string> Lines(PlayerKey player)
    {
        var remote = player.IsValid && (!GameplayAuthority.TryGetLocalKey(out var local) || local != player);
        yield return _defs.Length + " objectives, guidance " + _guidance + ", route " + GameplayStore.Route
            + (GameplayAuthority.IsAuthority ? (_backfilled ? ", backfilled" : ", not read yet") + ", " + Readers.Count + " joined reader(s), "
                + _advanced + " change(s), " + _refused + " refusal(s)" : NetState.IsConnected ? ", " + (Synced ? "synced" : "waiting for the server") : "")
            + ", tracked " + (_tracked == default ? "none" : _tracked.ToString());
        if (_personal.Length > 0) yield return "  " + PersonalId + " [personal] " + _personalTitle;
        foreach (var def in _defs)
        {
            ObjectiveState state;
            int step, count;
            double hours;
            if (remote)
            {
                if (!GameplayAuthority.IsAuthority)
                {
                    yield return "  (only this machine's player's objectives are known here)";
                    yield break;
                }
                var progress = Find(def, player, false, out _);
                (state, step, count, hours) = progress == null ? (ObjectiveState.Hidden, 0, 0, 0d)
                    : (progress.State, (int)progress.Step, progress.Counts?.Sum() ?? 0, progress.Hours);
            }
            else (state, step, count, hours) = (_local[def.Index].State, _local[def.Index].Step, _local[def.Index].Count, _local[def.Index].DoneHours);
            yield return "  " + def.Id + " [" + def.Kind.ToString().ToLowerInvariant() + ", " + def.Scope.ToString().ToLowerInvariant() + "] " + state
                + (state == ObjectiveState.Open ? " step " + def.Steps[Math.Min(step, def.Steps.Count - 1)].Id + " (" + (step + 1) + "/" + def.Steps.Count + ")"
                    + (count > 0 ? " count " + count : "") : state == ObjectiveState.Done ? " at game hour " + Hours(hours) : "");
        }
    }

    // Version 1 is the first; there is nothing older to read.
    private static bool MigrateWorld(int fromVersion, JsonElement stored, out WorldRecord value)
    {
        value = null;
        return false;
    }

    private static bool MigratePlayer(int fromVersion, JsonElement stored, out PlayerRecord value)
    {
        value = null;
        return false;
    }

    /// <summary>One objective's progress: its state, step, the counts toward that step, when it finished, and its mark.</summary>
    internal sealed class Progress
    {
        [JsonPropertyName("s"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public ObjectiveState State;
        [JsonPropertyName("i"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public byte Step;
        [JsonPropertyName("c"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int[] Counts;
        [JsonPropertyName("h"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public double Hours;
        [JsonPropertyName("m"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float[] Mark;
        [JsonPropertyName("v"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public byte Variant;
    }

    /// <summary>The world's story threads, in the world save: at most a few KiB.</summary>
    internal sealed class WorldRecord
    {
        internal const int Version = 1;
        internal const byte New = 1, Old = 2;

        [JsonPropertyName("o")] public Dictionary<string, Progress> Objectives = new(StringComparer.Ordinal);
        /// <summary>How this world's story began: unknown until read, then a new game or one already under way.</summary>
        [JsonPropertyName("n")] public byte Start;
    }

    /// <summary>A player's orientation tasks and tracked objective: a few hundred bytes.</summary>
    internal sealed class PlayerRecord
    {
        internal const int Version = 1;

        [JsonPropertyName("o")] public Dictionary<string, Progress> Objectives = new(StringComparer.Ordinal);
        [JsonPropertyName("t"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string Tracked;
    }
}
