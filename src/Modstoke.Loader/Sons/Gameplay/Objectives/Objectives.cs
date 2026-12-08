// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Modstoke.Loader;
using Modstoke.Localization;

namespace Modstoke.Sons.Gameplay;

public enum ObjectiveKind : byte { Story, Orientation, Personal, Contract }

/// <summary>Whose progress an objective is: each player's own, or one shared by everyone in the world.</summary>
public enum ObjectiveScope : byte { Player, World, Team }

public enum ObjectiveState : byte { Hidden, Open, Done }

/// <summary>How much the HUD and the watch point the way: nothing, the next step's lead, or its bearing and distance too.</summary>
public enum Guidance : byte { Off, Leads, Markers }

/// <summary>An objective as this machine's player sees it, its text already in the player's language.</summary>
/// <param name="Step">The step underway, from 0; for a finished objective, its last.</param>
/// <param name="Count">How far a counted step has come, with <paramref name="Needed"/> its goal; both 0 for a step that isn't counted.</param>
/// <param name="DoneHours">Game hours when it was finished; 0 while it is open.</param>
/// <param name="Area">Where the step points, given only while Guidance is Markers.</param>
public readonly record struct ObjectiveView(DefId Id, ObjectiveKind Kind, ObjectiveState State, int Step, int Steps,
    int Count, int Needed, double DoneHours, bool Tracked, string Title, string StepText, string Lead, Vector3? Area);

/// <summary>An objective of this machine's player opened, moved on a step, counted up or finished.</summary>
/// <param name="StepDone">A step was finished by this change, the objective's last included.</param>
public readonly record struct ObjectiveChanged(DefId Id, ObjectiveState State, int Step, bool StepDone)
{
    /// <summary>Read from the save or a join's first sync rather than just done: nothing to announce.</summary>
    public bool Quiet { get; init; }
}

/// <summary>One step of an objective as its mod defines it.</summary>
public sealed class ObjectiveStep
{
    internal ObjectiveStep(string id, string textKey, string leadKey, Condition done, int slots, Vector2? area, bool mark, bool useMark,
        (string Flag, string TextKey)[] variants)
    {
        Variants = variants;
        Id = id;
        TextKey = textKey;
        LeadKey = leadKey;
        Done = done;
        Slots = slots;
        Area = area;
        Mark = mark;
        UseMark = useMark;
        CountSlot = -1;
        if (done is Condition.EventLeaf { Count: > 1 } single)
        {
            CountSlot = single.Slot;
            Needed = single.Count;
        }
    }

    public string Id { get; }
    public string TextKey { get; }
    /// <summary>The hint toward the step, shown while Guidance is Leads or Markers; null for none.</summary>
    public string LeadKey { get; }
    internal Condition Done { get; }
    internal int Slots { get; }
    internal Vector2? Area { get; }
    internal bool Mark { get; }
    internal bool UseMark { get; }
    internal int CountSlot { get; }
    internal int Needed { get; }
    /// <summary>Texts the finished step reads instead of its own, by the first story value set, as how the story ended.</summary>
    internal (string Flag, string TextKey)[] Variants { get; }
}

/// <summary>An objective as its mod defines it in <c>defs</c>, kind <c>objective</c>.</summary>
/// <remarks>Text fields are keys in the defining mod's text.</remarks>
public sealed class ObjectiveDefinition
{
    internal ObjectiveDefinition(DefId id, ObjectiveKind kind, ObjectiveScope scope, int order, string titleKey, string aboutKey,
        string requires, bool enabled, Condition opens, int opensSlots, string after, ObjectiveStep[] steps)
    {
        Id = id;
        Key = id.ToString();
        Kind = kind;
        Scope = scope;
        Order = order;
        TitleKey = titleKey;
        AboutKey = aboutKey;
        Requires = requires;
        Enabled = enabled;
        Opens = opens;
        OpensSlots = opensSlots;
        AfterText = after;
        Steps = steps;
    }

    public DefId Id { get; }
    internal string Key { get; }
    public ObjectiveKind Kind { get; }
    public ObjectiveScope Scope { get; }
    public int Order { get; }
    public string TitleKey { get; }
    public string AboutKey { get; }
    /// <summary>A mod id the objective needs; without that mod it stays out of the game.</summary>
    public string Requires { get; }
    public bool Enabled { get; }
    public IReadOnlyList<ObjectiveStep> Steps { get; }
    internal Condition Opens { get; }
    internal int OpensSlots { get; }
    internal string AfterText { get; }
    /// <summary>The objective that must be done first, as loaded; -1 for none.</summary>
    internal int After { get; set; } = -1;
    internal int Index { get; set; }
}

/// <summary>
/// Objectives: the story as threads shared by the world, short orientation tasks per player, and the player's own note,
/// with one tracked on the HUD and the watch.
/// </summary>
/// <remarks>
/// Game thread only. The authority (single player or a server) evaluates every objective from gameplay evidence and keeps
/// story progress in the world save and each player's in their record. Joined Modstoke players with the content receive
/// the world's view and their own; their reports of their own actions (claims) advance story and orientation steps,
/// which grant nothing. Vanilla players hear nothing of it.
/// </remarks>
public static partial class Objectives
{
    public const string Kind = "objective";
    // The records, views and intents belong to the Journal's share of the save and its network module, like the codex.
    internal const string ModId = "modstoke.journal";
    private const int Schema = 1;
    /// <summary>The player's own note, which is always visible and can be tracked like any objective.</summary>
    public static readonly DefId PersonalId = new(GameplayNet.LoaderModule, "personal");
    private static readonly Dictionary<DefId, ObjectiveDefinition> ById = new();
    private static ObjectiveDefinition[] _defs = Array.Empty<ObjectiveDefinition>();
    private static LocalEntry[] _local = Array.Empty<LocalEntry>();
    private static DefId _tracked;
    private static string _personal = "", _personalTitle = "", _personalRest = "";
    private static bool _installed;

    // This machine's player's view of one objective: from the records on an authority, from the views on a client.
    private struct LocalEntry
    {
        internal ObjectiveState State;
        internal int Step, Count;
        internal double DoneHours;
        internal Vector2? Mark;
        internal byte Variant;
    }

    /// <summary>Every loaded objective, by kind and order.</summary>
    public static IReadOnlyList<ObjectiveDefinition> Definitions => _defs;

    public static bool TryGetDefinition(DefId id, out ObjectiveDefinition definition) => ById.TryGetValue(id, out definition);

    /// <summary>The local player's view changed; on an authority also raised for steps another player finished in a shared thread.</summary>
    public static event Action<ObjectiveChanged> Changed;

    /// <summary>The world's Guidance rule.</summary>
    public static Guidance Guidance => _guidance;

    /// <summary>
    /// Copies this machine's player's visible objectives, open and done, into <paramref name="into"/> (cleared first), with
    /// the personal note last. Allocates nothing when the list has room.
    /// </summary>
    public static int CopyVisible(List<ObjectiveView> into)
    {
        if (into == null) return 0;
        into.Clear();
        for (var i = 0; i < _defs.Length; i++)
            if (_local[i].State != ObjectiveState.Hidden) into.Add(ViewOf(i));
        if (_personal.Length > 0) into.Add(PersonalView());
        return into.Count;
    }

    /// <summary>One objective as this machine's player sees it, the personal note included; false while it is hidden.</summary>
    public static bool TryGetView(DefId id, out ObjectiveView view)
    {
        view = default;
        if (id == PersonalId)
        {
            if (_personal.Length == 0) return false;
            view = PersonalView();
            return true;
        }
        if (!ById.TryGetValue(id, out var def) || _local[def.Index].State == ObjectiveState.Hidden) return false;
        view = ViewOf(def.Index);
        return true;
    }

    /// <summary>The objective this machine's player tracks, when it is visible.</summary>
    public static bool TryGetTracked(out ObjectiveView view) => TryGetView(_tracked, out view);

    /// <summary>Tracks an objective, or with <c>default(DefId)</c> tracks none. A client asks the server, which keeps it with the player.</summary>
    /// <returns>False for an objective this player can't see, or when nothing can carry the request.</returns>
    public static bool TryTrack(DefId id)
    {
        if (id != default && id != PersonalId && (!ById.TryGetValue(id, out var def) || _local[def.Index].State == ObjectiveState.Hidden))
            return false;
        if (id == PersonalId && _personal.Length == 0) return false;
        if (!_netStarted) return SetTracked(id, false);
        if (!NetIntents.TrySend(ModId, TrackIntent, new TrackRequest(id == default ? TrackOp.Untrack : TrackOp.Track, id), out var request))
            return false;
        // A client shows the change at once and takes it back if the server refuses.
        if (!GameplayAuthority.IsAuthority)
        {
            _trackPending[request] = _tracked;
            SetTracked(id, false);
        }
        return true;
    }

    /// <summary>The player's own note, shown as a Personal objective; empty removes it. Stays on this machine.</summary>
    public static void SetPersonal(string text)
    {
        text = (text ?? "").Trim();
        if (text == _personal) return;
        var had = _personal.Length > 0;
        _personal = text;
        var line = text.IndexOf('\n');
        _personalTitle = line < 0 ? text : text[..line].Trim();
        _personalRest = line < 0 ? "" : text[(line + 1)..].Trim();
        Raise(new ObjectiveChanged(PersonalId, text.Length > 0 ? ObjectiveState.Open : ObjectiveState.Hidden, 0, false) { Quiet = had });
    }

    private static ObjectiveView ViewOf(int index)
    {
        var def = _defs[index];
        var entry = _local[index];
        var steps = def.Steps;
        var stepIndex = Math.Clamp(entry.Step, 0, steps.Count - 1);
        var step = steps[stepIndex];
        var text = Strings.For(def.Id.Mod);
        var counted = entry.State == ObjectiveState.Open && step.CountSlot >= 0;
        var stepKey = entry.State == ObjectiveState.Done && entry.Variant > 0 && entry.Variant <= step.Variants.Length
            ? step.Variants[entry.Variant - 1].TextKey : step.TextKey;
        Vector3? area = null;
        if (entry.State == ObjectiveState.Open && _guidance == Guidance.Markers)
        {
            var point = step.UseMark ? entry.Mark : step.Area;
            if (point is { } at) area = new Vector3(at.X, 0f, at.Y);
        }
        return new ObjectiveView(def.Id, def.Kind, entry.State, stepIndex, steps.Count, counted ? Math.Min(entry.Count, step.Needed) : 0,
            counted ? step.Needed : 0, entry.State == ObjectiveState.Done ? entry.DoneHours : 0, _tracked == def.Id, text[def.TitleKey],
            text[stepKey], step.LeadKey != null ? text[step.LeadKey] : null, area);
    }

    private static ObjectiveView PersonalView() => new(PersonalId, ObjectiveKind.Personal, ObjectiveState.Open, 0, 1, 0, 0, 0,
        _tracked == PersonalId, _personalTitle, _personalRest, null, null);

    internal static void Install()
    {
        if (_installed) return;
        _installed = true;
        InstallRecords();
        InstallRules();
        global::Modstoke.Sons.Gameplay.Definitions.Reloaded += _ => Refresh();
        global::Modstoke.Sons.Gameplay.Definitions.TryRegisterKind<ObjectiveDefinition>(Kind, Schema, ParseDefinition, true);
        Hints.Install();
        StoryFlags.Install();
        ServerHosting.RegisterCommand("gameplay.objectives", "gameplay.objectives [steamId] | track <mod:id|none> | advance <mod:id> <step> "
            + "[steamId] | forge: a player's objectives; track and advance work on the authority and are logged; forge sends requests "
            + "a server must refuse (a joined client's console).", request => Command(request,
                request.Arguments.Split((char[])null, StringSplitOptions.RemoveEmptyEntries)));
        Refresh();
    }

    // Objectives arrive when the Loader has listed the mods, and again on a reload. Hidden ones are those whose mod
    // isn't loaded or that ship switched off. The network and the event handlers start with the first objectives and
    // stay for the run, since keys and intents can't be registered twice.
    private static void Refresh()
    {
        var loaded = new HashSet<string>(ModHost.GetCandidates().Select(mod => mod.ModId).Where(id => id != null), StringComparer.OrdinalIgnoreCase);
        var defs = global::Modstoke.Sons.Gameplay.Definitions.All<ObjectiveDefinition>()
            // A dedicated server keeps objectives for its players' own mods (the watch, the tablet) that it doesn't run.
            .Where(def => def.Enabled && (def.Requires == null || GameplayAuthority.IsDedicated || loaded.Contains(def.Requires)))
            .OrderBy(def => def.Kind).ThenBy(def => def.Order).ThenBy(def => def.Key, StringComparer.Ordinal).ToArray();
        ById.Clear();
        for (var i = 0; i < defs.Length; i++)
        {
            defs[i].Index = i;
            ById[defs[i].Id] = defs[i];
        }
        foreach (var def in defs)
        {
            def.After = -1;
            if (def.AfterText == null) continue;
            var after = def.AfterText.Contains(':') && DefId.TryParse(def.AfterText, out var full) ? full : new DefId(def.Id.Mod, def.AfterText);
            // An objective that waits on one that isn't loaded never opens; one that waits on itself, or on a later
            // loop, is caught by the order the thread is read in and simply waits.
            def.After = ById.TryGetValue(after, out var first) && first.Scope == def.Scope ? first.Index : int.MaxValue;
        }
        _defs = defs;
        _local = new LocalEntry[defs.Length];
        Untold.Clear();
        Compile();
        SyncAllLocal(true);
        // A joined player rebuilds its view from what the server last sent.
        if (!GameplayAuthority.IsAuthority && _receivedWorld != null) Merge(ObjectiveScope.World, _receivedWorld, true);
        if (!GameplayAuthority.IsAuthority && _receivedOwn != null) Merge(ObjectiveScope.Player, _receivedOwn, true);
        if (defs.Length == 0) return;
        StartNet();
        StartEvidence();
        RuntimeEntryPoint.LogSource?.LogInfo("Objectives: " + defs.Length + " from " + string.Join(", ",
            defs.Select(d => d.Id.Mod).Distinct(StringComparer.Ordinal)) + ".");
    }

    private static void Raise(in ObjectiveChanged change)
    {
        var handlers = Changed;
        if (handlers == null) return;
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            // Named for captures: a world's first read raises the story and the tasks to every view in one frame.
            using var capture = PerformanceCapture.MeasureCallback(handler, "Sons.Objectives.Handler");
            try { handler(change); }
            catch (Exception error) { GameplayRuntime.ReportHandler("objectives", error); }
        }
    }

    // Sets this machine's tracked objective and tells the views; quiet when it came from the save or a sync.
    private static bool SetTracked(DefId id, bool quiet)
    {
        if (id == _tracked) return true;
        var before = _tracked;
        _tracked = id;
        if (before != default) RaiseFor(before, quiet);
        if (id != default) RaiseFor(id, quiet);
        return true;
    }

    private static void RaiseFor(DefId id, bool quiet)
    {
        if (id == PersonalId)
        {
            Raise(new ObjectiveChanged(id, _personal.Length > 0 ? ObjectiveState.Open : ObjectiveState.Hidden, 0, false) { Quiet = quiet });
            return;
        }
        if (!ById.TryGetValue(id, out var def)) return;
        var entry = _local[def.Index];
        Raise(new ObjectiveChanged(id, entry.State, entry.Step, false) { Quiet = quiet });
    }

    // Puts one objective's new local entry in place and announces what changed.
    private static void SetLocal(int index, LocalEntry entry, bool quiet)
    {
        var before = _local[index];
        if (before.State == entry.State && before.Step == entry.Step && before.Count == entry.Count && before.Mark == entry.Mark
            && before.Variant == entry.Variant && before.DoneHours.Equals(entry.DoneHours)) return;
        _local[index] = entry;
        var stepDone = entry.State == ObjectiveState.Done && before.State != ObjectiveState.Done
            || entry.State == ObjectiveState.Open && before.State == ObjectiveState.Open && entry.Step > before.Step;
        Raise(new ObjectiveChanged(_defs[index].Id, entry.State, entry.Step, stepDone) { Quiet = quiet });
    }

    /// <summary>A world closed: what this machine knew starts again with the next one.</summary>
    internal static void Reset()
    {
        ResetAuthority();
        ResetNet();
        Hints.Reset();
        var was = _tracked;
        _tracked = default;
        for (var i = 0; i < _local.Length; i++) _local[i] = default;
        // The views drop what they showed of the last world, as the tracker its objective.
        if (was != default) RaiseFor(was, true);
    }

    // A world's first read of the save opens the story aloud: its views, the Journal's toast and tracker and the save's
    // reads otherwise compiled in that frame, 6 to 13 ms a few seconds after the reveal.
    internal static void Warm()
    {
        try
        {
            Warmup.Prepare(typeof(Objectives), typeof(Hints), typeof(HudBanner));
            Warmup.Listeners(Changed);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("objectives warm", error); }
    }

    /// <summary>Runs from the gameplay runtime at 10 Hz.</summary>
    internal static void Tick(float now)
    {
        using var timing = Timings.MeasureCapture("Sons.Objectives");
        using (Timings.MeasureCapture("Sons.Objectives.Rules")) RefreshRules(now);
        using (Timings.MeasureCapture("Sons.Objectives.Hints")) Hints.Tick(now);
        if (_defs.Length == 0) return;
        try
        {
            using (Timings.MeasureCapture("Sons.Objectives.Authority")) TickAuthority(now);
            using (Timings.MeasureCapture("Sons.Objectives.Net")) TickNet(now);
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("objectives", error); }
    }

    private static string Hours(double hours) => hours.ToString("0.00", CultureInfo.InvariantCulture);
}
