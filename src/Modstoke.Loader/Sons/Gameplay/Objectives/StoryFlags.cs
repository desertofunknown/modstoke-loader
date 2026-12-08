// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Globalization;
using Modstoke.Loader;
using global::Sons.Multiplayer;
using NativeGameState = global::Sons.Save.GameState;

namespace Modstoke.Sons.Gameplay;

/// <summary>
/// <c>gameplay.flags get|set &lt;name&gt; [value]</c>: reads or sets one of the game's named story values, such as
/// Endgame.GoldRoomCompleted, to make a test save. Only on an authority and from the desktop or server console; a set
/// goes through the game's own path (create, set, replicate) and is logged, since the save is a test save from then on.
/// </summary>
internal static class StoryFlags
{
    internal static void Install() => ServerHosting.RegisterCommand("gameplay.flags", "gameplay.flags get|set <name> [value]: a named story "
        + "value of the world, such as Endgame.GoldRoomCompleted; set makes a test save (authority, desktop or server console, logged).", Command);

    private static ServerHostReply Command(ServerHostRequest request)
    {
        var args = request.Arguments.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        var set = args.Length == 3 && args[0] == "set";
        if (!(args.Length == 2 && args[0] == "get" || set))
            return ServerHostReply.Fail("invalid-arguments", "gameplay.flags get <name> | set <name> <value>");
        if (request.Origin is not ("stdin" or "tcp" or "pipe"))
            return ServerHostReply.Fail("unavailable", "Story values are a test-save tool, used from the desktop or server console only.");
        if (!GameplayAuthority.IsAuthority) return ServerHostReply.Fail("refused", "Only single player or the server holds the world's story values.");
        if (!GameRuntime.IsWorldLoaded) return ServerHostReply.Fail("not-ready", "No world is loaded.");
        var name = args[1];
        if (!set)
            return ServerHostReply.Ok(null, name + " = " + (NativeGameState.TryGet(name, out var value) && value != null
                ? value._SaveValue_k__BackingField.ToString(CultureInfo.InvariantCulture) : "not set"));
        if (!int.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
            return ServerHostReply.Fail("invalid-arguments", "The value is a whole number.");
        var data = NativeGameState.GetOrCreate(name, 0, false);
        if (data == null) return ServerHostReply.Fail("unavailable", "The game made no story value called " + name + ".");
        data.SetValue(number);
        if (BoltNetwork.isRunning) NamedIntDataBoltExtensions.UpdateInBoltNetwork(data, true);
        Objectives.Poke();
        RuntimeEntryPoint.LogSource?.LogWarning("Story value " + name + " set to " + number + " from the " + request.Origin
            + " console: this world is a test save from now on.");
        return ServerHostReply.Ok(null, name + " set to " + number + ". This world is a test save now.");
    }
}
