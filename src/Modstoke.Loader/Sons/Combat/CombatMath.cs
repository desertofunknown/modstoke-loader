// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using HarmonyLib;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;

namespace Modstoke.Sons.Combat;

/// <summary>Which side asks for a factor: the attacking player's own game, or the authority judging the hit.</summary>
/// <remarks>Single player and a listen host's own hits ask on both sides on one machine, with the same key.</remarks>
public enum CombatSide : byte
{
    Attacker,
    Authority
}

/// <param name="ItemId">The attacker's held item: exact for local hits, the replicated right-hand item for remote ones, 0 unknown.</param>
public readonly record struct CombatContext(PlayerKey Attacker, int ItemId, CombatSide Side);

/// <summary>One source's factor for a channel; 1 for no opinion.</summary>
/// <remarks>Called on every hit: no allocation, and only from data the asking side holds.</remarks>
public delegate float CombatFactor(in CombatContext context);

/// <summary>The game's melee damage: weapon damage (swing, ground smash or charge) x plating x strength, then mod factors and the node.</summary>
public readonly record struct MeleeDamageInputs(float WeaponDamage, float Plating = 1, float Strength = 1, float Factors = 1, float Node = 1);

/// <summary>Projectile damage: ammunition damage x zone x energy x mod factors. Energy stays 1 until ballistics are surveyed.</summary>
public readonly record struct ProjectileInputs(float AmmoDamage, float Zone = 1, float Energy = 1, float Factors = 1);

/// <summary>One damage formula for both sides of a hit, and the factors mods add to it.</summary>
/// <remarks>
/// The attacker's game applies <see cref="ModChannel.MeleeDamage"/> where the game builds a melee hit
/// (<c>weaponInfo.GetMeleeImpactData</c>, after weapon damage, plating and strength), so the hit it sends already carries
/// <see cref="Melee"/>. The authority recomputes the same product from its own records in <see cref="ServerCombatRules"/>
/// and takes <see cref="Clamp"/> of a remote claim. Game thread only.
/// </remarks>
public static class CombatMath
{
    /// <summary>The game's melee bonus per strength level.</summary>
    public const float StrengthPerLevel = 0.01f;
    /// <summary>How far a remote claim may exceed the expected damage before it is cut.</summary>
    public const float Tolerance = 1.02f;
    public const float MaxFactor = 4f;

    private static readonly object Gate = new();
    private static Source[] _melee = Array.Empty<Source>();
    private static bool _sinkTried;
    // The impact data the game reuses for a weapon, and the raw damage last written into it. A repeat contact with a
    // structure keeps the data the game built for the swing, which already carries the factor.
    private static IntPtr _scaledData;
    private static float _scaledDamage;
    // The game's own damage for the local player's last swing, before the factor, kept for the authority's check of
    // the same hit in this frame.
    private static float _meleeBase;
    private static int _meleeBaseFrame = -1;

    private sealed class Source(string id, CombatFactor factor) : IDisposable
    {
        internal readonly string Id = id;
        internal readonly CombatFactor Factor = factor;

        public void Dispose() => Remove(this);
    }

    public static float Melee(in MeleeDamageInputs inputs)
        => Product(inputs.WeaponDamage * inputs.Plating * inputs.Strength * inputs.Factors * inputs.Node);

    public static float Projectile(in ProjectileInputs inputs)
        => Product(inputs.AmmoDamage * inputs.Zone * inputs.Energy * inputs.Factors);

    public static float StrengthFactor(int level, float perLevel = StrengthPerLevel) => 1f + Math.Max(0, level) * perLevel;

    /// <summary>The highest damage the game gives any ammunition of a projectile type.</summary>
    public static float AmmoDamage(ImpactProjectileType type) => type switch
    {
        ImpactProjectileType.Bullet => 70f,
        ImpactProjectileType.Arrow => 100f,
        ImpactProjectileType.ShotgunBuckshot => 25f,
        ImpactProjectileType.NonLethal => 4f,
        ImpactProjectileType.Spear => 100f,
        ImpactProjectileType.HeavyBullet => 100f,
        ImpactProjectileType.ShotgunSlug => 100f,
        _ => 0f
    };

    /// <summary>Adds a source to a channel; a source with the same id replaces it. Dispose to remove.</summary>
    /// <exception cref="ArgumentException">The channel isn't one combat applies (only MeleeDamage), or the id is empty.</exception>
    public static IDisposable AddFactor(ModChannel channel, string sourceId, CombatFactor factor)
    {
        ArgumentNullException.ThrowIfNull(factor);
        if (channel != ModChannel.MeleeDamage) throw new ArgumentException(channel + " is not a combat channel.", nameof(channel));
        if (string.IsNullOrWhiteSpace(sourceId)) throw new ArgumentException("A factor needs a source id.", nameof(sourceId));
        var source = new Source(sourceId, factor);
        lock (Gate)
        {
            var sources = _melee;
            var index = Array.FindIndex(sources, s => s.Id == sourceId);
            var next = index < 0 ? new Source[sources.Length + 1] : (Source[])sources.Clone();
            if (index < 0) Array.Copy(sources, next, sources.Length);
            next[index < 0 ? sources.Length : index] = source;
            _melee = next;
        }
        InstallSink();
        return source;
    }

    /// <summary>The product of every source's factor for the channel, within [0, <see cref="MaxFactor"/>]; 1 with none.</summary>
    public static float Factor(ModChannel channel, in CombatContext context)
    {
        if (channel != ModChannel.MeleeDamage) return 1f;
        var product = 1f;
        foreach (var source in _melee)
        {
            float value;
            try { value = source.Factor(in context); }
            catch (Exception error)
            {
                Drop(source, "failed (" + error.GetType().Name + ": " + error.Message + ")");
                continue;
            }
            if (!float.IsFinite(value))
            {
                Drop(source, "returned " + value);
                continue;
            }
            product *= Math.Max(0f, value);
        }
        return Math.Clamp(product, 0f, MaxFactor);
    }

    public static float Allowed(float expected) => expected * Tolerance;

    public static float Clamp(float claimed, float expected)
        => float.IsFinite(claimed) ? Math.Max(0f, Math.Min(claimed, Allowed(expected))) : 0f;

    /// <summary>Whether two damage values match within a share of the larger one.</summary>
    public static bool Agrees(float predicted, float expected, float within = 0.01f)
        => Math.Abs(predicted - expected) <= within * Math.Max(Math.Abs(predicted), Math.Abs(expected)) + 1e-4f;

    internal static int SourceCount => _melee.Length;

    // The game's damage for a melee hit this frame before the factor, or the given raw damage when no factor applied.
    internal static float TakeMeleeBase(float raw)
        => _meleeBaseFrame == UnityEngine.Time.frameCount ? _meleeBase : raw;

    internal static string SourceNames => string.Join(", ", Array.ConvertAll(_melee, s => s.Id));

    private static float Product(float value) => float.IsFinite(value) ? Math.Max(0f, value) : 0f;

    private static void Remove(Source source)
    {
        lock (Gate)
        {
            if (Array.IndexOf(_melee, source) < 0) return;
            _melee = Array.FindAll(_melee, s => !ReferenceEquals(s, source));
        }
    }

    private static void Drop(Source source, string why)
    {
        Remove(source);
        RuntimeEntryPoint.LogSource?.LogWarning("Combat: the melee damage factor " + source.Id + " " + why + " and was removed.");
    }

    // A dedicated server builds no melee hits of its own; everywhere else the local player's swings get the factor.
    private static void InstallSink()
    {
        if (_sinkTried || GameBuild.IsDedicatedServer) return;
        _sinkTried = true;
        if (HarmonySupport.CreateState()?.SafeForHarmonyPatches != true)
        {
            RuntimeEntryPoint.LogSource?.LogWarning("Combat: melee damage factors are not applied: Harmony patching is unavailable.");
            return;
        }
        try
        {
            var target = AccessTools.Method(typeof(weaponInfo), nameof(weaponInfo.GetMeleeImpactData), new[] { typeof(UnityEngine.Component) })
                ?? throw new MissingMethodException(nameof(weaponInfo), nameof(weaponInfo.GetMeleeImpactData));
            new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-combat-math")
                .Patch(target, postfix: new HarmonyMethod(typeof(CombatMath), nameof(AfterMeleeImpactData)));
        }
        catch (Exception error)
        {
            RuntimeEntryPoint.LogSource?.LogWarning("Combat: melee damage factors are not applied: " + error.Message);
        }
    }

    private static void AfterMeleeImpactData(weaponInfo __instance, MeleeImpactData __result)
    {
        if (__result is null || __instance is null || __instance.remotePlayer || _melee.Length == 0) return;
        try
        {
            var original = __result._originalRawDamage;
            if (__result.Pointer == _scaledData && original == _scaledDamage) return;
            GameplayAuthority.TryGetLocalKey(out var attacker);
            var factor = Factor(ModChannel.MeleeDamage, new CombatContext(attacker, __instance._itemID, CombatSide.Attacker));
            _meleeBase = original;
            _meleeBaseFrame = UnityEngine.Time.frameCount;
            if (factor == 1f) return;
            var scaled = original * factor;
            __result._originalRawDamage = scaled;
            __result._remainingRawDamage = __result._remainingRawDamage * factor;
            _scaledData = __result.Pointer;
            _scaledDamage = scaled;
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("combat melee factor", error); }
    }
}
