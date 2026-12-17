// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using global::Sons.Gameplay;
using global::Sons.Player.Stats;
using global::Sons.Settings;
using Modstoke.Loader;
using TheForest.Utils;
using UnityEngine;
using UnityEngine.InputSystem.LowLevel;

namespace Modstoke.Sons.Gameplay;

// A joined player's side of the server's clock. The model goes on stepping the lungs each frame, and each clock the server
// sends sets them where they differ: air, the start and end of the struggle, the tank. The struggle's own end waits for the
// server's verdict, which the game's drowning death then carries out. Receipts go back once a second while under water or
// short of breath. The rescue keybind is the game's Interact (E, or South on a pad): near a struggling player it sends
// the server a rescue. Under the diver's levels the clock carries the diver's body, which the player's game takes in, and
// an equalize goes to the server as a request.
public static partial class Breathing
{
    private const string RescueKeybind = "modstoke.water.rescue";
    // Air the model may differ from the clock by before the clock's is put in (game units).
    private const float FollowSlack = 1.5f;
    private const float ReceiptSeconds = 1f, VerdictWaitSeconds = 5f, PromptSeconds = 3f;
    private static Struggler[] _strugglers = Array.Empty<Struggler>();
    private static ClockView _view;
    private static uint _applied;
    private static float _nextReceipt, _endedAt = float.NaN;
    private static bool _following, _viewed, _verdict, _receiptDue, _keybind, _keybindTried, _spared;
    private static ulong _prompted;
    private static int _equalizes;

    // A Modstoke server's clock offered itself in this world, and the rule has the struggle.
    private static bool Following => _following && _struggles && !GameplayAuthority.IsAuthority;

    internal static bool FollowsClock => Following;

    internal static void SendEqualize() => NetIntents.TrySend(GameplayNet.LoaderModule, EqualizeIntent, ++_equalizes, out _);

    private static void Received(ClockView view)
    {
        if (GameplayAuthority.IsAuthority) return;
        _view = view;
        _viewed = _following = _receiptDue = true;
    }

    // Before the model steps: the newest clock, once. A clock while the head is out and the clock's isn't, or the other way
    // round, only says the server hasn't seen the surfacing or the dive yet, so it moves the air only when it corrects.
    private static void Follow(BreathingData breathing, float capacity, bool under)
    {
        if (!_viewed || _view.Revision == _applied) return;
        var v = _view;
        _applied = v.Revision;
        _receiptDue = true;
        if ((v.Flags & ClockFlags.Drowned) != 0)
        {
            _verdict = true;
            return;
        }
        var air = v.Capacity > 0f ? Math.Clamp(v.Air * capacity / v.Capacity, 0f, capacity) : capacity;
        var corrected = (v.Flags & ClockFlags.Corrected) != 0;
        if ((v.Flags & ClockFlags.Diver) != 0 && Diving.On)
            Diving.Adopt(v.Diver, capacity > 0f ? air / capacity : 1f, corrected || under == (v.Phase != BreathPhase.Breathing),
                (v.Flags & ClockFlags.Blackout) != 0);
        if (v.Phase == BreathPhase.Struggling && _phase != BreathPhase.Struggling && under)
        {
            breathing.CurrentLungAir = _air = 0f;
            _struggleLeft = v.StruggleLeft;
            SetPhase(BreathPhase.Struggling);
        }
        // A clock a moment behind still has the last of the breath the game has used up; the struggle ends when the server's
        // clock has air to give: the head out, a rescue, or more than the slack.
        else if (v.Phase != BreathPhase.Struggling && _phase == BreathPhase.Struggling
                 && (v.Phase == BreathPhase.Breathing || (v.Flags & ClockFlags.Rescued) != 0 || air > FollowSlack))
        {
            breathing.CurrentLungAir = _air = air;
            _endedAt = float.NaN;
            SetPhase(under ? BreathPhase.Holding : BreathPhase.Breathing);
            if ((v.Flags & ClockFlags.Rescued) != 0) RuntimeEntryPoint.LogSource?.LogInfo("Breathing: pulled up for a breath.");
        }
        else if (corrected || under == (v.Phase != BreathPhase.Breathing) && Math.Abs(breathing.CurrentLungAir - air) > FollowSlack)
            breathing.CurrentLungAir = _air = air;
        if ((v.Flags & ClockFlags.Tank) != 0) ProjectTank(breathing, v.Tank, corrected);
    }

    // The server's tank into the worn rebreather: its item's air and the breathing data the game reads it through.
    private static void ProjectTank(BreathingData breathing, float tank, bool corrected)
    {
        var volume = Live(_tank) ? _tank._airCapacity : null;
        if (volume == null || volume.WasCollected) return;
        tank = Math.Clamp(tank, 0f, volume._MaxVolume_k__BackingField);
        if (!corrected && Math.Abs(volume._CurrentVolume_k__BackingField - tank) <= 1f) return;
        volume._CurrentVolume_k__BackingField = tank;
        breathing.CurrentRebreatherAir = tank;
    }

    // The struggle ran out here: on a server's clock it waits for the verdict, a few seconds at most; on the authority the
    // drowning rules judge it.
    private static bool StruggleOver(PlayerStats stats, Vitals vitals)
    {
        if (Following)
        {
            var now = Time.unscaledTime;
            if (float.IsNaN(_endedAt)) _endedAt = now;
            if (now - _endedAt < VerdictWaitSeconds) return false;
            RuntimeEntryPoint.LogSource?.LogWarning("Breathing: the server's drowning verdict didn't come; drowning here.");
        }
        else if (GameplayAuthority.TryGetLocalKey(out var local) && PlayerWater.TryReadLocal(out var water)
                 && Spared(new DrowningCase(local, false, water)))
        {
            TryRescue("a drowning rule");
            return false;
        }
        Drown(stats, vitals);
        return true;
    }

    // The verdict, applied once the model runs (the strict combat barrier, when it owns the lungs, keeps it out).
    private static bool ApplyVerdict(PlayerStats stats, Vitals vitals)
    {
        if (!_verdict) return false;
        _verdict = false;
        _receiptDue = true;
        if (vitals._hasDied) return true;
        RuntimeEntryPoint.LogSource?.LogInfo("Breathing: drowned on the server's clock.");
        _spared = Cheats.NoSurvivalEnabled;
        Drown(stats, vitals);
        return true;
    }

    private static void FollowTick(float now)
    {
        if (!Following || now < _nextReceipt) return;
        if (!_receiptDue && _phase == BreathPhase.Breathing && _air >= _capacity) return;
        var stats = LocalPlayer._Stats_k__BackingField;
        var vitals = Live(stats) ? stats._vitals : null;
        if (!Live(vitals)) return;
        var volume = Live(_tank) ? _tank._airCapacity : null;
        var tank = volume is { WasCollected: false } ? volume._CurrentVolume_k__BackingField : float.NaN;
        _nextReceipt = now + ReceiptSeconds;
        _receiptDue = false;
        var life = vitals._hasDied ? ReceiptLife.Dead : _spared ? ReceiptLife.NoSurvival : ReceiptLife.Alive;
        _spared = false;
        NetIntents.TrySend(GameplayNet.LoaderModule, ReceiptIntent, new Receipt(_applied, _phase, _air, tank, life), out _);
    }

    private static void ResetFollow()
    {
        _following = _viewed = _verdict = _receiptDue = _spared = false;
        _applied = 0;
        _nextReceipt = 0f;
        _endedAt = float.NaN;
        _strugglers = Array.Empty<Struggler>();
        _prompted = 0;
    }

    // The game's Interact pulls a struggling player in reach up: the prompt names him once as he comes in reach.
    private static void RescueTick()
    {
        if (!_struggles || _strugglers.Length == 0 || _phase == BreathPhase.Struggling || !GameplayAuthority.TryGetLocalKey(out var local)
            || !TryReadLocalPosition(out var at))
        {
            _prompted = 0;
            return;
        }
        RegisterRescue();
        if (!_keybind) return;
        Struggler near = default;
        var best = RescueReach;
        foreach (var s in _strugglers)
        {
            if (s.SteamId == local.SteamId) continue;
            var distance = System.Numerics.Vector3.Distance(at, new System.Numerics.Vector3(s.X, s.Y, s.Z));
            if (distance > best) continue;
            best = distance;
            near = s;
        }
        if (near.SteamId == 0)
        {
            _prompted = 0;
            return;
        }
        if (_prompted != near.SteamId)
        {
            _prompted = near.SteamId;
            var name = string.IsNullOrEmpty(near.Name) ? LocalizationStartup.Text["water.rescue.someone"] : near.Name;
            Hud.Toast(new ToastSpec(LocalizationStartup.Text.Get("water.rescue.prompt", ("name", name)), PromptSeconds, "water.rescue")
                { Keybind = RescueKeybind });
        }
        if (InputBindings.IsPressed(RescueKeybind)) NetIntents.TrySend(GameplayNet.LoaderModule, RescueIntent, near.SteamId, out _);
    }

    // Registered the first time someone struggles in reach, on a machine with a player.
    private static void RegisterRescue()
    {
        if (_keybindTried) return;
        _keybindTried = true;
        if (GameRuntime.Environment.IsDedicatedServer) return;
        _keybind = InputBindings.TryRegisterKeybind(RescueKeybind, "Pull a drowning player up", "Modstoke water", KeyCode.E,
                new PadBinding(GamepadButton.South), InputContexts.GameControlsOn, false,
                "Pulls a player struggling for air in reach up for a breath. Defaults to the game's own Interact buttons.")
            || InputBindings.TryGetKeybind(RescueKeybind, out _);
        // Near a drowning player it is the game's Interact, so sharing those buttons is no clash.
        if (_keybind) InputBindings.ShareGameActions(RescueKeybind, "Take", "Interact", "Use");
    }
}
