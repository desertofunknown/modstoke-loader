// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using global::Sons.Gameplay;
using global::Sons.Items.Core;
using global::Sons.Player.Stats;
using global::Sons.Settings;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;
using Modstoke.Loader;
using TheForest.Items.Inventory;
using TheForest.Utils;
using UnityEngine;

namespace Modstoke.Sons.Gameplay;

public static partial class Breathing
{
    // The game's low-air warning starts under a fifth of the lungs (PlayerStats.ProcessAirDrain).
    private const float LowAir = 0.2f;
    private const int RebreatherItem = 444, ChestSlot = 2;
    private static BreathPhase _phase;
    private static float _air, _capacity, _drain, _struggleLeft, _nextTankLookup;
    private static bool _stepped, _wasUnder, _hooked, _hookFailed, _tankWritten;
    private static BreathingData _breathing;
    private static RebreatherController _tank;
    private static float _tankGameUse, _tankGameRefill;

    private static string HookState => _hookFailed ? "unavailable" : _hooked ? "on PlayerStats.ProcessAirDrain" : "not needed yet";

    // Installed with the rule or the first multiplier and kept for the session: while neither holds, the prefix lets the
    // game's own code run.
    private static void EnsureHook()
    {
        if (_hooked || _hookFailed) return;
        if (WaterRuntime.Harmony == null)
        {
            _hookFailed = true;
            WaterRuntime.Warn("Breathing model not hooked: Harmony isn't available in this game build.");
            return;
        }
        try
        {
            var drain = AccessTools.Method(typeof(PlayerStats), nameof(PlayerStats.ProcessAirDrain), new[] { typeof(BreathingData) });
            if (drain == null || drain.ReturnType != typeof(bool)) throw new MissingMethodException("PlayerStats.ProcessAirDrain(BreathingData)");
            // After the strict combat barrier (Priority.First), which owns a strict server's lungs and skips the game's code.
            WaterRuntime.Harmony.Patch(drain, prefix: new HarmonyMethod(typeof(Breathing), nameof(BeforeAirDrain)) { priority = Priority.High });
            _hooked = true;
        }
        catch (Exception error)
        {
            _hookFailed = true;
            WaterRuntime.Warn("Breathing model not hooked: " + error.Message);
        }
    }

    private static bool BeforeAirDrain(PlayerStats __instance, BreathingData __0, bool __runOriginal, ref bool __result)
    {
        if (!__runOriginal || !Active && _spend <= 0f || __0 == null || __0.WasCollected) return true;
        var stats = LocalPlayer._Stats_k__BackingField;
        if (!Live(stats) || stats.Pointer != __instance.Pointer) return true;
        if (_spend > 0f)
        {
            __0.CurrentLungAir = Math.Max(0f, __0.CurrentLungAir - _spend * __0.MaxLungAirCapacityFinal);
            _spend = 0f;
        }
        if (!Active) return true;
        try
        {
            __result = Step(__instance, __0);
            return false;
        }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("breathing model", error);
            return true;
        }
    }

    // The game's ProcessAirDrain (GameAssembly 0x183117F00) with the profile's numbers: the head point's underwater state
    // decides; out of the world view the lungs refill at once, in the game's own way, or hold while the struggle rule is on;
    // a working tank keeps the lungs; at empty lungs the game kills at once (drowning, unless survival is off), or the
    // struggle starts. The result is the game's low-air warning.
    private static bool Step(PlayerStats stats, BreathingData breathing)
    {
        var animation = LocalPlayer._AnimControl_k__BackingField;
        var vitals = stats._vitals;
        if (!Live(animation) || !Live(vitals)) return false;
        _breathing = breathing;
        _stepped = true;
        var capacity = breathing.MaxLungAirCapacityFinal;
        _capacity = capacity;
        var under = animation._isUnderwater;
        var dt = Time.deltaTime;
        var profile = _profile;
        if (Following)
        {
            Follow(breathing, capacity, under);
            if (ApplyVerdict(stats, vitals)) return false;
        }
        if (Diving.On) return Dive(stats, breathing, vitals, under, capacity, dt);
        // A server's clock can't see the menus, so on one they don't stop the lungs.
        if (under && LocalPlayer.CurrentView != PlayerInventory.PlayerViews.World && !Following)
        {
            if (!_struggles) breathing.CurrentLungAir = capacity;
            _air = breathing.CurrentLungAir;
            return false;
        }
        if (!under || vitals._hasDied)
        {
            var air = breathing.CurrentLungAir;
            // The game gasps on every surfaced frame with lungs short of full, which it fills at once; with a slow refill
            // that is only the first.
            if (air < capacity && !vitals._hasDied && (_wasUnder || profile.RefillHalfLife <= 0f)) stats.PlayGaspForAir(breathing);
            _wasUnder = false;
            air = profile.RefillHalfLife <= 0f ? capacity : capacity - (capacity - air) * MathF.Pow(2f, -dt / profile.RefillHalfLife);
            if (capacity - air < 0.001f) air = capacity;
            breathing.CurrentLungAir = _air = air;
            _drain = 0f;
            SetPhase(BreathPhase.Breathing);
            return false;
        }
        _wasUnder = true;
        PlayerWater.TryReadLocal(out var water);
        var scale = Drains.Count > 0 ? DrainMultiplier(water) : 1f;
        if (breathing.RebreatherIsActive && breathing.CurrentRebreatherAir > 0f)
        {
            _air = breathing.CurrentLungAir;
            _drain = 0f;
            SetPhase(BreathPhase.Tank);
            return false;
        }
        if (_phase != BreathPhase.Struggling)
        {
            // The game drains one unit a second (Time.deltaTime), 20 s of its lungs at its default lung setting.
            _drain = (profile.LungSeconds > 0f ? capacity / profile.LungSeconds : 1f) * scale;
            var air = Math.Max(0f, breathing.CurrentLungAir - dt * _drain);
            breathing.CurrentLungAir = _air = air;
            if (air / capacity > 0f)
            {
                SetPhase(BreathPhase.Holding);
                return air / capacity < LowAir;
            }
            if (profile.StruggleSeconds <= 0f)
            {
                Drown(stats, vitals);
                return false;
            }
            StartStruggle(profile, false);
        }
        return Struggle(stats, vitals, profile, dt);
    }

    // The diver's breath: the game's air ring shows the urge to breathe, and the struggle starts from the oxygen behind it,
    // or from a blackout under Real. A server's clock may start or end the struggle first (Follow).
    private static bool Dive(PlayerStats stats, BreathingData breathing, Vitals vitals, bool under, float capacity, float dt)
    {
        var body = Diving.Local;
        var diver = Diving.Profile;
        if (vitals._hasDied) body.Revive();
        if (!under || vitals._hasDied)
        {
            if (_wasUnder && body.Urge > 0.25f && !vitals._hasDied) stats.PlayGaspForAir(breathing);
            _wasUnder = false;
            breathing.CurrentLungAir = _air = (1f - body.Urge) * capacity;
            _drain = 0f;
            body.Blackout = false;
            SetPhase(BreathPhase.Breathing);
            return false;
        }
        _wasUnder = true;
        if (_phase != BreathPhase.Struggling)
        {
            breathing.CurrentLungAir = _air = (1f - body.Urge) * capacity;
            if (breathing.RebreatherIsActive && breathing.CurrentRebreatherAir > 0f)
            {
                _drain = 0f;
                SetPhase(BreathPhase.Tank);
                return false;
            }
            _drain = body.UrgeRate(diver) * capacity;
            if (!body.OutOfOxygen(diver))
            {
                SetPhase(BreathPhase.Holding);
                return body.Urge > 1f - LowAir;
            }
            if (_profile.StruggleSeconds <= 0f)
            {
                Drown(stats, vitals);
                return false;
            }
            StartStruggle(_profile, diver.Blackout);
        }
        breathing.CurrentLungAir = _air = 0f;
        return Struggle(stats, vitals, _profile, dt);
    }

    private static void StartStruggle(BreathingProfile profile, bool blackout)
    {
        _struggleLeft = profile.StruggleSeconds;
        Diving.Local.Blackout = blackout;
        SetPhase(BreathPhase.Struggling);
        RuntimeEntryPoint.LogSource?.LogInfo("Breathing: " + (blackout ? "blacked out at " + N(Diving.Local.Depth) + " m" : "out of air")
            + ", the struggle starts (" + N(profile.StruggleSeconds) + " s).");
    }

    private static bool Struggle(PlayerStats stats, Vitals vitals, BreathingProfile profile, float dt)
    {
        _struggleLeft -= dt;
        _drain = 0f;
        var health = vitals._health is { WasCollected: false } stat ? stat._currentValue : 0f;
        var damage = profile.StruggleDamage * dt;
        if (damage >= health)
        {
            Drown(stats, vitals);
            return false;
        }
        // Waiting for a server's verdict the struggle goes on; spared, it ended with a breath.
        if (_struggleLeft <= 0f && (StruggleOver(stats, vitals) || _phase != BreathPhase.Struggling)) return false;
        if (damage > 0f) PlayerHealth.Take(damage);
        return true;
    }

    private static void Drown(PlayerStats stats, Vitals vitals)
    {
        Diving.Local.Blackout = false;
        SetPhase(BreathPhase.Breathing);
        _wasUnder = false;
        _endedAt = float.NaN;
        if (Cheats.NoSurvivalEnabled) return;
        vitals.SetHealth(0f);
        stats.CheckDeath(DeathType.Drowning);
    }

    // The rebreather's own rates are fields of its held controller: the profile's numbers (with the drain multipliers on
    // its use) are written there while the model runs, and the game's put back after.
    private static void Frame()
    {
        var now = Time.unscaledTime;
        if (now >= _nextTankLookup || !Live(_tank))
        {
            _nextTankLookup = now + 1f;
            var found = FindTank();
            if (!Same(found, _tank))
            {
                RestoreTank();
                _tank = found;
                if (Live(found))
                {
                    _tankGameUse = found._airConsumptionRate;
                    _tankGameRefill = found._airRefillRate;
                }
            }
        }
        if (!Live(_tank)) return;
        var scale = 1f;
        if (Drains.Count > 0 && PlayerWater.TryReadLocal(out var water) && water.HeadUnder) scale = DrainMultiplier(water);
        var use = _profile.TankUse * scale;
        var refill = _profile.CanisterRefill;
        if (_tank._airConsumptionRate != use) _tank._airConsumptionRate = use;
        if (_tank._airRefillRate != refill) _tank._airRefillRate = refill;
        _tankWritten = true;
    }

    private static RebreatherController FindTank()
    {
        var inventory = LocalPlayer._Inventory_k__BackingField;
        if (!Live(inventory) || !inventory.HasInSlot((EquipmentSlot)ChestSlot, RebreatherItem)) return null;
        var worn = inventory._equipmentSlots[ChestSlot];
        var item = worn?.ItemObject;
        return Live(item) ? item.GetComponentInChildren<RebreatherController>(true) : null;
    }

    private static void RestoreTank()
    {
        if (_tankWritten && Live(_tank))
        {
            _tank._airConsumptionRate = _tankGameUse;
            _tank._airRefillRate = _tankGameRefill;
        }
        _tankWritten = false;
        _tank = null;
    }

    private static string TankLine() => Live(_tank)
        ? ", tank " + N(_tank._airConsumptionRate) + "/s use, " + N(_tank._airRefillRate) + "/s refill (the game's " + N(_tankGameUse) + ", "
            + N(_tankGameRefill) + ")"
        : "";

    private static bool Same(UnityEngine.Object a, UnityEngine.Object b) => Live(a) ? Live(b) && a.Pointer == b.Pointer : !Live(b);

    private static bool Live(UnityEngine.Object value) => value is not null && !value.WasCollected && value;

    private static bool Live(Il2CppObjectBase value) => value is not null && !value.WasCollected;
}
