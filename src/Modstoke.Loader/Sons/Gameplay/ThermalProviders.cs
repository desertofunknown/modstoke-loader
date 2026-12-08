// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using Modstoke.Loader;
using Sons.StatSystem;
using TheForest.Utils;
using UnityEngine;

namespace Modstoke.Sons.Gameplay;

/// <summary>Where the local player is, as a mod knows better than the game: a sealed cabin, a heated room of its own.</summary>
public readonly record struct ThermalClimate
{
    /// <summary>A warm room as the game's rooms are: its shelter, rest and indoor temperature rules apply.</summary>
    public bool Interior { get; init; }

    /// <summary>The air around the player in °C, fully in place of the game's heat sources; null keeps the game's.</summary>
    public float? AirTemperature { get; init; }

    /// <summary>How open the player is to the wind, from 0 (sealed) to 1 (outside). Body models scale wind chill by it.</summary>
    public float WindExposure { get; init; }

    /// <summary>The provider owns the climate outright: body models leave the game's own temperature path to it.</summary>
    public bool Sealed { get; init; }
}

/// <summary>Answers for the local player this frame; false when the provider has nothing to say.</summary>
public delegate bool ThermalProvider(out ThermalClimate climate);

/// <summary>A body model's word on the local player's body: the game's body temperature (°C, its own scale) and wetness (0..1).</summary>
public readonly record struct ThermalBody(float Temperature, float Wetness);

public delegate bool ThermalBodySource(out ThermalBody body);

/// <summary>The thermal inputs to the game's PlayerStats.Update and Vitals.Update, owned in one place.</summary>
/// <remarks>
/// Game thread only, local player only. Providers are asked once a frame, highest priority first, and the first that
/// answers sets the climate for that frame's updates; what they change is put back after each update, so the game's
/// own rooms and heat volumes keep their state. One body model at a time may hold the body temperature and wetness the
/// game's update starts from (Survival does); a sealed climate takes precedence over it. The hooks go in the first time
/// anything needs them, and do nothing while nothing is registered.
/// </remarks>
public static class ThermalProviders
{
    private const int MaxDepth = 4;
    private static readonly List<Provider> Providers = new();
    private static readonly Scope[] Scopes = new Scope[MaxDepth];
    private static Action<string> _warning;
    private static bool _allowed, _initialized, _installed, _failed;
    private static int _depth, _frame = -1;
    private static float _appliedAt = float.NegativeInfinity;
    private static Provider _climateFrom;
    private static ThermalClimate _climate;
    private static Body _body;

    private sealed class Provider(string id, int priority, ThermalProvider ask) : IDisposable
    {
        internal readonly string Id = id;
        internal readonly int Priority = priority;
        internal readonly ThermalProvider Ask = ask;

        public void Dispose()
        {
            if (Providers.Remove(this) && ReferenceEquals(_climateFrom, this)) _frame = -1;
        }
    }

    private sealed class Body(string id, ThermalBodySource source) : IDisposable
    {
        internal readonly string Id = id;
        internal readonly ThermalBodySource Source = source;

        public void Dispose()
        {
            if (ReferenceEquals(_body, this)) _body = null;
        }
    }

    /// <summary>Adds a climate provider until the handle is disposed. A provider that throws is logged and removed.</summary>
    /// <param name="id">Unique; start it with the mod's id.</param>
    public static IDisposable Register(string id, int priority, ThermalProvider provider)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("A provider needs an id.", nameof(id));
        ArgumentNullException.ThrowIfNull(provider);
        if (Providers.Exists(other => other.Id == id)) throw new ArgumentException(id + " is already registered.", nameof(id));
        var registered = new Provider(id, priority, provider);
        var index = Providers.FindIndex(other => other.Priority < priority);
        Providers.Insert(index < 0 ? Providers.Count : index, registered);
        _frame = -1;
        EnsureHooks();
        return registered;
    }

    /// <summary>Holds the local player's body temperature and wetness until the handle is disposed; false while another model holds it.</summary>
    /// <remarks>The game then carries on from the last values written, so letting go never jumps.</remarks>
    public static bool TryOwnBody(string id, ThermalBodySource source, out IDisposable handle)
    {
        handle = null;
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("A body model needs an id.", nameof(id));
        ArgumentNullException.ThrowIfNull(source);
        if (_body != null) return false;
        handle = _body = new Body(id, source);
        EnsureHooks();
        return true;
    }

    /// <summary>The climate a provider set for the local player within the last second.</summary>
    public static bool TryGetActive(out string providerId, out ThermalClimate climate)
    {
        providerId = null;
        climate = default;
        if (_climateFrom == null || Time.unscaledTime - _appliedAt > 1f) return false;
        providerId = _climateFrom.Id;
        climate = _climate;
        return true;
    }

    /// <summary>The body model holding the local player's body now, or null.</summary>
    public static string BodyOwner => _body?.Id;

    /// <summary>Whether climates and body models take effect now: the game's update is hooked, or this is a dedicated
    /// server, which has no local player to hook for.</summary>
    public static bool HooksReady => GameBuild.IsDedicatedServer || _installed && !_failed;

    /// <summary>The hooks can't go in this run: Harmony isn't safe in this game build, or installing them failed.</summary>
    public static bool HooksUnavailable => !GameBuild.IsDedicatedServer && (_failed || _initialized && !_allowed);

    internal static void Initialize(bool harmonyAllowed, Action<string> warning)
    {
        _allowed = harmonyAllowed;
        _initialized = true;
        _warning = warning;
        if (Providers.Count > 0 || _body != null || PlayerModifiers.Active) EnsureHooks();
    }

    internal static void EnsureHooks()
    {
        if (_installed || _failed || !_allowed || GameBuild.IsDedicatedServer) return;
        _installed = true;
        var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-thermal");
        try
        {
            harmony.Patch(UpdateMethod(typeof(PlayerStats)), prefix: Hook(nameof(BeforeStats)), finalizer: Hook(nameof(AfterUpdate)));
            harmony.Patch(UpdateMethod(typeof(Vitals)), prefix: Hook(nameof(BeforeVitals)), finalizer: Hook(nameof(AfterUpdate)));
        }
        catch (Exception error)
        {
            _failed = true;
            // Half an install would apply climates in one update and never put them back in the other.
            try { harmony.UnpatchSelf(); }
            catch (Exception cleanup) { RuntimeEntryPoint.LogSource?.LogWarning("Thermal providers: the partial hooks stayed: " + cleanup.Message); }
            _warning?.Invoke("Thermal providers and player modifiers were not installed: " + error.Message);
            RuntimeEntryPoint.LogSource?.LogWarning("Thermal providers: the update hooks failed: " + error);
        }
    }

    internal static IEnumerable<string> Lines()
    {
        yield return "hooks " + (_installed && !_failed ? "in" : _failed ? "failed" : "not needed yet") + ", body " + (BodyOwner ?? "the game's own");
        foreach (var provider in Providers)
            yield return "  provider " + provider.Id + " priority " + provider.Priority
                + (ReferenceEquals(provider, _climateFrom) && TryGetActive(out _, out var climate) ? " active: " + Describe(climate) : "");
    }

    internal static string Describe(in ThermalClimate climate) => (climate.Interior ? "interior, " : "")
        + (climate.AirTemperature is { } air ? "air " + air.ToString("0.0", CultureInfo.InvariantCulture) + " °C, " : "")
        + "wind exposure " + climate.WindExposure.ToString("0.##", CultureInfo.InvariantCulture) + (climate.Sealed ? ", sealed" : "");

    private static System.Reflection.MethodInfo UpdateMethod(Type type)
        => AccessTools.DeclaredMethod(type, "Update", Type.EmptyTypes) ?? throw new MissingMethodException(type.FullName, "Update");

    // Last, so other mods' prefixes see the game's own state and ours is what the update reads.
    private static HarmonyMethod Hook(string name) => new(typeof(ThermalProviders), name) { priority = HarmonyLib.Priority.Last };

    // The state is the scope depth on entry: the finalizer puts back everything opened since, whatever threw.
    private static void BeforeStats(PlayerStats __instance, bool __runOriginal, out int __state)
    {
        __state = -1;
        if (!__runOriginal || !IsLocal(__instance)) return;
        __state = _depth;
        using var timing = Timings.MeasureCapture("Gameplay.Thermal");
        try
        {
            if (PlayerModifiers.Active) PlayerModifiers.ApplyNative(__instance);
            var climate = Climate(out var has);
            if (has) Push(__instance, __instance._vitals?._temperature, climate, heat: true);
            if (_body != null && !(has && climate.Sealed)) ApplyBody(__instance);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("thermal update", error); }
    }

    private static void BeforeVitals(Vitals __instance, bool __runOriginal, out int __state)
    {
        __state = -1;
        if (!__runOriginal || !Live(__instance) || __instance.Pointer != LocalPlayer._Vitals_k__BackingField?.Pointer) return;
        __state = _depth;
        try
        {
            var climate = Climate(out var has);
            if (has && climate.Interior) Push(null, __instance._temperature, climate, heat: false);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("thermal update", error); }
    }

    private static Exception AfterUpdate(Exception __exception, int __state)
    {
        if (__state < 0) return __exception;
        // Innermost first; a scope left open by a nested update that never finished goes back with it.
        while (_depth > __state)
        {
            ref var scope = ref Scopes[--_depth];
            try { scope.Restore(); }
            catch (Exception error) { GameplayRuntime.ReportHandler("thermal restore", error); }
            scope = default;
        }
        return __exception;
    }

    // Asked once a frame; Vitals.Update and PlayerStats.Update share the answer.
    private static ThermalClimate Climate(out bool has)
    {
        if (_frame != Time.frameCount)
        {
            _frame = Time.frameCount;
            _climateFrom = null;
            _climate = default;
            for (var i = 0; i < Providers.Count; i++)
            {
                var provider = Providers[i];
                bool answered;
                ThermalClimate climate;
                try { answered = provider.Ask(out climate); }
                catch (Exception error)
                {
                    GameplayRuntime.ReportHandler("thermal provider " + provider.Id, error);
                    Providers.RemoveAt(i--);
                    continue;
                }
                if (!answered) continue;
                _climateFrom = provider;
                _climate = climate with { WindExposure = Math.Clamp(float.IsFinite(climate.WindExposure) ? climate.WindExposure : 1f, 0f, 1f) };
                _appliedAt = Time.unscaledTime;
                break;
            }
        }
        has = _climateFrom != null;
        return _climate;
    }

    private static void Push(PlayerStats stats, TemperatureStat temperature, in ThermalClimate climate, bool heat)
    {
        if (_depth == MaxDepth)
        {
            GameplayRuntime.ReportHandler("thermal scopes", new InvalidOperationException("Thermal updates nested deeper than " + MaxDepth + "."));
            return;
        }
        ref var scope = ref Scopes[_depth++];
        scope = new Scope(stats, temperature);
        if (climate.Interior && temperature != null && !temperature.WasCollected) scope.Interior();
        if (heat && climate.AirTemperature is { } air && float.IsFinite(air)) scope.Heat(air);
    }

    private static void ApplyBody(PlayerStats stats)
    {
        ThermalBody body;
        bool answered;
        try { answered = _body.Source(out body); }
        catch (Exception error)
        {
            GameplayRuntime.ReportHandler("thermal body " + _body.Id, error);
            _body = null;
            return;
        }
        if (!answered || !float.IsFinite(body.Temperature) || !float.IsFinite(body.Wetness)) return;
        stats._bodyTemperature = body.Temperature;
        stats._currentWetness = Math.Clamp(body.Wetness, 0f, 1f);
    }

    // What a climate changed for one update, and what was there before. Each value is put back only while it still holds
    // what was written, so a room or heat volume the game entered during the update keeps the game's own value.
    private struct Scope
    {
        private PlayerStats _stats;
        private TemperatureStat _temperature;
        private bool _warmth, _inside, _wroteInterior, _wroteHeat;
        private float _volume, _blend, _air;

        internal Scope(PlayerStats stats, TemperatureStat temperature)
        {
            this = default;
            _stats = stats;
            _temperature = temperature;
        }

        internal void Interior()
        {
            _warmth = _temperature._interiorSpaceWarmth;
            _wroteInterior = true;
            _temperature._interiorSpaceWarmth = true;
        }

        internal void Heat(float air)
        {
            _inside = _stats._insideTemperatureModifierVolume;
            _volume = _stats._temperatureModifierVolumeTemperature;
            _blend = _stats._currentModifiedTemperatureBlendDelta;
            _air = air;
            _wroteHeat = true;
            _stats._insideTemperatureModifierVolume = true;
            _stats._temperatureModifierVolumeTemperature = air;
            _stats._currentModifiedTemperatureBlendDelta = 1f;
        }

        internal void Restore()
        {
            if (_wroteInterior && _temperature is { WasCollected: false } && _temperature._interiorSpaceWarmth)
                _temperature._interiorSpaceWarmth = _warmth;
            if (!_wroteHeat || !Live(_stats)) return;
            // The inside flag follows the temperature it was written with, so it goes back first.
            if (_stats._temperatureModifierVolumeTemperature == _air)
            {
                if (_stats._insideTemperatureModifierVolume) _stats._insideTemperatureModifierVolume = _inside;
                _stats._temperatureModifierVolumeTemperature = _volume;
            }
            if (_stats._currentModifiedTemperatureBlendDelta == 1f) _stats._currentModifiedTemperatureBlendDelta = _blend;
        }
    }

    private static bool IsLocal(PlayerStats stats) => Live(stats) && stats.Pointer == LocalPlayer._Stats_k__BackingField?.Pointer;

    private static bool Live(UnityEngine.Object value) => value is not null && !value.WasCollected && value;
}
