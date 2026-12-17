// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.IO;
using Modstoke.Sons.Gameplay;

namespace Modstoke.Sons.Npc;

/// <summary>How aware one NPC is of one player, lowest first.</summary>
public enum AwarenessLevel : byte
{
    Unaware,
    /// <summary>It saw or heard something of the player and hasn't decided: watching, stalking, turning toward a noise.</summary>
    Curious,
    /// <summary>It was alerted to the player and has lost them: hunting the last place it saw them.</summary>
    Searching,
    /// <summary>It is alerted and has the player in sight, or is going for them.</summary>
    Alerted,
    /// <summary>It is fighting the player: in combat, with the player as its target and in sight.</summary>
    Engaged
}

/// <summary>One NPC's awareness of the local player, as that player receives it.</summary>
/// <param name="NpcId">The NPC's durable id (<see cref="NpcInfo.Id"/>).</param>
/// <param name="TypeId">The game's actor type, for wording such as "a cannibal" in subtitles.</param>
/// <param name="Bearing">
/// Direction from the player to the NPC around the world's up axis, in steps of <see cref="NpcAwareness.BearingStep"/>
/// degrees from world north (+Z), clockwise. Deliberately coarse, and with no distance, so it can't serve as radar.
/// </param>
public readonly record struct AwarenessMark(int NpcId, int TypeId, AwarenessLevel Level, byte Bearing)
{
    public float BearingDegrees => Bearing * NpcAwareness.BearingStep;
}

/// <summary>A change in one NPC's awareness of one player, on the authority.</summary>
public readonly record struct AwarenessChange(int NpcId, PlayerKey Player, AwarenessLevel Before, AwarenessLevel After);

/// <summary>What NPCs know about each player, read from the game's own AI on the authority and sent to that player alone.</summary>
/// <remarks>
/// Game thread. Nothing runs until a mod calls <see cref="Enable"/>; call it at mod start on every side. The authority
/// (single player, listen host, dedicated server) then reads the full actors within 60 m of each player five times a
/// second: what the actor last saw and when, whether it is alerted or in combat, and what it is going for. Levels rise
/// at once and fall one step at a time, so a glance away doesn't drop a hunt. Each player receives only the NPCs aware of
/// them (at most <see cref="MaximumMarks"/>), as an Owner-scope NetState value under the module
/// <c>modstoke.awareness</c>: a client that never called Enable doesn't announce that module and receives nothing, and
/// vanilla players never do. Never changes what an NPC does.
/// </remarks>
public static partial class NpcAwareness
{
    /// <summary>Degrees per bearing step.</summary>
    public const int BearingStep = 15;

    /// <summary>Most marks one player receives.</summary>
    public const int MaximumMarks = 16;

    internal const string Module = "modstoke.awareness";
    private static NetStateKey<AwarenessMark[]> _key;
    private static AwarenessMark[] _local = Array.Empty<AwarenessMark>();

    /// <summary>True once a mod on this side called <see cref="Enable"/>.</summary>
    public static bool Enabled => _key != null;

    /// <summary>The NPCs aware of the local player now, highest first. Empty on a dedicated server.</summary>
    public static IReadOnlyList<AwarenessMark> Local => _local;

    /// <summary>The local player's marks changed.</summary>
    public static event Action<IReadOnlyList<AwarenessMark>> LocalChanged;

    /// <summary>One NPC's awareness of one player changed (authority).</summary>
    public static event Action<AwarenessChange> Changed;

    /// <summary>Turns awareness on for this process. Safe to call more than once.</summary>
    public static void Enable()
    {
        if (_key != null) return;
        _key = NetState.Register(Module, "marks", NetScope.Owner, new MarksCodec());
        _key.Changed += OnLocal;
    }

    /// <summary>One NPC's awareness of one player as last judged (authority); Unaware when it isn't tracked.</summary>
    public static AwarenessLevel Level(int npcId, PlayerKey player)
        => Pairs.TryGetValue((npcId, player), out var pair) ? pair.Shown : AwarenessLevel.Unaware;

    /// <summary>How long before the last awareness pass (five a second) one NPC last had one player in sight, from the
    /// game's own list of what the actor saw lately (authority).</summary>
    /// <returns>False when the NPC is not within 60 m of the player or has no sight of them in that list.</returns>
    public static bool TryReadSeen(int npcId, PlayerKey player, out float seconds)
    {
        seconds = float.PositiveInfinity;
        if (!Pairs.TryGetValue((npcId, player), out var pair) || !pair.InRange || float.IsPositiveInfinity(pair.SeenAge)) return false;
        seconds = pair.SeenAge;
        return true;
    }

    internal static void ClearLocal()
    {
        if (_local.Length == 0) return;
        OnLocal(Array.Empty<AwarenessMark>());
    }

    private static void OnLocal(AwarenessMark[] marks)
    {
        _local = marks ?? Array.Empty<AwarenessMark>();
        var handlers = LocalChanged;
        if (handlers == null) return;
        using var timing = global::Modstoke.Loader.Timings.MeasureCapture("Npc.Awareness.LocalView");
        foreach (var handler in handlers.GetInvocationList())
        {
            try { ((Action<IReadOnlyList<AwarenessMark>>)handler)(_local); }
            catch (Exception error) { GameplayRuntime.ReportHandler("awareness view", error); }
        }
    }

    // 8 bytes a mark: the id, the type, the level and the bearing step.
    private sealed class MarksCodec : INetCodec<AwarenessMark[]>
    {
        public void Write(BinaryWriter writer, in AwarenessMark[] value)
        {
            writer.Write((byte)value.Length);
            foreach (var mark in value)
            {
                writer.Write(mark.NpcId);
                writer.Write((ushort)mark.TypeId);
                writer.Write((byte)mark.Level);
                writer.Write(mark.Bearing);
            }
        }

        public AwarenessMark[] Read(BinaryReader reader)
        {
            var count = reader.ReadByte();
            if (count > MaximumMarks) throw new InvalidDataException();
            var marks = new AwarenessMark[count];
            for (var i = 0; i < count; i++)
            {
                var id = reader.ReadInt32();
                var type = reader.ReadUInt16();
                var level = reader.ReadByte();
                var bearing = reader.ReadByte();
                if (level > (byte)AwarenessLevel.Engaged || bearing >= 360 / BearingStep) throw new InvalidDataException();
                marks[i] = new AwarenessMark(id, type, (AwarenessLevel)level, bearing);
            }
            return marks;
        }
    }
}
