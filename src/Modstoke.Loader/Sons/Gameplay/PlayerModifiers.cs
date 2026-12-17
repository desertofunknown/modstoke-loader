// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using Modstoke.Loader;

namespace Modstoke.Sons.Gameplay;

/// <summary>How a modifier changes a channel.</summary>
public enum ModOp : byte
{
    /// <summary>Adds to the channel's base: rating points, or for a multiplier channel a share of it (+0.2 is x1.2).</summary>
    Add,
    /// <summary>Multiplies the channel after every add.</summary>
    Mul
}

/// <summary>One channel as this machine's player has it now.</summary>
/// <param name="Base">The provided base, else what the game alone holds, else the channel's neutral value.</param>
/// <param name="BaseSource">The source that provides the base; null when it is the game's own value.</param>
/// <param name="Native">Whether the channel writes a game field (false for channels other systems read, such as MeleeDamage).</param>
public readonly record struct AppliedChannel(ModChannel Channel, float Base, float Added, float Multiplier, float Final,
    string BaseSource, int Modifiers, bool Native);

/// <summary>Modifiers on this machine's player: one broker for the game's rating, regen and wetness fields.</summary>
/// <remarks>
/// Game thread only. Mods never write those fields themselves. A rating channel (the ratings, TreeCutDamage,
/// CompanionQueueSlots) is (base + adds) x muls; a multiplier channel (RestRegen, StaminaRegen, HealthRegen, MeleeDamage,
/// SwingStaminaCost, LiftStrengthGain, CompanionTrustLoss, StaminaCap, AimSway and the speeds) is base x (1 + adds) x
/// muls. The broker keeps what the game itself puts in each field (clothing, armour, a save's equip replay, food) as that field's own base, so the game's
/// changes are kept and never stacked on top of ours; when the last modifier goes, the field holds the game's own value
/// again: exactly when the game changed nothing meanwhile, else within one float step, since the game's own adds are only
/// seen as the difference they made. A provided base replaces the game's own (Survival's layered clothing). What the server granted is applied
/// here on the player's own machine, like the game's vitals, so it is client-trusted.
/// </remarks>
public static partial class PlayerModifiers
{
    private static readonly Channel[] Channels = CreateChannels();
    private static int _active;

    private sealed class Channel(ModChannel id, bool multiplier)
    {
        internal readonly ModChannel Id = id;
        internal readonly bool Multiplier = multiplier;
        internal readonly List<Modifier> Modifiers = new();
        internal readonly List<BaseProvider> Bases = new();
        internal bool Active => Modifiers.Count > 0 || Bases.Count > 0;
    }

    private sealed class Modifier(Channel channel, ModOp op, float value, string source) : IDisposable
    {
        internal readonly ModOp Op = op;
        internal readonly float Value = value;
        internal readonly string Source = source;

        public void Dispose() => Remove(channel, channel.Modifiers, this);
    }

    private sealed class BaseProvider(Channel channel, Func<float> read, int priority, string source) : IDisposable
    {
        internal readonly Func<float> Read = read;
        internal readonly int Priority = priority;
        internal bool Failed;
        internal readonly string Source = source;

        public void Dispose() => Remove(channel, channel.Bases, this);
    }

    /// <summary>Adds a modifier until the handle is disposed.</summary>
    /// <param name="sourceId">Who added it, as the console and diagnostics name it ("effect:modstoke.survival:warmed").</param>
    public static IDisposable Add(ModChannel channel, ModOp op, float value, string sourceId)
    {
        if (!float.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value));
        var found = Find(channel);
        var modifier = new Modifier(found, op, value, sourceId ?? "unknown");
        found.Modifiers.Add(modifier);
        Activate();
        return modifier;
    }

    /// <summary>Replaces the game's own base for a channel until the handle is disposed. The highest priority wins.</summary>
    /// <remarks><paramref name="value"/> is read every frame the channel applies, so it should return a kept number.</remarks>
    public static IDisposable ProvideBase(ModChannel channel, Func<float> value, int priority, string sourceId)
    {
        ArgumentNullException.ThrowIfNull(value);
        var found = Find(channel);
        var provider = new BaseProvider(found, value, priority, sourceId ?? "unknown");
        var index = found.Bases.FindIndex(other => other.Priority < priority);
        found.Bases.Insert(index < 0 ? found.Bases.Count : index, provider);
        Activate();
        return provider;
    }

    /// <summary>The channel as applied now; false when nothing modifies it.</summary>
    public static bool TryReadApplied(ModChannel channel, out AppliedChannel applied)
    {
        applied = default;
        var found = Find(channel);
        if (!found.Active) return false;
        var native = NativeSinks.TryGetOwn(channel, out var own);
        var (baseValue, source) = Base(found, native ? own : found.Multiplier ? 1f : 0f);
        Compose(found, out var added, out var multiplier);
        applied = new AppliedChannel(channel, baseValue, added, multiplier, Final(found, baseValue, added, multiplier), source,
            found.Modifiers.Count, NativeSinks.Writes(channel));
        return true;
    }

    /// <summary>A channel no game field holds, as this machine's player has it now: its base with every modifier, or the
    /// neutral value (1 for a multiplier, 0 for a rating) while nothing modifies it. Costs no allocation, so it can be
    /// read every frame (AimSway in a sway update).</summary>
    public static float Current(ModChannel channel)
    {
        var found = Find(channel);
        var neutral = found.Multiplier ? 1f : 0f;
        if (!found.Active) return neutral;
        var (baseValue, _) = Base(found, neutral);
        Compose(found, out var added, out var multiplier);
        return Final(found, baseValue, added, multiplier);
    }

    /// <summary>Whether any channel is modified now; the game fields are visited only then.</summary>
    internal static bool Active => _active > 0;

    internal static bool IsActive(ModChannel channel) => (uint)channel < (uint)Channels.Length && Channels[(int)channel].Active;

    /// <summary>Whether the channel is a multiplier with a neutral base of 1, rather than a rating that adds up.</summary>
    internal static bool IsMultiplier(ModChannel channel) => Find(channel).Multiplier;

    /// <summary>The value a channel's field should hold, given what the game alone holds in it.</summary>
    internal static float Compose(ModChannel channel, float own)
    {
        var found = Find(channel);
        var (baseValue, _) = Base(found, own);
        Compose(found, out var added, out var multiplier);
        return Final(found, baseValue, added, multiplier);
    }

    internal static IEnumerable<string> Lines()
    {
        var any = false;
        foreach (var channel in Channels)
        {
            if (!TryReadApplied(channel.Id, out var applied)) continue;
            any = true;
            var line = channel.Id + ": base " + F(applied.Base) + " (" + (applied.BaseSource ?? "the game's own") + ")"
                + (channel.Multiplier ? " x (1 + " + F(applied.Added) + ")" : " + " + F(applied.Added))
                + " x " + F(applied.Multiplier) + " = " + F(applied.Final);
            if (NativeSinks.TryDescribe(channel.Id, out var native)) line += "; " + native;
            else if (TryDescribeScalar(channel.Id, out var scalar) || TryDescribeMovement(channel.Id, out scalar)) line += "; " + scalar;
            else if (!applied.Native) line += "; read by other systems, no game field";
            yield return line;
            foreach (var provider in channel.Bases)
                yield return "  base " + provider.Source + " priority " + provider.Priority + (provider.Failed ? " failed" : " = " + F(Safe(provider)));
            foreach (var modifier in channel.Modifiers) yield return "  " + modifier.Op + " " + F(modifier.Value) + " from " + modifier.Source;
        }
        foreach (var refusal in RefusalLines())
        {
            any = true;
            yield return refusal;
        }
        if (!any) yield return "no channel is modified and no act refused on this machine's player";
    }

    private static Channel[] CreateChannels()
    {
        var values = Enum.GetValues<ModChannel>();
        var max = 0;
        foreach (var value in values) max = Math.Max(max, (int)value);
        var channels = new Channel[max + 1];
        for (var i = 0; i < channels.Length; i++)
        {
            var id = (ModChannel)i;
            channels[i] = new Channel(id, id is ModChannel.RestRegen or ModChannel.StaminaRegen or ModChannel.HealthRegen
                or ModChannel.MeleeDamage or ModChannel.SwingStaminaCost or ModChannel.LiftStrengthGain or ModChannel.CompanionTrustLoss
                or ModChannel.WalkSpeed or ModChannel.RunSpeed or ModChannel.SwimSpeed or ModChannel.StaminaCap or ModChannel.AimSway);
        }
        return channels;
    }

    private static Channel Find(ModChannel channel) => (uint)channel < (uint)Channels.Length
        ? Channels[(int)channel] : throw new ArgumentOutOfRangeException(nameof(channel));

    private static (float Value, string Source) Base(Channel channel, float own)
    {
        foreach (var provider in channel.Bases)
        {
            var value = Safe(provider);
            if (float.IsFinite(value)) return (value, provider.Source);
        }
        return (own, null);
    }

    private static void Compose(Channel channel, out float added, out float multiplier)
    {
        // In double, so adds and removes in any order compose to the same float.
        double add = 0, mul = 1;
        foreach (var modifier in channel.Modifiers)
            if (modifier.Op == ModOp.Add) add += modifier.Value;
            else mul *= modifier.Value;
        added = (float)add;
        multiplier = (float)mul;
    }

    private static float Final(Channel channel, float baseValue, float added, float multiplier) => channel.Multiplier
        ? (float)((double)baseValue * (1.0 + added) * multiplier)
        : (float)(((double)baseValue + added) * multiplier);

    // A base that gives no number counts for nothing now; one that throws is marked failed and never asked again, and
    // the next one, or the game's own, takes over. Its handle still removes it.
    private static float Safe(BaseProvider provider)
    {
        if (provider.Failed) return float.NaN;
        try { return provider.Read(); }
        catch (Exception error)
        {
            provider.Failed = true;
            GameplayRuntime.ReportHandler("modifiers " + provider.Source, error);
            return float.NaN;
        }
    }

    private static void Activate()
    {
        _active = 0;
        foreach (var channel in Channels)
            if (channel.Active) _active++;
        if (_active > 0) ThermalProviders.EnsureHooks();
        EnsureScalarHooks();
    }

    private static void Remove<T>(Channel channel, List<T> list, T item) where T : class
    {
        if (!list.Remove(item)) return;
        if (!channel.Active) NativeSinks.Release(channel.Id);
        Activate();
    }

    private static string F(float value) => value.ToString("0.000###", CultureInfo.InvariantCulture);
}
