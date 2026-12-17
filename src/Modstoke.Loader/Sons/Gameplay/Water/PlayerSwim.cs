// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using HarmonyLib;
using Modstoke.Loader;
using TheForest.Utils;
using UnityEngine;

namespace Modstoke.Sons.Gameplay;

/// <summary>Swimming numbers for this machine's player. Speeds are in metres a second.</summary>
public sealed record SwimTuning
{
    /// <summary>Swimming speed before the game's slows (the game's 3).</summary>
    public float SwimSpeed { get; init; } = 3f;
    /// <summary>Sprinting speed off the bottom; null keeps the game's, a fifth over the swim speed.</summary>
    public float? SprintSpeed { get; init; }
    /// <summary>The fastest dive or climb (the game's 6.5).</summary>
    public float DiveSpeed { get; init; } = 6.5f;
    /// <summary>Extra upward acceleration while swimming in metres a second squared; negative sinks. The game's 0.</summary>
    public float Buoyancy { get; init; }
    /// <summary>Extra drag while swimming: the share of speed lost each second is 1 - e^-drag. The game's 0.</summary>
    public float Drag { get; init; }
    /// <summary>The deepest the head may go under the surface in metres; 0 for no limit, as the game has.</summary>
    public float DepthLimit { get; init; }

    /// <summary>The sprint speed in force: the one set, else the swim speed x 1.2 as the game has it.</summary>
    public float Sprint => SprintSpeed ?? SwimSpeed * 1.2f;

    /// <summary>The game's own numbers.</summary>
    public static SwimTuning Vanilla { get; } = new();
}

/// <summary>Swim, sprint and dive speeds, buoyancy, drag and a depth limit for this machine's player.</summary>
/// <remarks>
/// Game thread only. The game's own swimming code runs with the tuned speeds put in its controller's fields for each
/// physics step and its own values put back after, so its acceleration, sprint, dive and clamps work as they ship. Hooks
/// go in with the first override; with none, nothing of the game's is touched. The <see cref="ModChannel.SwimSpeed"/>
/// modifier still scales the velocity asked for on top. On a server the tuning in force there (its mods' and its
/// console's overrides) is the one every joined Modstoke player swims with and the one its movement checks accept
/// (<see cref="Allowed"/>); a player's own overrides change only his own swimming.
/// </remarks>
public static class PlayerSwim
{
    /// <summary>The host service movement checks ask for a joined player's swim envelope: a
    /// <c>Func&lt;ulong, Tuple&lt;float, float&gt;&gt;</c> from a Steam ID to the fastest swim across and up or down, m/s.</summary>
    public const string LimitService = "modstoke.water.swim-limit.v1";

    // HandleRunningStaminaAndSpeed: _speed = _isGrounded ? _swimSpeed : _swimSpeed * 1.2f (GameAssembly 0x1853F15E8).
    private const float GameSprint = 1.2f;
    private static readonly List<Tuned> Overrides = new();
    private static HarmonyLib.Harmony _harmony;
    private static Action<string> _warning;
    private static bool _hooked, _hookFailed, _swapped;
    private static float _gameSwim, _gameDive, _wroteSwim, _wroteDive, _drift = float.NaN;
    private static int _steps;
    private static NetStateKey<SwimTuning> _server;
    private static SwimTuning _sent;
    private static IDisposable _fromServer;

    private sealed class Tuned(string source, SwimTuning tuning) : IDisposable
    {
        internal readonly string Source = source;
        internal readonly SwimTuning Tuning = tuning;

        public void Dispose() => Overrides.Remove(this);
    }

    /// <summary>The tuning in force: the newest override's, else the game's.</summary>
    public static SwimTuning Current => Overrides.Count > 0 ? Overrides[^1].Tuning : SwimTuning.Vanilla;

    /// <summary>Swims with these numbers until the handle is disposed; the newest override wins.</summary>
    /// <param name="source">Who tunes it, as the console names it ("author.mymod:fins").</param>
    public static IDisposable Override(string source, SwimTuning tuning)
    {
        ArgumentNullException.ThrowIfNull(tuning);
        if (!Valid(tuning)) throw new ArgumentOutOfRangeException(nameof(tuning), "speeds must be over 0 and the rest finite, drag and depth limit 0 or more");
        var tuned = new Tuned(source ?? "unknown", tuning);
        Overrides.Add(tuned);
        EnsureHooks();
        return tuned;
    }

    // This machine's player only, and never sent: the vertical speed a blacked-out diver drifts at (Diving); NaN for none.
    internal static float Drift
    {
        get => _drift;
        set
        {
            _drift = value;
            if (float.IsFinite(value)) EnsureHooks();
        }
    }

    /// <summary>The swimming a server accepts from a joined player (authority): the server's own tuning, sped up by the
    /// player's SwimSpeed effects from the server and the fins he told it he wears; nothing the player's own machine set
    /// widens it.</summary>
    public static SwimTuning Allowed(PlayerKey player)
    {
        var tuning = GameplayAuthority.IsAuthority ? Current : SwimTuning.Vanilla;
        var scale = GameplayAuthority.IsAuthority && player.IsValid
            ? (float)Math.Max(1d, Effects.Evaluate(player, ModChannel.SwimSpeed, 1d)) * Diving.FinsSwim(player) : 1f;
        return scale <= 1f || !float.IsFinite(scale) ? tuning
            : tuning with { SwimSpeed = tuning.SwimSpeed * scale, SprintSpeed = tuning.Sprint * scale, DiveSpeed = tuning.DiveSpeed * scale };
    }

    internal static void Install(HarmonyLib.Harmony harmony, Action<string> warning)
    {
        _harmony = harmony;
        _warning = warning;
        _server = NetState.Register(GameplayNet.LoaderModule, "water.swim", NetScope.World, new TuningCodec());
        _server.Changed += Received;
        Func<ulong, Tuple<float, float>> limit = Limit;
        if (!Modding.TryRegisterService(LimitService, limit)) warning?.Invoke("The swim envelope service " + LimitService + " is already taken.");
    }

    // At 10 Hz: the authority sends its tuning whenever it changes.
    internal static void Tick()
    {
        if (!GameplayAuthority.IsAuthority || _server == null) return;
        var current = Current;
        if (current != _sent && _server.TrySet(current)) _sent = current;
    }

    internal static void Reset()
    {
        _fromServer?.Dispose();
        _fromServer = null;
        _sent = null;
    }

    private static Tuple<float, float> Limit(ulong steamId)
    {
        var t = Allowed(new PlayerKey(steamId));
        return Tuple.Create(Math.Max(t.SwimSpeed, t.Sprint), t.DiveSpeed);
    }

    // A joined player swims with the server's tuning, as the newest override but his own later ones.
    private static void Received(SwimTuning tuning)
    {
        if (GameplayAuthority.IsAuthority) return;
        _fromServer?.Dispose();
        _fromServer = null;
        if (tuning == null || tuning == SwimTuning.Vanilla || !Valid(tuning)) return;
        _fromServer = Override("server", tuning);
        RuntimeEntryPoint.LogSource?.LogInfo("Swimming: the server's tuning is swim " + N(tuning.SwimSpeed) + " m/s, sprint " + N(tuning.Sprint)
            + ", dive " + N(tuning.DiveSpeed) + ".");
    }

    internal static IEnumerable<string> Lines()
    {
        var t = Current;
        yield return "swim " + N(t.SwimSpeed) + " m/s, sprint " + N(t.Sprint) + ", dive " + N(t.DiveSpeed) + ", buoyancy " + N(t.Buoyancy)
            + " m/s2, drag " + N(t.Drag) + "/s, depth limit " + (t.DepthLimit > 0 ? N(t.DepthLimit) + " m" : "none")
            + (Overrides.Count > 0 ? " from " + Overrides[^1].Source : " (the game's)") + "; hooks "
            + (_hookFailed ? "unavailable" : _hooked ? "on, " + _steps + " tuned steps" : "not needed yet");
        var fpc = LocalPlayer._FpCharacter_k__BackingField;
        if (Live(fpc))
            yield return "controller: _swimSpeed " + N(fpc._swimSpeed) + ", maxDiveVelocity " + N(fpc.maxDiveVelocity) + ", _speed " + N(fpc._speed)
                + (fpc._movementSlowIsActive ? ", slowed from " + N(fpc._swimSpeedBeforeSlow) : "") + ", swimming " + fpc._isAnimControllerSwimming;
        if (GameplayAuthority.IsAuthority && BoltNetwork.isRunning && BoltNetwork.isServer)
        {
            var allowed = Allowed(default);
            yield return "joined players swim with this tuning; the movement checks are offered up to " + N(Math.Max(allowed.SwimSpeed, allowed.Sprint))
                + " m/s across and " + N(allowed.DiveSpeed) + " m/s up or down, before each player's SwimSpeed effects (" + LimitService + ")";
        }
        else if (_fromServer != null) yield return "following the server's tuning";
    }

    private static bool Valid(SwimTuning t) => t.SwimSpeed > 0 && t.Sprint > 0 && t.DiveSpeed > 0 && t.SwimSpeed < 100 && t.Sprint < 100
        && t.DiveSpeed < 100 && float.IsFinite(t.Buoyancy) && t.Drag >= 0 && t.Drag < 100 && t.DepthLimit >= 0 && float.IsFinite(t.DepthLimit);

    private static void EnsureHooks()
    {
        if (_hooked || _hookFailed) return;
        if (_harmony == null)
        {
            _hookFailed = true;
            _warning?.Invoke("Swim tuning not hooked: Harmony isn't available in this game build.");
            return;
        }
        try
        {
            var step = AccessTools.DeclaredMethod(typeof(FirstPersonCharacter), nameof(FirstPersonCharacter.FixedUpdate), Type.EmptyTypes);
            var sprint = AccessTools.DeclaredMethod(typeof(FirstPersonCharacter), nameof(FirstPersonCharacter.HandleRunningStaminaAndSpeed), Type.EmptyTypes);
            if (step == null || sprint == null) throw new MissingMethodException("FirstPersonCharacter.FixedUpdate or HandleRunningStaminaAndSpeed");
            _harmony.Patch(step, prefix: new HarmonyMethod(typeof(PlayerSwim), nameof(BeforeStep)),
                postfix: new HarmonyMethod(typeof(PlayerSwim), nameof(AfterStep)));
            _harmony.Patch(sprint, postfix: new HarmonyMethod(typeof(PlayerSwim), nameof(AfterSprint)));
            _hooked = true;
        }
        catch (Exception error)
        {
            _hookFailed = true;
            _warning?.Invoke("Swim tuning not hooked: " + error.Message);
        }
    }

    // The tuned swim speed scales the game's current one by tuned/unslowed, so its slows (and a mod's SetSwimSpeed) keep
    // their share.
    private static void BeforeStep(FirstPersonCharacter __instance)
    {
        _swapped = false;
        if (Overrides.Count == 0 || !IsLocal(__instance)) return;
        var t = Overrides[^1].Tuning;
        _gameSwim = __instance._swimSpeed;
        _gameDive = __instance.maxDiveVelocity;
        var unslowed = __instance._movementSlowIsActive ? __instance._swimSpeedBeforeSlow : _gameSwim;
        _wroteSwim = unslowed > 0 ? _gameSwim * (t.SwimSpeed / unslowed) : t.SwimSpeed;
        _wroteDive = t.DiveSpeed;
        __instance._swimSpeed = _wroteSwim;
        __instance.maxDiveVelocity = _wroteDive;
        _swapped = true;
    }

    private static void AfterSprint(FirstPersonCharacter __instance)
    {
        if (!_swapped || !__instance._isAnimControllerSwimming || !IsLocal(__instance)) return;
        var swim = __instance._swimSpeed;
        var t = Overrides[^1].Tuning;
        if (t.SprintSpeed == null || __instance._speed != swim * GameSprint) return;
        __instance._speed = swim * (t.Sprint / t.SwimSpeed);
    }

    private static void AfterStep(FirstPersonCharacter __instance)
    {
        if (_swapped) AfterTuned(__instance);
        if (!float.IsFinite(_drift) || !__instance._isAnimControllerSwimming || !IsLocal(__instance)) return;
        var drifting = __instance._rigidbody;
        if (!Live(drifting)) return;
        var velocity = drifting.velocity;
        velocity.y = _drift;
        drifting.velocity = velocity;
    }

    private static void AfterTuned(FirstPersonCharacter __instance)
    {
        _swapped = false;
        // Put the game's values back unless the game itself wrote new ones during the step.
        if (__instance._swimSpeed == _wroteSwim) __instance._swimSpeed = _gameSwim;
        if (__instance.maxDiveVelocity == _wroteDive) __instance.maxDiveVelocity = _gameDive;
        _steps++;
        var t = Overrides.Count > 0 ? Overrides[^1].Tuning : null;
        if (t == null || !__instance._isAnimControllerSwimming || t.Buoyancy == 0 && t.Drag == 0 && t.DepthLimit <= 0) return;
        var body = __instance._rigidbody;
        if (!Live(body)) return;
        var dt = Time.fixedDeltaTime;
        var v = body.velocity;
        if (t.Drag > 0) v *= MathF.Exp(-t.Drag * dt);
        v.y += t.Buoyancy * dt;
        if (t.DepthLimit > 0 && PlayerWater.TryReadLocal(out var water) && water.Depth > t.DepthLimit)
            v.y = Math.Max(v.y, Math.Min(2f, (water.Depth - t.DepthLimit) * 4f));
        body.velocity = v;
    }

    private sealed class TuningCodec : INetCodec<SwimTuning>
    {
        public void Write(BinaryWriter writer, in SwimTuning value)
        {
            var t = value ?? SwimTuning.Vanilla;
            writer.Write(t.SwimSpeed);
            writer.Write(t.SprintSpeed ?? float.NaN);
            writer.Write(t.DiveSpeed);
            writer.Write(t.Buoyancy);
            writer.Write(t.Drag);
            writer.Write(t.DepthLimit);
        }

        public SwimTuning Read(BinaryReader reader)
        {
            var swim = reader.ReadSingle();
            var sprint = reader.ReadSingle();
            var t = new SwimTuning
            {
                SwimSpeed = swim,
                SprintSpeed = float.IsNaN(sprint) ? null : sprint,
                DiveSpeed = reader.ReadSingle(),
                Buoyancy = reader.ReadSingle(),
                Drag = reader.ReadSingle(),
                DepthLimit = reader.ReadSingle()
            };
            return Valid(t) ? t : throw new InvalidDataException();
        }
    }

    private static bool IsLocal(FirstPersonCharacter controller)
    {
        var local = LocalPlayer._FpCharacter_k__BackingField;
        return local is not null && !local.WasCollected && local.Pointer == controller.Pointer;
    }

    private static string N(float value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static bool Live(UnityEngine.Object value) => value is not null && !value.WasCollected && value;
}
