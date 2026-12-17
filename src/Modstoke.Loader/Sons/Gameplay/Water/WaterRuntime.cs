// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Modstoke.Loader;

namespace Modstoke.Sons.Gameplay;

/// <summary>Starts the water foundations (state, breathing, the diver's body, swimming, water actions) and gives them their
/// console commands.</summary>
internal static class WaterRuntime
{
    private static Action<string> _warning;
    private static readonly List<IDisposable> ConsoleHolds = new();

    internal static HarmonyLib.Harmony Harmony { get; private set; }

    internal static void Install(HarmonyLib.Harmony harmony, Action<string> warning)
    {
        Harmony = harmony;
        _warning = warning;
        PlayerSwim.Install(harmony, warning);
        WaterActions.Install(harmony, warning);
        Breathing.Install();
        Diving.Install();
        ServerHosting.RegisterCommand("water.status", "water.status: this machine's player's water (and joined players' on the authority), "
            + "breathing, swim tuning and water actions.", _ => Reply(Status()));
        ServerHosting.RegisterCommand("water.tune", "water.tune swim|sprint|dive|buoyancy|drag|depth <value> ... | allow pickup|place|hold <id> "
            + "| clear: try swim tuning and water actions on this machine's player; on a server the tuning is also the one joined players "
            + "swim with and its movement checks accept (single player or server, logged; clear ends them).", Tune);
        ServerHosting.RegisterCommand("water.rescue", "water.rescue <steam id> [metres]: pull a struggling player up as a rescuer that far "
            + "above him (default 2 m) would, through the same checks as a player's rescue (single player or server, logged).", Rescue);
        WaterProbe.Register();
    }

    internal static void Warn(string text) => _warning?.Invoke(text);

    // Every frame: the water reading is cached per frame and its change events want the frame they happen in.
    internal static void Frame(float now)
    {
        // Named parts for captures: a first dive once stalled a frame 27 ms with nothing below this named.
        using (Timings.MeasureCapture("Sons.Gameplay.Water.Reading")) PlayerWater.Tick(now);
        using (Timings.MeasureCapture("Sons.Gameplay.Water.Breathing")) Breathing.Tick(now);
        using (Timings.MeasureCapture("Sons.Gameplay.Water.Diver")) Diving.Tick(now);
        WaterProbe.Tick(now);
    }

    // At the gameplay block's 10 Hz.
    internal static void Tick()
    {
        WaterActions.Tick();
        PlayerSwim.Tick();
        Diving.TickGear(UnityEngine.Time.unscaledTime);
    }

    internal static void Reset()
    {
        PlayerWater.Reset();
        Breathing.Reset();
        Diving.Reset();
        PlayerSwim.Reset();
    }

    internal static IEnumerable<string> Status() => PlayerWater.Lines().Concat(Breathing.Lines()).Concat(Diving.Lines())
        .Concat(PlayerSwim.Lines()).Concat(WaterActions.Lines());

    private static ServerHostReply Tune(ServerHostRequest request)
    {
        var args = request.Arguments.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        if (!GameplayAuthority.IsAuthority)
            return ServerHostReply.Fail("not-authority", "water.tune works in single player or on the server.");
        if (args.Length == 1 && args[0] == "clear")
        {
            foreach (var hold in ConsoleHolds) hold.Dispose();
            ConsoleHolds.Clear();
            RuntimeEntryPoint.LogSource?.LogInfo("Water: the console's swim tuning and water actions were cleared.");
            return Reply(Status());
        }
        if (args.Length == 3 && args[0] == "allow" && int.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            WaterAction? action = args[1] switch { "pickup" => WaterAction.PickUp, "place" => WaterAction.Place, "hold" => WaterAction.Hold, _ => null };
            if (action == null) return ServerHostReply.Fail("invalid-arguments", "water.tune allow pickup|place|hold <id>");
            ConsoleHolds.Add(WaterActions.Allow(action.Value, id, "console"));
            RuntimeEntryPoint.LogSource?.LogInfo("Water: the console allowed " + args[1] + " " + id + " in water.");
            return Reply(Status());
        }
        if (args.Length == 0 || args.Length % 2 != 0) return ServerHostReply.Fail("invalid-arguments", "water.tune swim|sprint|dive|buoyancy|drag|depth <value> ...");
        var t = PlayerSwim.Current;
        for (var i = 0; i < args.Length; i += 2)
        {
            if (!float.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !float.IsFinite(value))
                return ServerHostReply.Fail("invalid-arguments", "'" + args[i + 1] + "' isn't a number.");
            t = args[i] switch
            {
                "swim" => t with { SwimSpeed = value },
                "sprint" => t with { SprintSpeed = value },
                "dive" => t with { DiveSpeed = value },
                "buoyancy" => t with { Buoyancy = value },
                "drag" => t with { Drag = value },
                "depth" => t with { DepthLimit = value },
                _ => null
            };
            if (t == null) return ServerHostReply.Fail("invalid-arguments", "'" + args[i] + "' isn't swim, sprint, dive, buoyancy, drag or depth.");
        }
        // The game's sprint is a fifth over its swim; a swim speed given alone keeps that.
        if (Array.IndexOf(args, "swim") >= 0 && Array.IndexOf(args, "sprint") < 0) t = t with { SprintSpeed = null };
        try { ConsoleHolds.Add(PlayerSwim.Override("console", t)); }
        catch (ArgumentOutOfRangeException error) { return ServerHostReply.Fail("invalid-arguments", error.Message); }
        RuntimeEntryPoint.LogSource?.LogInfo("Water: the console tuned swimming: " + string.Join(" ", args) + ".");
        return Reply(Status());
    }

    private static ServerHostReply Rescue(ServerHostRequest request)
    {
        var args = request.Arguments.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        if (!GameplayAuthority.IsAuthority)
            return ServerHostReply.Fail("not-authority", "water.rescue works in single player or on the server.");
        var metres = 2f;
        if (args.Length is < 1 or > 2 || !ulong.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out var steamId)
            || args.Length == 2 && (!float.TryParse(args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out metres) || !float.IsFinite(metres)))
            return ServerHostReply.Fail("invalid-arguments", "water.rescue <steam id> [metres]");
        var refused = Breathing.RescueFromConsole(new PlayerKey(steamId), metres);
        return refused == null ? ServerHostReply.Ok(null, "Pulled " + steamId + " up for a breath.") : ServerHostReply.Fail("refused", refused);
    }

    private static ServerHostReply Reply(IEnumerable<string> lines) => ServerHostReply.Ok(null, string.Join("\n", lines));
}
