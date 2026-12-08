// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using Modstoke.Loader;
using Modstoke.Sons.Npc;
using global::Sons.Ai.Vail.StimuliTypes;

namespace Modstoke.Sons.Gameplay;

/// <summary>What the authority does with a stealth report a remote player's game could not have produced.</summary>
public enum ConcealmentMode : byte
{
    /// <summary>Log and report it, and leave it to the AI as the game would.</summary>
    EvidenceOnly,
    /// <summary>Give the AI the nearest honest value instead, and log and report it.</summary>
    Clamp
}

/// <summary>What a remote player reported that their game can't produce.</summary>
[Flags]
public enum ConcealmentFault : byte
{
    None = 0,
    /// <summary>A visibility below the lowest the game's formula gives for their pose and armour.</summary>
    Visibility = 1,
    /// <summary>The Invisible flag, which only the debug console with cheats on or a server grant may set.</summary>
    Invisible = 2,
    /// <summary>No Alive flag while the server sees them alive: the AI ignores a player without it.</summary>
    NotAlive = 4
}

/// <summary>Impossible reports from one player: the first, then a summary at most once a minute while they continue.</summary>
/// <param name="Reported">The lowest visibility reported in this span, or NaN when only flags were impossible.</param>
/// <param name="Count">Impossible reports in this span.</param>
/// <param name="Seconds">How long the span ran, 0 for the first report.</param>
public readonly record struct ConcealmentReport(PlayerKey Player, ConcealmentFault Faults, float Reported, float Floor, bool Clamped,
    int Count, float Seconds);

/// <summary>One remote player's stealth reports as the authority last judged them.</summary>
/// <param name="Reported">What the player's game reported (its replicated VisibilityRangeMult).</param>
/// <param name="Applied">What the AI reads now.</param>
/// <param name="Floor">The lowest visibility their game could report in the pose and armour they have.</param>
/// <param name="Camouflage">Their stealth as the game rates it, 0 to 1: their armour's (leaf and deer hide pieces) plus any
/// StealthRating the server's effects grant them, such as a perk.</param>
/// <param name="Flags">The stimuli flags their game reported (PlayerStimuli.Flags).</param>
public readonly record struct ConcealmentReading(PlayerKey Player, float Reported, float Applied, float Floor, float Camouflage, bool Crouched,
    bool Lit, int Flags, long Impossible, long Clamped);

/// <summary>Keeps a joined player's game from making them harder to see than the game itself allows.</summary>
/// <remarks>
/// <para>The game lets each player's own machine compute how far NPCs see them (crouch, camouflage, trees, bushes,
/// light) and sends that number and its stimuli flags to the host, whose AI uses them as they are. A changed client can
/// report a visibility of 0, or set the Invisible flag, or drop the Alive flag, and walk past a village. On the
/// authority, each remote player's visibility is checked against the lowest value the game's own formula gives in the
/// pose they claim with the armour they wear and the StealthRating their effects add to it, assuming the best tree and
/// bush cover and no light, less anything the server granted them (<see cref="Grant"/>). Invisible is impossible without
/// cheats or a grant, and a missing Alive
/// flag while the server sees the player alive is impossible once it has lasted longer than a death takes to cross.</para>
/// <para>In <see cref="ConcealmentMode.Clamp"/>, the default, the AI gets the nearest honest value instead, the moment
/// the report arrives; in <see cref="ConcealmentMode.EvidenceOnly"/> it is only logged and reported. Either way nothing
/// is held against the player: no strike, no kick, only a log line and <see cref="Reported"/> for an admin to read.
/// Honest players, vanilla ones included, never report anything impossible. The single player and a listen host's own
/// player are computed on the authority and never checked. With the world's cheats on, the debug console may make a
/// player invisible, so neither visibility nor Invisible is impossible then. Game thread.</para>
/// </remarks>
public static partial class PlayerConcealment
{
    // A joining player's replicated state reads 0 until their game first writes it, and a death and its flag cross in
    // flight, so reports in the first seconds after a player appears, and a missing Alive flag shorter than AliveSeconds,
    // are never counted as evidence.
    private const float LogSeconds = 60f, CheatsSeconds = 1f, JoinSeconds = 5f, AliveSeconds = 2f;
    // The only armour with stealth in the game's data: +0.1 and +0.05 per piece worn.
    private const int LeafArmour = 473, DeerHideArmour = 519;
    private static readonly Dictionary<PlayerKey, Watch> Watches = new();
    private static readonly List<PlayerKey> Left = new();
    private static readonly Dictionary<PlayerKey, List<Granted>> Grants = new();
    private static ConcealmentMode _mode = ConcealmentMode.Clamp;
    private static long _impossible, _clamps;
    private static bool _hooked, _cheats;
    private static float _cheatsReadAt = float.NegativeInfinity;

    private sealed class Watch
    {
        // Rating: the StealthRating the player's effects grant, which their game adds to the armour's before the camo clamp.
        internal float Reported = float.NaN, Applied, Floor, Lowest = float.PositiveInfinity, Camouflage = 1f, CamouflageUntil, Rating,
            CrouchedUntil, LoggedAt = float.NegativeInfinity, Seen, NotAliveSince = float.NaN, UnconfirmedSince = float.NaN,
            UnconfirmedAt = float.NegativeInfinity;
        internal int Flags = -1, Unlogged;
        internal bool Crouched, Lit, RaisedAlive, CountedNotAlive;
        internal ConcealmentFault Faults;
        internal long Impossible, Clamped;
    }

    private sealed class Granted(PlayerKey player, float amount, string source) : IDisposable
    {
        internal readonly float Amount = amount;
        internal readonly string Source = source;

        public void Dispose()
        {
            if (Grants.TryGetValue(player, out var list) && list.Remove(this) && list.Count == 0) Grants.Remove(player);
        }
    }

    /// <summary>What to do with an impossible report (authority). Set from the host's world rule; Clamp by default.</summary>
    public static ConcealmentMode Mode
    {
        get => _mode;
        set
        {
            if (_mode == value) return;
            _mode = value;
            RuntimeEntryPoint.LogSource?.LogInfo("Concealment: impossible stealth reports are now " + (value == ConcealmentMode.Clamp
                ? "clamped and logged." : "logged only."));
        }
    }

    /// <summary>
    /// How far NPCs see the local player now, as a multiple of their normal sight range: the game's own number, lower
    /// when crouched in cover and in the dark, higher in the open and with a light. 1 where there is no local player.
    /// </summary>
    public static float LocalVisibility
    {
        get
        {
            if (GameplayAuthority.IsDedicated) return 1f;
            var stimuli = TheForest.Utils.LocalPlayer.PlayerStimuli;
            return stimuli is null || stimuli.WasCollected || !stimuli ? 1f : stimuli._visibleRangeMultiplier;
        }
    }

    /// <summary>Impossible reports judged since the game started.</summary>
    public static long Impossible => _impossible;

    /// <summary>Impossible reports the AI was given an honest value for instead.</summary>
    public static long Clamps => _clamps;

    /// <summary>A player reported something their game couldn't produce (authority). Evidence only: never a strike.</summary>
    public static event Action<ConcealmentReport> Reported;

    /// <summary>
    /// Lets a player be harder to see than the game's formula allows, by <paramref name="concealment"/> off their lowest
    /// visibility (1 or more also allows the Invisible flag), until the handle is disposed. For server-side perks and
    /// admin tools.
    /// </summary>
    /// <exception cref="ArgumentException">An invalid player, a concealment that isn't a positive number, or no source.</exception>
    public static IDisposable Grant(PlayerKey player, float concealment, string sourceId)
    {
        if (!player.IsValid || !float.IsFinite(concealment) || concealment <= 0 || string.IsNullOrWhiteSpace(sourceId))
            throw new ArgumentException("A grant needs a player, a positive concealment and a source id.");
        if (!Grants.TryGetValue(player, out var list)) Grants[player] = list = new List<Granted>();
        var grant = new Granted(player, concealment, sourceId);
        list.Add(grant);
        return grant;
    }

    /// <summary>A remote player's reports as last judged (authority); false for a player not judged yet.</summary>
    public static bool TryRead(PlayerKey player, out ConcealmentReading reading)
    {
        reading = default;
        if (!Watches.TryGetValue(player, out var watch)) return false;
        reading = new ConcealmentReading(player, watch.Reported, watch.Applied, watch.Floor, watch.Camouflage, watch.Crouched, watch.Lit,
            watch.Flags, watch.Impossible, watch.Clamped);
        return true;
    }

    internal static IEnumerable<string> Grantees()
    {
        foreach (var (player, list) in Grants)
            foreach (var grant in list)
                yield return player + " +" + grant.Amount.ToString("0.00", CultureInfo.InvariantCulture) + " (" + grant.Source + ")";
        // C15: what effects' StealthRating takes off the floor, with it and without it.
        foreach (var (player, watch) in Watches)
        {
            if (watch.Rating == 0) continue;
            var without = Math.Clamp(watch.Camouflage - watch.Rating, 0f, 1f);
            yield return player + " stealth from effects " + watch.Rating.ToString("+0.00;-0.00", CultureInfo.InvariantCulture) + ": floor "
                + F(Floor(player, true, watch.Camouflage)) + " crouched (" + F(Floor(player, true, without)) + " without), "
                + F(Floor(player, false, watch.Camouflage)) + " standing (" + F(Floor(player, false, without)) + " without)";
        }
    }

    internal static void Install(HarmonyLib.Harmony harmony, Action<string> warning)
    {
        try
        {
            var visibility = AccessTools.Method(typeof(BoltPlayerSetup), nameof(BoltPlayerSetup.OnVisibilityRangeMultChanged), Type.EmptyTypes)
                ?? throw new MissingMethodException(nameof(BoltPlayerSetup), nameof(BoltPlayerSetup.OnVisibilityRangeMultChanged));
            var flags = AccessTools.Method(typeof(BoltPlayerSetup), nameof(BoltPlayerSetup.OnStimuliFlagsChanged), Type.EmptyTypes)
                ?? throw new MissingMethodException(nameof(BoltPlayerSetup), nameof(BoltPlayerSetup.OnStimuliFlagsChanged));
            harmony.Patch(visibility, postfix: new HarmonyMethod(typeof(PlayerConcealment), nameof(AfterVisibilityChanged))
                { priority = HarmonyLib.Priority.Last });
            harmony.Patch(flags, postfix: new HarmonyMethod(typeof(PlayerConcealment), nameof(AfterFlagsChanged))
                { priority = HarmonyLib.Priority.Last });
            _hooked = true;
        }
        catch (Exception error)
        {
            // The sweep still judges the latest reports five times a second.
            warning?.Invoke("Concealment checks run on the sweep only: " + error.Message);
        }
    }

    // Five times a second on a server: every remote player, whatever arrived since.
    internal static void Sweep(float now)
    {
        if (now - _cheatsReadAt >= CheatsSeconds)
        {
            _cheatsReadAt = now;
            _cheats = WorldRules.IsOn("game.cheats");
        }
        foreach (var player in AiPlayers.All)
        {
            if (player.IsLocal || !Live(player.State, player.Stimuli)) continue;
            var watch = WatchOf(player.Key, player.State, now);
            watch.Rating = EffectStealth(player.Key);
            HoldCamouflage(watch, Stealth(watch, player.State), now);
            JudgeFlags(player.Key, watch, player.State, player.Stimuli, now, false);
            JudgeVisibility(player.Key, watch, player.State, player.Stimuli, now, false);
            if (watch.Unlogged > 0 && now - watch.LoggedAt >= LogSeconds) Log(player.Key, watch, now);
        }
        // A player who left starts afresh when they rejoin, join grace included; what they did is logged first.
        Left.Clear();
        foreach (var key in Watches.Keys)
            if (AiPlayers.All.TrueForAll(player => player.Key != key)) Left.Add(key);
        foreach (var key in Left)
        {
            if (Watches[key].Unlogged > 0) Log(key, Watches[key], now);
            Watches.Remove(key);
        }
    }

    internal static void Reset()
    {
        var now = UnityEngine.Time.unscaledTime;
        foreach (var (key, watch) in Watches)
            if (watch.Unlogged > 0) Log(key, watch, now);
        Watches.Clear();
        _cheatsReadAt = float.NegativeInfinity;
    }

    // Native just copied the report into the proxy's stimuli; judge it before any NPC reads it.
    private static void AfterVisibilityChanged(BoltPlayerSetup __instance) => Arrived(__instance, false);

    private static void AfterFlagsChanged(BoltPlayerSetup __instance) => Arrived(__instance, true);

    private static void Arrived(BoltPlayerSetup setup, bool flags)
    {
        if (!BoltNetwork.isRunning || !BoltNetwork.isServer || setup is null || setup.WasCollected) return;
        try
        {
            using var _ = AiTelemetry.Measure(AiScope.Hooks);
            var player = AiPlayers.FindBySetup(setup.Pointer);
            PlayerKey key;
            IPlayerState state;
            PlayerStimuli stimuli;
            if (player != null)
            {
                if (player.IsLocal) return;
                (key, state, stimuli) = (player.Key, player.State, player.Stimuli);
            }
            else
            {
                // Joined since the last roster pass: judged without grants until it is in the roster.
                var entity = setup.entity;
                if (entity is null || entity.WasCollected || entity.isOwner || entity.source == null) return;
                if (!global::Sons.Multiplayer.GameServerManager.GetRegisteredClient(entity.source, out var steam) || steam.m_SteamID == 0) return;
                (key, state, stimuli) = (new PlayerKey(steam.m_SteamID), entity.GetState<IPlayerState>(), setup._playerStimuli);
            }
            if (!Live(state, stimuli)) return;
            var now = UnityEngine.Time.unscaledTime;
            var watch = WatchOf(key, state, now);
            if (flags) JudgeFlags(key, watch, state, stimuli, now, true);
            else JudgeVisibility(key, watch, state, stimuli, now, true);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("concealment", error); }
    }

    private static void JudgeVisibility(PlayerKey key, Watch watch, IPlayerState state, PlayerStimuli stimuli, float now, bool arrived)
    {
        var reported = state.VisibilityRangeMult;
        watch.Crouched = ((PlayerStimuli.Flags)state.StimuliFlags & PlayerStimuli.Flags.Crouched) != 0;
        watch.Lit = state.RightHandItemIsLit;
        // The flag drops the moment a player stands, while the number they report climbs back over a second or two.
        if (watch.Crouched) watch.CrouchedUntil = now + Bounds.RiseSeconds;
        var floor = watch.Floor = Floor(key, now < watch.CrouchedUntil, watch.Camouflage);
        // Bolt sends the number at a reduced precision, so only a report clearly under the floor is impossible; the AI
        // then gets the floor itself, the stealthiest an honest player can be there. A non-number reads as the open.
        var impossible = !float.IsFinite(reported) || reported < floor - Bounds.Tolerance;
        var fresh = arrived || !reported.Equals(watch.Reported);
        watch.Reported = reported;
        var applied = impossible && _mode == ConcealmentMode.Clamp ? float.IsFinite(reported) ? floor : 1f : reported;
        if (!stimuli._visibleRangeMultiplier.Equals(applied)) stimuli._visibleRangeMultiplier = applied;
        watch.Applied = applied;
        // A report that doesn't change isn't new evidence; one from a player still joining, dying or dead is none.
        if (impossible && fresh && Settled(watch, now) && state.Dying == 0)
            Evidence(key, watch, ConcealmentFault.Visibility, reported, now);
    }

    // Only the bits this check owns are touched on the proxy: the server writes others there itself (a skunk's smell).
    private static void JudgeFlags(PlayerKey key, Watch watch, IPlayerState state, PlayerStimuli stimuli, float now, bool arrived)
    {
        var reported = (PlayerStimuli.Flags)state.StimuliFlags;
        var fresh = arrived || (int)reported != watch.Flags;
        watch.Flags = (int)reported;
        if ((reported & PlayerStimuli.Flags.Crouched) != 0) watch.CrouchedUntil = now + Bounds.RiseSeconds;
        var applied = stimuli._stimuliFlags;
        var clamp = _mode == ConcealmentMode.Clamp;
        // The game's own life state as this server holds it: dying or dead players legitimately lose Alive.
        var alive = state.Dying == 0;

        var invisible = (reported & PlayerStimuli.Flags.Invisible) != 0;
        var invisibleImpossible = invisible && !_cheats && GrantedTo(key) < 1f;
        if (invisibleImpossible && clamp) applied &= ~PlayerStimuli.Flags.Invisible;
        else if (invisible) applied |= PlayerStimuli.Flags.Invisible;
        if (invisibleImpossible && fresh && Settled(watch, now)) Evidence(key, watch, ConcealmentFault.Invisible, float.NaN, now);

        var notAlive = (reported & PlayerStimuli.Flags.Alive) == 0 && alive && Settled(watch, now);
        if (!notAlive) watch.NotAliveSince = float.NaN;
        else if (float.IsNaN(watch.NotAliveSince)) watch.NotAliveSince = now;
        var aliveImpossible = notAlive && now - watch.NotAliveSince >= AliveSeconds;
        if (aliveImpossible && clamp)
        {
            applied |= PlayerStimuli.Flags.Alive;
            watch.RaisedAlive = true;
        }
        else if (watch.RaisedAlive)
        {
            // Dead after all, or evidence only now: the flag is the game's again.
            if ((reported & PlayerStimuli.Flags.Alive) == 0) applied &= ~PlayerStimuli.Flags.Alive;
            watch.RaisedAlive = false;
        }
        if (!aliveImpossible) watch.CountedNotAlive = false;
        else if (!watch.CountedNotAlive)
        {
            // Once per stretch: the flag is replicated only on a change, so a steady forgery is one report.
            watch.CountedNotAlive = true;
            Evidence(key, watch, ConcealmentFault.NotAlive, float.NaN, now);
        }
        if (stimuli._stimuliFlags != applied) stimuli._stimuliFlags = applied;

        // Down or tied up without the server seeing it can't be told from a scripted scene with certainty, so these are
        // noted for an admin and never acted on.
        var unconfirmed = Settled(watch, now)
            && ((reported & PlayerStimuli.Flags.Downed) != 0 && alive || (reported & PlayerStimuli.Flags.Bound) != 0 && state.TiedUpState == 0);
        if (!unconfirmed) watch.UnconfirmedSince = float.NaN;
        else if (float.IsNaN(watch.UnconfirmedSince)) watch.UnconfirmedSince = now;
        else if (now - watch.UnconfirmedSince >= AliveSeconds && now - watch.UnconfirmedAt >= LogSeconds)
        {
            watch.UnconfirmedAt = now;
            RuntimeEntryPoint.LogSource?.LogInfo("Concealment: " + key + " reports itself " + reported + ", which this server doesn't see (Dying "
                + state.Dying + ", tied up " + state.TiedUpState + "); noted only.");
        }
    }

    private static void Evidence(PlayerKey key, Watch watch, ConcealmentFault fault, float reported, float now)
    {
        var clamped = _mode == ConcealmentMode.Clamp;
        _impossible++;
        watch.Impossible++;
        if (clamped)
        {
            _clamps++;
            watch.Clamped++;
        }
        watch.Unlogged++;
        watch.Faults |= fault;
        if (fault == ConcealmentFault.Visibility && !(reported >= watch.Lowest)) watch.Lowest = reported;
        if (now - watch.LoggedAt >= LogSeconds) Log(key, watch, now);
    }

    private static void Log(PlayerKey key, Watch watch, float now)
    {
        var first = watch.LoggedAt == float.NegativeInfinity;
        var seconds = first ? 0f : now - watch.LoggedAt;
        var clamped = _mode == ConcealmentMode.Clamp;
        var what = new List<string>();
        if ((watch.Faults & ConcealmentFault.Visibility) != 0)
            what.Add("a visibility of " + F(watch.Lowest) + " (lowest) where their game allows no less than " + F(watch.Floor) + " "
                + (watch.Crouched ? "crouched" : "standing") + " with stealth armour " + F(watch.Camouflage));
        if ((watch.Faults & ConcealmentFault.Invisible) != 0) what.Add("the Invisible flag, which only cheats or a server grant allow");
        if ((watch.Faults & ConcealmentFault.NotAlive) != 0) what.Add("no Alive flag while this server sees them alive");
        RuntimeEntryPoint.LogSource?.LogWarning("Concealment: " + key + (first ? " reported " : " made " + watch.Unlogged
                + " impossible report(s) in the last " + seconds.ToString("0", CultureInfo.InvariantCulture) + " s: ")
            + string.Join("; ", what) + (clamped ? ". The AI was given honest values instead." : ". Logged only (evidence mode).")
            + " No action is taken against the player.");
        var report = new ConcealmentReport(key, watch.Faults, (watch.Faults & ConcealmentFault.Visibility) != 0 ? watch.Lowest : float.NaN,
            watch.Floor, clamped, watch.Unlogged, seconds);
        watch.LoggedAt = now;
        watch.Unlogged = 0;
        watch.Faults = ConcealmentFault.None;
        watch.Lowest = float.PositiveInfinity;
        var handlers = Reported;
        if (handlers == null) return;
        foreach (var handler in handlers.GetInvocationList())
        {
            try { ((Action<ConcealmentReport>)handler)(report); }
            catch (Exception error) { GameplayRuntime.ReportHandler("concealment report", error); }
        }
    }

    private static Watch WatchOf(PlayerKey key, IPlayerState state, float now)
    {
        if (Watches.TryGetValue(key, out var watch)) return watch;
        Watches[key] = watch = new Watch { Seen = now, Rating = EffectStealth(key) };
        HoldCamouflage(watch, Stealth(watch, state), now);
        return watch;
    }

    // The player's game adds its StealthRating to the armour's and clamps the sum before the formula's 0.3 x camo, so a
    // perk's rating lowers the floor by its share and never past full camouflage.
    private static float Stealth(Watch watch, IPlayerState state) => Math.Clamp(Camouflage(state) + watch.Rating, 0f, 1f);

    private static float EffectStealth(PlayerKey key)
    {
        var rating = (float)Effects.Evaluate(key, ModChannel.StealthRating, 0);
        return float.IsFinite(rating) ? rating : 0f;
    }

    // Taking armour off, or losing a stealth effect, raises the floor at once while the reported number climbs at the
    // game's pace, so the stealth is held for as long as that climb takes.
    private static void HoldCamouflage(Watch watch, float camouflage, float now)
    {
        if (camouflage >= watch.Camouflage || now >= watch.CamouflageUntil)
        {
            if (camouflage >= watch.Camouflage) watch.CamouflageUntil = now + Bounds.RiseSeconds;
            watch.Camouflage = camouflage;
        }
    }

    // The armour the player's game publishes, which the Loader's armour authority holds to their inventory. Unreadable
    // reads as the most stealth there can be.
    private static float Camouflage(IPlayerState state)
    {
        var ids = state.PlayerArmourIds;
        if (ids is null || ids.WasCollected) return 1f;
        var stealth = 0f;
        for (var i = 0; i < ids.Length; i++)
        {
            var id = ids[i];
            if (id == LeafArmour) stealth += 0.1f;
            else if (id == DeerHideArmour) stealth += 0.05f;
        }
        return Math.Clamp(stealth, 0f, 1f);
    }

    private static float Floor(PlayerKey key, bool crouched, float camouflage)
    {
        var granted = GrantedTo(key);
        if (_cheats || granted >= 1f) return 0f;
        return Math.Max(0f, Bounds.Lowest(crouched, camouflage) - granted);
    }

    private static float GrantedTo(PlayerKey key)
    {
        var granted = 0f;
        if (Grants.TryGetValue(key, out var list))
            foreach (var grant in list) granted += grant.Amount;
        return granted;
    }

    private static bool Settled(Watch watch, float now) => now - watch.Seen >= JoinSeconds;

    private static bool Live(IPlayerState state, PlayerStimuli stimuli)
        => state is not null && !state.WasCollected && stimuli is not null && !stimuli.WasCollected && stimuli;

    private static string F(float value) => value.ToString("0.000", CultureInfo.InvariantCulture);
}
