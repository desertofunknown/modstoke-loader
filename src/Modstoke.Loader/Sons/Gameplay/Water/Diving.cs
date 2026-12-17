// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Modstoke.Loader;
using UnityEngine;

namespace Modstoke.Sons.Gameplay;

/// <summary>How much the diver's body asks of the player, from the world rule <see cref="Breathing.Rule"/>.</summary>
public enum DiverLevel : byte
{
    /// <summary>The rule is vanilla or struggle: no diver's body.</summary>
    None,
    Story,
    Survival,
    Real
}

/// <summary>The numbers of one assist level. Seconds are real seconds at rest; metres are of water.</summary>
public sealed record DiverProfile
{
    public DiverLevel Level { get; init; }
    /// <summary>Seconds a full breath lasts at rest before the oxygen reaches the blackout line at the surface.</summary>
    public float HoldSeconds { get; init; }
    /// <summary>Seconds at rest until the urge to breathe is full; the game's air ring shows it.</summary>
    public float UrgeSeconds { get; init; }
    /// <summary>How many times faster both run while swimming flat out.</summary>
    public float Effort { get; init; }
    /// <summary>Seconds for the urge to halve once breathing again (the oxygen comes back twice as fast).</summary>
    public float RecoveryHalfLife { get; init; }
    /// <summary>Oxygen runs out in the brain, with depth and its lag, and the diver blacks out; else the struggle starts
    /// when the oxygen is gone.</summary>
    public bool Blackout { get; init; }
    /// <summary>Scales cold shock and limb cooling; 0 for none.</summary>
    public float Cold { get; init; }
    /// <summary>How much of the swimming speed numb limbs lose at the most.</summary>
    public float SwimLoss { get; init; }
    /// <summary>How fast a body model cools the core in water, against Modstoke Survival's own pace (1).</summary>
    public float CoreRate { get; init; } = 1f;
    /// <summary>Descents squeeze the ears; off, they never hurt.</summary>
    public bool Ears { get; init; }
    /// <summary>The ears clear on their own.</summary>
    public bool AutoEqualize { get; init; }
    /// <summary>Metres past the last clear where the tubes lock and clearing fails until the diver rises.</summary>
    public float EarLock { get; init; }
    /// <summary>Metres past the last clear where damage builds.</summary>
    public float EarDamage { get; init; }
    /// <summary>Metres past the last clear where the drum bursts.</summary>
    public float EarRupture { get; init; }
    /// <summary>Health a burst drum takes.</summary>
    public float RuptureDamage { get; init; }
    /// <summary>Game days a burst drum takes to heal.</summary>
    public float HealDays { get; init; }
    /// <summary>Seconds of struggle (unconscious, after a blackout) before the drowning death.</summary>
    public float StruggleSeconds { get; init; }
    public float StruggleDamage { get; init; }
    /// <summary>The share of a full breath a rescue gives.</summary>
    public float RescueAir { get; init; } = 0.25f;
    /// <summary>Among the profiles mods define for a level, the highest is used.</summary>
    public int Priority { get; init; }

    /// <summary>Long breaths, a quick recovery, ears that clear themselves, mild cold.</summary>
    public static DiverProfile Story { get; } = new()
    {
        Level = DiverLevel.Story, HoldSeconds = 120f, UrgeSeconds = 90f, Effort = 1.5f, RecoveryHalfLife = 1.5f, Cold = 0.5f, SwimLoss = 0.3f,
        AutoEqualize = true, EarLock = 3f, EarDamage = 4f, EarRupture = 6f, HealDays = 1f, StruggleSeconds = 12f, StruggleDamage = 3f
    };

    /// <summary>An untrained diver's breath, cold and ears, with the struggle when the oxygen is gone.</summary>
    public static DiverProfile Survival { get; } = new()
    {
        Level = DiverLevel.Survival, HoldSeconds = 90f, UrgeSeconds = 60f, Effort = 2f, RecoveryHalfLife = 5f, Cold = 1f, SwimLoss = 0.55f,
        Ears = true, EarLock = 3f, EarDamage = 3.5f, EarRupture = 6f, RuptureDamage = 10f, HealDays = 2f, StruggleSeconds = 8f,
        StruggleDamage = 5f
    };

    /// <summary>Real numbers: the urge at the untrained breaking point, oxygen to the blackout line, the ascent blackout, and
    /// a core that reaches hypothermia at the survival charts' times.</summary>
    public static DiverProfile Real { get; } = new()
    {
        Level = DiverLevel.Real, HoldSeconds = 150f, UrgeSeconds = 55f, Effort = 2.5f, RecoveryHalfLife = 8f, Blackout = true, Cold = 1f,
        SwimLoss = 0.7f, CoreRate = 0.35f, Ears = true, EarLock = 1.5f, EarDamage = 2f, EarRupture = 3.5f, RuptureDamage = 15f, HealDays = 7f,
        StruggleSeconds = 15f, StruggleDamage = 3f
    };

    internal static DiverProfile For(DiverLevel level) => level switch
    {
        DiverLevel.Story => Story,
        DiverLevel.Real => Real,
        _ => Survival
    };
}

/// <summary>Neoprene a mod's items are made of (definition kind <c>water.suit</c>): a wetsuit, hood, gloves or boots.</summary>
public sealed record DiverSuit(IReadOnlyList<int> Items, float Millimetres);

/// <summary>A diver's body as the model last stepped it.</summary>
/// <param name="Urge">The urge to breathe, 0 to 1: what the game's air ring shows.</param>
/// <param name="Oxygen">The share left of a full breath's oxygen above the blackout line at the surface.</param>
/// <param name="Brain">The brain's oxygen in mmHg: about 105 after a full breath, a blackout under 30.</param>
/// <param name="Hypoxia">How far low oxygen shows, 0 to 1.</param>
/// <param name="Squeeze">Metres descended since the ears last cleared.</param>
/// <param name="Water">The water's temperature in °C; NaN out of it.</param>
/// <param name="SwimScale">The share of swimming speed cold limbs leave.</param>
public readonly record struct DiverState(float Urge, float Oxygen, float Brain, float Hypoxia, float Squeeze, float Pain, float Hurt,
    bool Ruptured, float Water, float Shock, float Chill, float SwimScale, float Effort, bool Blackout);

/// <summary>The diver's body: the urge to breathe and the oxygen behind it, cold water and the ears.</summary>
/// <remarks>
/// Game thread only. On while the world rule <see cref="Breathing.Rule"/> is story, survival or real; the breathing model
/// then shows the urge on the game's air ring and starts the struggle from the oxygen. A server steps the same body on its
/// breathing clock for each joined Modstoke player and owns what hurts: the struggle, the blackout and the ears' damage.
/// Water temperatures are those of northwest Vancouver Island by season and depth. Without Modstoke Survival the cold is
/// cold shock and numb limbs only; Survival's body heat adds the core cooling (<see cref="TryReadWaterTemperature"/>).
/// </remarks>
public static partial class Diving
{
    /// <summary>The definition kind mods tune a level in (<c>defs</c>, schema 1).</summary>
    public const string Kind = "water.diver";
    /// <summary>The definition kind for neoprene items (<c>defs</c>, schema 1).</summary>
    public const string SuitKind = "water.suit";

    // Monthly sea surface means at Kains Island, the mouth of Quatsino Sound (2001-2020), averaged by season: spring, summer,
    // fall, winter. Under 5 m the summer water cools towards the 8 to 10 °C of the column below, and winter mixes it to one
    // temperature. Lakes are Great Central Lake's surface (82 m up) over its 4 °C deep water, 0.5 °C colder for each 100 m
    // higher; creeks run with snowmelt; cave water stays near the island's yearly mean.
    private static readonly float[] SeaSurface = { 9.3f, 13.2f, 11.6f, 8.1f };
    private static readonly float[] LakeSurface = { 7.9f, 19f, 13.3f, 4.5f };
    private static readonly float[] Creek = { 6f, 10f, 8f, 3f };
    private const float SeaDeep = 8.5f, LakeDeep = 4f, CaveWater = 8f, LakeLevel = 82f;
    private static readonly string[] Seasons = { "spring", "summer", "fall", "winter" };

    private static DiverLevel _level;
    private static DiverProfile _profile = DiverProfile.Survival;
    private static readonly Dictionary<int, float> Suits = new();
    private static IWorldState<DiverWorld> _world;
    private static bool _checkWorld = true;
    private static float _testWater = float.NaN, _nextSeason;
    private static int _testSeason = -1, _season = 1;
    private static double _clockHours = double.NaN;
    private static float _clockAt;

    // Marks a world that knew the diver's levels, so one saved before them keeps its breathing.
    internal sealed class DiverWorld
    {
        public int Since = 1;
    }

    /// <summary>The level in force; None under the vanilla and struggle rules.</summary>
    public static DiverLevel Level => _level;

    public static bool On => _level != DiverLevel.None;

    /// <summary>The numbers in force: the highest-priority profile mods define for the level, else the built-in one.</summary>
    public static DiverProfile Profile => _profile;

    /// <summary>This machine's player's body; false while the level is None or there is no player.</summary>
    public static bool TryReadLocal(out DiverState state)
    {
        state = Local.State(_profile);
        return On && _stepped;
    }

    /// <summary>A player's body on the authority: its own player's, or a joined player's on the server's clock.</summary>
    public static bool TryRead(PlayerKey player, out DiverState state)
    {
        if (GameplayAuthority.TryGetLocalKey(out var local) && local == player) return TryReadLocal(out state);
        state = default;
        if (!On || !Breathing.TryReadDiver(player, out var body)) return false;
        state = body.State(_profile);
        return true;
    }

    /// <summary>The water's temperature in °C at a reading: by kind of water, season and depth; NaN out of the water or in lava.</summary>
    public static float WaterTemperature(in WaterReading water)
    {
        if (!water.InWater && !water.HeadUnder || water.Body == WaterBody.Lava) return float.NaN;
        if (float.IsFinite(_testWater)) return _testWater;
        var season = Season();
        var depth = float.IsFinite(water.Depth) ? Math.Max(0f, water.Depth) : 0f;
        switch (water.Body)
        {
            case WaterBody.Ocean:
            {
                var top = SeaSurface[season];
                return top - (top - Math.Min(top, SeaDeep)) * DiverBody.Unit((depth - 5f) / 25f);
            }
            case WaterBody.River:
                return Creek[season];
            case WaterBody.Cave:
                return CaveWater;
            default:
            {
                var height = float.IsFinite(water.SurfaceHeight) ? water.SurfaceHeight - PlayerWater.SeaLevel : LakeLevel;
                var top = Math.Max(0.5f, LakeSurface[season] - 0.005f * Math.Max(0f, height - LakeLevel));
                return top - (top - Math.Min(top, LakeDeep)) * DiverBody.Unit((depth - 3f) / 12f);
            }
        }
    }

    /// <summary>The temperature of the water a player is in, on the authority; false out of the water.</summary>
    /// <remarks>Modstoke Survival's body heat cools the core by it.</remarks>
    public static bool TryReadWaterTemperature(PlayerKey player, out float celsius)
    {
        celsius = float.NaN;
        if (!PlayerWater.TryRead(player, out var water)) return false;
        celsius = WaterTemperature(water);
        return float.IsFinite(celsius);
    }

    /// <summary>Neoprene millimetres in what is worn: the thickest suit item, as layers of one suit don't add up.</summary>
    public static float SuitMillimetres(IReadOnlyList<int> worn)
    {
        var most = 0f;
        if (worn == null) return most;
        for (var i = 0; i < worn.Count; i++)
            if (Suits.TryGetValue(worn[i], out var mm) && mm > most) most = mm;
        return most;
    }

    /// <summary>Clears this machine's player's ears, as the equalize keybind does. On a joined player's machine the server's
    /// clock decides; the answer here is the player's own game's.</summary>
    public static EqualizeResult Equalize() => TryEqualizeLocal(Time.unscaledTime);

    internal static void Install()
    {
        Definitions.TryRegisterKind<DiverProfile>(Kind, 1, TryParse, networked: true);
        Definitions.TryRegisterKind<DiverSuit>(SuitKind, 1, TryParseSuit, networked: true);
        InstallGear();
        Definitions.Reloaded += _ => Refresh();
        _world = GameplayStore.RegisterWorld<DiverWorld>(GameplayNet.LoaderModule, "water.diver", 1, null, null);
        _world.Loaded += () => _checkWorld = true;
        GameClock.Jumped += _ => _clockHours = double.NaN;
        // A first dive would otherwise compile the body, its feel and the pad, sound and shake calls in its own frame.
        Warmup.PrepareSoon(typeof(Diving), typeof(DiverBody), typeof(Haptics), typeof(GameSounds), typeof(Combat.CameraShakes), typeof(HudStatus));
        ServerHosting.RegisterCommand("water.diver", "water.diver [status | equalize | water <°C>|auto | season spring|summer|fall|winter|auto "
            + "| set urge|oxygen|chill|hurt <value> | trace on|off]: the diver's body of this machine's player (and joined players' on the "
            + "authority), clear the ears, try a water temperature or season (authority, logged), set a body value for a test (single "
            + "player or host, logged), or log the body each second.", Command);
        Refresh();
    }

    // From the breathing rule, read once a second and on each change.
    internal static void SetLevel(string rule)
    {
        var level = rule switch { "story" => DiverLevel.Story, "survival" => DiverLevel.Survival, "real" => DiverLevel.Real, _ => DiverLevel.None };
        if (level == _level) return;
        _level = level;
        RuntimeEntryPoint.LogSource?.LogInfo("Diving: the diver's body is " + (On ? level.ToString().ToLowerInvariant() : "off") + ".");
        Refresh();
    }

    // The struggle's numbers under a level.
    internal static BreathingProfile Breath(DiverProfile p) => new()
    {
        StruggleSeconds = p.StruggleSeconds, StruggleDamage = p.StruggleDamage, RescueAir = p.RescueAir, Priority = p.Priority
    };

    internal static void Reset()
    {
        ResetLocal();
        ResetGear();
        _checkWorld = true;
        _testWater = float.NaN;
        _testSeason = -1;
        _season = 1;
        _nextSeason = 0f;
        _clockHours = double.NaN;
    }

    // A world saved before the diver's levels keeps its breathing: the new presets' values aren't its owner's choice. Run
    // once a world's records are open (within a second, when the rules are read too); only a value that came from the
    // preset is pinned, never one a server's config names.
    internal static void CheckWorld()
    {
        if (!_checkWorld || !GameplayAuthority.IsAuthority || !_world.IsReady) return;
        _checkWorld = false;
        if (_world.TryRead(out var marked) && marked != null) return;
        var fromSave = WorldRecords.LoadedFromSave;
        var value = WorldRules.Get(Breathing.Rule);
        var fromPreset = value == WorldRules.ValueFor(Breathing.Rule, WorldRules.BasePreset);
        var named = GameplayAuthority.IsDedicated && RuntimePreferences.ReadSettings("rules." + Breathing.Rule).Count > 0;
        if (fromSave && fromPreset && !named && value is "story" or "survival" or "real")
        {
            var result = WorldRules.TrySet(Breathing.Rule, "vanilla", new RuleActor(RuleActorKind.System, default, "Modstoke"));
            RuntimeEntryPoint.LogSource?.LogInfo("Diving: this world was saved before the diver's levels, so its breathing stays vanilla ("
                + result.Status + ").");
        }
        else
            RuntimeEntryPoint.LogSource?.LogInfo("Diving: " + (fromSave ? "a world saved before the diver's levels" : "a new world") + " keeps "
                + Breathing.Rule + " " + value + (named ? " (the server's config names it)" : fromPreset ? "" : " (its owner's choice)") + ".");
        _world.Write(new DiverWorld());
    }

    internal static IEnumerable<string> Lines()
    {
        var p = _profile;
        yield return "diver: " + (On ? _level.ToString().ToLowerInvariant() : "off") + "; breath " + N(p.HoldSeconds) + " s of oxygen, urge full in "
            + N(p.UrgeSeconds) + " s, x" + N(p.Effort) + " flat out, recovery half-life " + N(p.RecoveryHalfLife) + " s, " + (p.Blackout ? "blackout" : "struggle")
            + " at the end; cold x" + N(p.Cold) + " (swim loss " + N(p.SwimLoss) + ", core x" + N(p.CoreRate) + "); ears " + (p.AutoEqualize ? "clear themselves" : p.Ears
                ? "lock " + N(p.EarLock) + " m, damage " + N(p.EarDamage) + " m, burst " + N(p.EarRupture) + " m" : "off");
        yield return "water: " + (float.IsFinite(_testWater) ? N(_testWater) + " °C (test)" : "by place") + ", season " + Seasons[Season()]
            + (_testSeason >= 0 ? " (test)" : "") + ", " + Suits.Count + " neoprene item(s)" + GameTimeLine();
        yield return GearLine();
        if (TryReadLocal(out var s))
            yield return "local: " + Describe(s) + ", phase " + Breathing.LocalPhase.ToString().ToLowerInvariant() + (_keybind ? ", equalize " + KeyHint() : "");
        foreach (var line in Breathing.DiverLines()) yield return line;
    }

    internal static string Describe(in DiverState s) => "urge " + N(s.Urge) + ", oxygen " + N(s.Oxygen) + " (brain " + N(s.Brain) + " mmHg, hypoxia "
        + N(s.Hypoxia) + "), effort x" + N(s.Effort) + ", ears " + N(s.Squeeze) + " m (pain " + N(s.Pain) + ", hurt " + N(s.Hurt)
        + (s.Ruptured ? ", burst" : "") + "), water " + (float.IsFinite(s.Water) ? N(s.Water) + " °C" : "none") + ", shock " + N(s.Shock)
        + ", chill " + N(s.Chill) + ", swim x" + N(s.SwimScale) + (s.Blackout ? ", BLACKED OUT" : "");

    private static void Refresh()
    {
        Suits.Clear();
        foreach (var suit in Definitions.All<DiverSuit>())
            foreach (var item in suit.Items)
                Suits[item] = Math.Max(Suits.GetValueOrDefault(item), suit.Millimetres);
        RefreshGear();
        _profile = On
            ? Definitions.All<DiverProfile>().Where(p => p.Level == _level).OrderByDescending(p => p.Priority).FirstOrDefault() ?? DiverProfile.For(_level)
            : DiverProfile.Survival;
        Breathing.DiverChanged();
    }

    // The game's season, read every few seconds; summer where it can't be read.
    private static int Season()
    {
        if (_testSeason >= 0) return _testSeason;
        var now = Time.unscaledTime;
        if (now < _nextSeason) return _season;
        _nextSeason = now + 5f;
        try
        {
            var seasons = global::Sons.Atmosphere.SeasonsManager._Instance_k__BackingField;
            var active = seasons is not null && !seasons.WasCollected && seasons ? (int)seasons._activeSeason : -1;
            if (active is >= 0 and <= 3) _season = active;
        }
        catch (Exception) { _nextSeason = now + 60f; }
        return _season;
    }

    // How fast the world's clock runs, measured over this session: Survival's core cooling runs on game hours.
    private static string GameTimeLine()
    {
        if (!GameClock.IsRunning) return "";
        var now = Time.unscaledTime;
        if (double.IsNaN(_clockHours))
        {
            _clockHours = GameClock.GameHours;
            _clockAt = now;
            return "";
        }
        var real = now - _clockAt;
        return real < 10f ? "" : "; the world's clock runs " + N((float)((GameClock.GameHours - _clockHours) * 60.0 / (real / 60f)))
            + " game minutes a real minute";
    }

    private static ServerHostReply Command(ServerHostRequest request)
    {
        var args = request.Arguments.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        if (args.Length == 0 || args[0] == "status") return Reply();
        switch (args[0])
        {
            case "equalize":
                if (!On) return ServerHostReply.Fail("off", "The diver's body is off in this world.");
                return ServerHostReply.Ok(null, "Equalize: " + Equalize().ToString().ToLowerInvariant() + ".");
            case "trace" when args.Length == 2 && args[1] is "on" or "off":
                _trace = args[1] == "on";
                _nextTrace = 0f;
                return ServerHostReply.Ok(null, "Diver trace " + args[1] + ".");
            case "water" when args.Length == 2:
                if (!GameplayAuthority.IsAuthority) return ServerHostReply.Fail("not-authority", "water.diver water works in single player or on the server.");
                if (args[1] == "auto") _testWater = float.NaN;
                else if (float.TryParse(args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var celsius) && celsius is >= -2f and <= 40f) _testWater = celsius;
                else return ServerHostReply.Fail("invalid-arguments", "water.diver water <-2 to 40 °C>|auto");
                RuntimeEntryPoint.LogSource?.LogInfo("Diving: the console set the water to " + args[1] + ".");
                return Reply();
            case "season" when args.Length == 2:
                if (!GameplayAuthority.IsAuthority) return ServerHostReply.Fail("not-authority", "water.diver season works in single player or on the server.");
                var season = Array.IndexOf(Seasons, args[1]);
                if (season < 0 && args[1] != "auto") return ServerHostReply.Fail("invalid-arguments", "water.diver season spring|summer|fall|winter|auto");
                _testSeason = season;
                RuntimeEntryPoint.LogSource?.LogInfo("Diving: the console set the season to " + args[1] + ".");
                return Reply();
            case "set" when args.Length == 3:
                if (!GameplayAuthority.IsAuthority || !GameplayAuthority.TryGetLocalKey(out _))
                    return ServerHostReply.Fail("not-authority", "water.diver set works for the single player or the host's own player.");
                if (!float.TryParse(args[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !float.IsFinite(value))
                    return ServerHostReply.Fail("invalid-arguments", "'" + args[2] + "' isn't a number.");
                switch (args[1])
                {
                    case "urge": Local.Urge = DiverBody.Unit(value); break;
                    case "oxygen":
                        Local.Oxygen = Math.Clamp(value, DiverBody.LowestOxygen, 1f);
                        Local.Brain = Local.LungPressure;
                        break;
                    case "chill": Local.Chill = DiverBody.Unit(value); break;
                    case "hurt": Local.Hurt = DiverBody.Unit(value); break;
                    default: return ServerHostReply.Fail("invalid-arguments", "water.diver set urge|oxygen|chill|hurt <value>");
                }
                RuntimeEntryPoint.LogSource?.LogInfo("Diving: the console set the local " + args[1] + " to " + args[2] + ".");
                return Reply();
        }
        return ServerHostReply.Fail("invalid-arguments", "water.diver [status | equalize | water <°C>|auto | season <name>|auto | set <what> <value> | trace on|off]");
    }

    private static ServerHostReply Reply() => ServerHostReply.Ok(null, string.Join("\n", Lines()));

    private static bool TryParse(DefId id, JsonElement json, out DiverProfile profile, out string error)
    {
        profile = null;
        string problem = null;
        if (!json.TryGetProperty("level", out var named) || named.ValueKind != JsonValueKind.String
            || !Enum.TryParse<DiverLevel>(named.GetString(), true, out var level) || level == DiverLevel.None)
        {
            error = "\"level\" is story, survival or real";
            return false;
        }
        var d = DiverProfile.For(level);
        float Read(string name, float fallback, float least, float most)
        {
            if (!json.TryGetProperty(name, out var value)) return fallback;
            if (value.TryGetSingle(out var number) && float.IsFinite(number) && number >= least && number <= most) return number;
            problem ??= "\"" + name + "\" runs from " + least.ToString(CultureInfo.InvariantCulture) + " to " + most.ToString(CultureInfo.InvariantCulture);
            return fallback;
        }
        bool Flag(string name, bool fallback)
        {
            if (!json.TryGetProperty(name, out var value)) return fallback;
            if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) return value.GetBoolean();
            problem ??= "\"" + name + "\" is true or false";
            return fallback;
        }
        var read = new DiverProfile
        {
            Level = level,
            HoldSeconds = Read("holdSeconds", d.HoldSeconds, 5f, 900f),
            UrgeSeconds = Read("urgeSeconds", d.UrgeSeconds, 5f, 900f),
            Effort = Read("effort", d.Effort, 1f, 5f),
            RecoveryHalfLife = Read("recoveryHalfLife", d.RecoveryHalfLife, 0.2f, 60f),
            Blackout = Flag("blackout", d.Blackout),
            Cold = Read("cold", d.Cold, 0f, 4f),
            SwimLoss = Read("swimLoss", d.SwimLoss, 0f, 0.9f),
            CoreRate = Read("coreRate", d.CoreRate, 0f, 4f),
            Ears = Flag("ears", d.Ears),
            AutoEqualize = Flag("autoEqualize", d.AutoEqualize),
            EarLock = Read("earLock", d.EarLock, 0.5f, 30f),
            EarDamage = Read("earDamage", d.EarDamage, 0.5f, 30f),
            EarRupture = Read("earRupture", d.EarRupture, 0.5f, 50f),
            RuptureDamage = Read("ruptureDamage", d.RuptureDamage, 0f, 100f),
            HealDays = Read("healDays", d.HealDays, 0f, 60f),
            StruggleSeconds = Read("struggleSeconds", d.StruggleSeconds, 0f, 120f),
            StruggleDamage = Read("struggleDamage", d.StruggleDamage, 0f, 1000f),
            RescueAir = Read("rescueAir", d.RescueAir, 0f, 1f),
            Priority = json.TryGetProperty("priority", out var priority) && priority.TryGetInt32(out var rank) ? rank : 0
        };
        error = problem;
        if (error != null) return false;
        profile = read;
        return true;
    }

    private static bool TryParseSuit(DefId id, JsonElement json, out DiverSuit suit, out string error)
    {
        suit = null;
        var items = new List<int>();
        if (json.TryGetProperty("items", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var item in list.EnumerateArray())
                if (item.TryGetInt32(out var number) && number > 0) items.Add(number);
        if (items.Count == 0)
        {
            error = "it needs \"items\", the item ids made of neoprene";
            return false;
        }
        if (!json.TryGetProperty("millimetres", out var mm) || !mm.TryGetSingle(out var thickness) || !(thickness is > 0f and <= 15f))
        {
            error = "\"millimetres\" runs above 0 up to 15";
            return false;
        }
        error = null;
        suit = new DiverSuit(items.ToArray(), thickness);
        return true;
    }

    private static string N(float value) => value.ToString("0.##", CultureInfo.InvariantCulture);
}
