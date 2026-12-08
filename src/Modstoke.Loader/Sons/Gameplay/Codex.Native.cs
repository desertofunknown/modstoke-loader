// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using Modstoke.Loader;
using global::Sons.PlayerActions;
using NativeGameState = global::Sons.Save.GameState;
using NativePlayerState = global::Sons.Player.PlayerState;

namespace Modstoke.Sons.Gameplay;

// What the save already knows of this machine's player: items crafted, eaten or looked over (the game's first look),
// GPS places found and story values reached. Read through once when a world is entered, quietly and a few dozen reads a
// tick, so an older save fills its codex in; then a few locked entries at a time, which is how a first look or a place
// marked on the GPS shows, since the game raises no event naming either.
public static partial class Codex
{
    private const float SweepSeconds = 0.25f;
    // A read is one of the game's per-item counters, a place or a value. The backfill shares the world's first ticks with
    // the story's opening, so it takes two dozen a sweep.
    private const int SweepPerTick = 6, BackfillReads = 24;
    private static float _nextSweep;
    private static int _cursor, _backfillAt, _filled;
    private static bool _backfilled, _placesSoon, _readFailed;

    internal static bool Backfilled => _backfilled;

    /// <summary>Runs from the gameplay runtime at 10 Hz.</summary>
    internal static void Tick(float now)
    {
        if (_entries.Length == 0) return;
        try
        {
            Publish(now);
            SendClaims(now);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("codex", error); }
        if (GameplayAuthority.Mode == GameplayMode.Offline) Dirty.Clear();
        if (now < _nextSweep || _readFailed) return;
        _nextSweep = now + SweepSeconds;
        try { Sweep(); }
        catch (Exception error)
        {
            // A save the game can't answer for: the codex goes on from events alone.
            _readFailed = true;
            RuntimeEntryPoint.LogSource?.LogWarning("Codex: reading the save failed, so entries now unlock from events only: " + error);
        }
    }

    private static void SweepPlacesSoon() => _placesSoon = true;

    private static void ResetSweep()
    {
        _backfilled = _placesSoon = _readFailed = false;
        _cursor = _backfillAt = _filled = 0;
    }

    private static void Sweep()
    {
        if (!GameplayAuthority.TryGetLocalKey(out var local) || (GameplayGate.Local & GateReason.Loading) != 0) return;
        if (GameplayAuthority.IsAuthority && _records is not { IsReady: true }) return;
        var state = NativePlayerState._instance;
        if (!Live(state)) return;
        if (!_backfilled)
        {
            for (var reads = 0; _backfillAt < _entries.Length && reads < BackfillReads; _backfillAt++)
            {
                var entry = _entries[_backfillAt];
                if (!entry.Claimable || Has(local, entry)) continue;
                reads += entry.Items.Count * 3 + entry.Places.Count + entry.Flags.Count;
                if (Seen(state, entry) && Note(local, entry, true)) _filled++;
            }
            if (_backfillAt < _entries.Length) return;
            _backfilled = true;
            RuntimeEntryPoint.LogSource?.LogInfo("Codex: " + _filled + " entries filled in from the save for " + local + ".");
            return;
        }
        if (_placesSoon)
        {
            _placesSoon = false;
            foreach (var entry in _entries)
                if (entry.Places.Count > 0 && !Has(local, entry) && Seen(state, entry)) Note(local, entry, false);
        }
        var checkedEntries = 0;
        for (var i = 0; i < _entries.Length && checkedEntries < SweepPerTick; i++)
        {
            _cursor = (_cursor + 1) % _entries.Length;
            var entry = _entries[_cursor];
            if (!entry.Claimable || Has(local, entry)) continue;
            checkedEntries++;
            if (Seen(state, entry)) Note(local, entry, false);
        }
    }

    private static bool Has(PlayerKey local, CodexEntry entry)
        => GameplayAuthority.IsAuthority ? TryGetMark(local, entry.Id, out _) : Known.ContainsKey(entry.Id);

    private static bool Note(PlayerKey local, CodexEntry entry, bool quiet)
    {
        if (GameplayAuthority.IsAuthority) return Mark(local, entry, 0, Trust.LocalAuthority, quiet) == MarkResult.Found;
        var known = Known.ContainsKey(entry.Id);
        Claim(entry, 0, quiet);
        return !known && Known.ContainsKey(entry.Id);
    }

    // The game's own reads: the per-item counters, its point of interest check, and the world's named values.
    private static bool Seen(NativePlayerState state, CodexEntry entry)
    {
        foreach (var item in entry.Items)
        {
            if (state.HasPerformedFirstLook(item) || state.HasCrafted(item) || state.HasConsumed(item)) return true;
            // The game keeps these counters under the id the player carried, which for a replaced weapon is the
            // replacement's.
            if (WeaponItems.TryGetReplacement(item, out var carried)
                && (state.HasPerformedFirstLook(carried) || state.HasCrafted(carried))) return true;
        }
        foreach (var place in entry.Places)
            if (PlayerPointsOfInterest.GetPointOfInterestState(place)) return true;
        foreach (var flag in entry.Flags)
            if (NativeGameState.TryGet(flag, out var value) && value != null && value._SaveValue_k__BackingField > 0) return true;
        return false;
    }

    private static bool Live(UnityEngine.Object value) => value is not null && !value.WasCollected && value;
}
