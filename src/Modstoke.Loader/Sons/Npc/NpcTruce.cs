// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using BepInEx.Unity.IL2CPP.Hook;
using HarmonyLib;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime;
using Modstoke.Sons.Gameplay;
using global::Sons.Ai.Vail;
using global::Sons.Ai.Vail.StimuliTypes;

namespace Modstoke.Sons.Npc;

/// <summary>Makes one family of NPCs stop taking one player as a target, on the authority.</summary>
/// <remarks>
/// The game asks each player's stimulus whether it is valid for an actor before that actor may choose it
/// (<c>PlayerStimuli.Validate</c>); its own rule there hides a player in a red mask from cannibals not yet fighting. A
/// held pair answers no in the same place for every member of the family, fighting or not, so the family's "enemy"
/// queries pass over that player and find whatever else is hostile: mutants, another player. Nothing is written into
/// the save or the actor, so releasing the pair gives the game's behaviour back at once, and a vanilla client sees only
/// cannibals that leave that player alone.
/// One member can be exempted (an envoy that must still look at the player it came to meet).
/// The hook is a native detour put in place by the first pair held in a session, or by <see cref="Prepare"/>: until
/// then, and for good where no mod ever holds one, the game's own code runs untouched. In place it costs one call
/// through and, while a pair is held, one short array walk per check of a player.
/// Authority only; elsewhere the calls answer false. Pairs last until released or the world closes.
/// </remarks>
public static class NpcTruce
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte ValidateDelegate(nint stimuli, nint actor, nint methodInfo);

    private readonly record struct Pair(nint Stimuli, int Family);

    private static readonly HashSet<(int Family, PlayerKey Player)> Held = new();
    private static readonly HashSet<int> Exempted = new();
    private static Pair[] _pairs = Array.Empty<Pair>();
    private static int[] _exempt = Array.Empty<int>();
    private static INativeDetour _detour;
    private static ValidateDelegate _callback, _original;
    private static nint _entry;
    private static int _simOffset, _familyOffset, _idOffset;
    private static bool _ready, _applied;
    private static long _asked, _hidden;
    private static string _why = "not installed";

    /// <summary>True when pairs can be held here; false leaves every check native.</summary>
    public static bool Installed => _ready;

    /// <summary>Pairs held now.</summary>
    public static int Count => Held.Count;

    /// <summary>Checks of a player made while a pair was held, and those answered no because of one.</summary>
    public static (long Asked, long Hidden) Counts => (Interlocked.Read(ref _asked), Interlocked.Read(ref _hidden));

    /// <summary>True while the family passes over the player.</summary>
    public static bool IsHeld(int familyId, PlayerKey player) => Held.Contains((familyId, player));

    /// <summary>True while this NPC passes over the player: its family holds them and it is not exempt.</summary>
    public static bool PassesOver(int npcId, int familyId, PlayerKey player)
        => Held.Count > 0 && Held.Contains((familyId, player)) && !Exempted.Contains(npcId);

    /// <summary>The family stops taking the player as a target. False when it cannot be done here.</summary>
    public static bool Hold(int familyId, PlayerKey player)
    {
        if (!_ready || familyId <= 0 || !player.IsValid || !GameplayAuthority.IsAuthority || !GameRuntime.IsWorldLoaded) return false;
        if (!Held.Add((familyId, player))) return true;
        Sync();
        return true;
    }

    /// <summary>The family sees the player as the game has it again. False when the pair was not held.</summary>
    public static bool Release(int familyId, PlayerKey player)
    {
        if (!Held.Remove((familyId, player))) return false;
        Sync();
        return true;
    }

    /// <summary>One NPC keeps seeing the players its family passes over, or stops again.</summary>
    public static void Exempt(int npcId, bool exempt)
    {
        if (npcId == 0 || !(exempt ? Exempted.Add(npcId) : Exempted.Remove(npcId))) return;
        var ids = new int[Exempted.Count];
        Exempted.CopyTo(ids);
        Volatile.Write(ref _exempt, ids);
    }

    /// <summary>
    /// Puts the hook in place now instead of with the first pair held. Patching the game's check takes a couple of
    /// milliseconds once; a mod that knows it will hold pairs calls this while a world loads. False when it cannot be done.
    /// </summary>
    public static bool Prepare()
    {
        if (!_ready || !GameplayAuthority.IsAuthority) return false;
        Apply();
        return _applied;
    }

    /// <summary>Releases every pair and exemption.</summary>
    public static void Clear()
    {
        if (Held.Count == 0 && Exempted.Count == 0) return;
        Held.Clear();
        Exempted.Clear();
        Volatile.Write(ref _exempt, Array.Empty<int>());
        Sync();
    }

    internal static void Install(Action<string> warning)
    {
        if (_ready || _entry != 0) return;
        try
        {
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new PlatformNotSupportedException("needs the Windows x64 game");
            var method = AccessTools.Method(typeof(PlayerStimuli), nameof(PlayerStimuli.Validate), new[] { typeof(VailActor) })
                ?? throw new MissingMethodException(nameof(PlayerStimuli), nameof(PlayerStimuli.Validate));
            if (method.DeclaringType != typeof(PlayerStimuli)) throw new MissingMethodException("PlayerStimuli has no Validate of its own");
            var field = Il2CppInteropUtils.GetIl2CppMethodInfoPointerFieldForGeneratedMethod(method);
            if (field?.GetValue(null) is not nint info || info == 0) throw new InvalidOperationException("no method info");
            _entry = Marshal.ReadIntPtr(info);
            if (_entry == 0) throw new InvalidOperationException("no entry point");
            _simOffset = Offset(Il2CppClassPointerStore<VailActor>.NativeClassPtr, "_worldSimActor");
            _familyOffset = Offset(Il2CppClassPointerStore<WorldSimActor>.NativeClassPtr, "<FamilyId>k__BackingField");
            _idOffset = Offset(Il2CppClassPointerStore<WorldSimActor>.NativeClassPtr, "_uniqueId");
            _callback = Validate;
            _detour = INativeDetour.Create(_entry, _callback);
            _original = _detour.GenerateTrampoline<ValidateDelegate>();
            GameRuntime.WorldChanged += _ => Clear();
            _ready = true;
            _why = "ready";
        }
        catch (Exception error)
        {
            _why = error.Message;
            warning?.Invoke("NPC truces are off, so every family sees every player as the game has it: " + error.Message);
        }
    }

    /// <summary>Follows the players' stimuli (a respawn brings a new one) and puts the hook in with the first pair.</summary>
    internal static void Sync()
    {
        if (!_ready) return;
        if (Held.Count == 0)
        {
            Volatile.Write(ref _pairs, Array.Empty<Pair>());
            return;
        }
        var pairs = new List<Pair>(Held.Count);
        foreach (var (family, player) in Held)
            foreach (var known in AiPlayers.All)
                if (known.Key == player && known.StimuliPointer != IntPtr.Zero) pairs.Add(new Pair(known.StimuliPointer, family));
        Volatile.Write(ref _pairs, pairs.ToArray());
        Apply();
    }

    private static void Apply()
    {
        if (_applied) return;
        try
        {
            _detour.Apply();
            _applied = true;
        }
        catch (Exception error)
        {
            _ready = false;
            _why = error.Message;
            Volatile.Write(ref _pairs, Array.Empty<Pair>());
            GameplayRuntime.ReportHandler("npc truce apply", error);
        }
    }

    internal static void Describe(List<string> lines)
    {
        var (asked, hidden) = Counts;
        lines.Add("truce hook: " + (_ready ? _applied ? "in place" : "ready, not in place until a pair is held" : "off (" + _why + ")") + "; " + Held.Count
            + " pair(s) held, " + _pairs.Length + " bound to a player here, " + Exempted.Count + " NPC(s) exempt; " + asked
            + " check(s) while held, " + hidden + " answered no");
        foreach (var (family, player) in Held) lines.Add("  family " + family + " passes over player " + player);
    }

    // On the game's own thread, for every check of a player while any pair is held. No managed object is made here.
    private static unsafe byte Validate(nint stimuli, nint actor, nint methodInfo)
    {
        var valid = _original(stimuli, actor, methodInfo);
        var pairs = _pairs;
        if (pairs.Length == 0) return valid;
        _asked++;
        if (valid == 0 || actor == 0) return valid;
        for (var i = 0; i < pairs.Length; i++)
        {
            if (pairs[i].Stimuli != stimuli) continue;
            var sim = *(nint*)(actor + _simOffset);
            if (sim == 0 || *(int*)(sim + _familyOffset) != pairs[i].Family) continue;
            var exempt = _exempt;
            if (exempt.Length != 0 && Array.IndexOf(exempt, *(int*)(sim + _idOffset)) >= 0) return valid;
            _hidden++;
            return 0;
        }
        return valid;
    }

    private static int Offset(nint type, string field)
    {
        var info = IL2CPP.GetIl2CppField(type, field);
        if (info == 0) throw new MissingFieldException(field);
        var offset = (int)IL2CPP.il2cpp_field_get_offset(info);
        if (offset <= 0) throw new InvalidOperationException("no offset for " + field);
        return offset;
    }
}
