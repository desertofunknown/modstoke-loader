// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using Modstoke.Loader;
using Modstoke.Localization;
using global::Sons.Gui;
using UnityEngine;

namespace Modstoke.Sons.Gameplay;

/// <summary>How many hints show: none, only what can't be found otherwise, the useful ones, or every one.</summary>
public enum HintLevel : byte { Off, Essentials, Helpful, All }

/// <summary>A hint as its mod defines it in <c>defs</c>, kind <c>hint</c>.</summary>
public sealed class HintDefinition
{
    internal HintDefinition(DefId id, string textKey, HintLevel level, string keybind, int shows, float cooldownMinutes,
        GameplayEventKind? when, string whenKey, int whenItem)
    {
        Id = id;
        TextKey = textKey;
        Level = level;
        Keybind = keybind;
        Shows = shows;
        CooldownMinutes = cooldownMinutes;
        When = when;
        WhenKey = whenKey;
        WhenItem = whenItem;
    }

    public DefId Id { get; }
    /// <summary>A key in the defining mod's text.</summary>
    public string TextKey { get; }
    /// <summary>The lowest hint level that shows it.</summary>
    public HintLevel Level { get; }
    /// <summary>The Modstoke keybind the hint names, as its key or button; null for none.</summary>
    public string Keybind { get; }
    /// <summary>How many times it shows at most.</summary>
    public int Shows { get; }
    /// <summary>Real minutes between two showings.</summary>
    public float CooldownMinutes { get; }
    internal GameplayEventKind? When { get; }
    internal string WhenKey { get; }
    internal int WhenItem { get; }
}

/// <summary>Hints that name the right key or button once, kept afterwards in the Journal's Field manual.</summary>
/// <remarks>
/// Game thread only, and only for this machine's player. A hint shows when the level allows it (the lower of the player's
/// choice and the world's hint rule), the game's own Tutorials option is on, it has showings left and its cooldown has
/// passed, no other hint showed in the last 90 seconds, there was no fight in the last 5, and the player is simply in the
/// world. Requests wait until then. What was shown is kept in memory and written to the Loader's preferences only when
/// the game saves and when it quits.
/// </remarks>
public static class Hints
{
    public const string Kind = "hint";
    private const int Schema = 1, QueueLimit = 8, MaxShows = 20;
    private const float GapSeconds = 90f, FightSeconds = 5f, ToastSeconds = 6f, MaxCooldownMinutes = 10080f;
    private const string SeenSetting = "hints.seen";
    private static readonly Dictionary<DefId, HintDefinition> ById = new();
    private static readonly Dictionary<DefId, Seen> SeenById = new();
    private static readonly List<DefId> ManualList = new();
    private static readonly List<DefId> Queue = new();
    private static readonly List<IDisposable> WhenSubscriptions = new();
    private static readonly Dictionary<GameplayEventKind, HintDefinition[]> ByWhen = new();
    private static float _lastShown = float.NegativeInfinity, _lastFight = float.NegativeInfinity;
    private static bool _installed, _loaded, _dirty;

    private sealed class Seen
    {
        internal int Count;
        // Real time of the last showing, in minutes since 1970, so a cooldown outlasts the session.
        internal long Minute;
    }

    /// <summary>The player's own choice, which the world's hint rule can only lower; Helpful until set.</summary>
    public static HintLevel PlayerLevel { get; set; } = HintLevel.Helpful;

    /// <summary>The level hints show at now: the lower of the player's choice and the world's hint rule.</summary>
    public static HintLevel Level => (HintLevel)Math.Min((byte)PlayerLevel, (byte)Objectives.HintCap);

    /// <summary>Every hint shown on this machine, oldest first, for the Field manual.</summary>
    public static IReadOnlyList<DefId> Manual
    {
        get
        {
            Load();
            return ManualList;
        }
    }

    /// <summary>A hint just showed.</summary>
    public static event Action<DefId> Shown;

    public static bool TryGetDefinition(DefId id, out HintDefinition definition) => ById.TryGetValue(id, out definition);

    public static bool WasShown(DefId hint)
    {
        Load();
        return SeenById.TryGetValue(hint, out var seen) && seen.Count > 0;
    }

    /// <summary>Queues a hint to show when play allows it.</summary>
    /// <returns>False when it never will: unknown, below the level, or shown as often as it may be.</returns>
    public static bool Request(DefId hint)
    {
        if (GameBuild.IsDedicatedServer || !ById.TryGetValue(hint, out var def) || !Allowed(def)) return false;
        if (Queue.Contains(hint)) return true;
        if (Queue.Count == QueueLimit) Queue.RemoveAt(0);
        Queue.Add(hint);
        return true;
    }

    /// <summary>Whether a fight touched this machine's player in the last five seconds.</summary>
    internal static bool Fighting => Time.unscaledTime - _lastFight < FightSeconds;

    internal static void Install()
    {
        if (_installed) return;
        _installed = true;
        Definitions.Reloaded += _ => Refresh();
        Definitions.TryRegisterKind<HintDefinition>(Kind, Schema, Parse);
        if (!GameBuild.IsDedicatedServer)
        {
            GameplayEvents.Subscribe(GameplayEventKind.NpcHurt, Fought, EventSide.Local);
            GameplayEvents.Subscribe(GameplayEventKind.PlayerHurt, Fought, EventSide.Local);
            SaveLifecycle.Lifecycle += e =>
            {
                if (e.Operation == "Save" && e.Phase == "Before") Save();
            };
            GameRuntime.Lifecycle += e =>
            {
                if (e.Name == "ApplicationQuitting") Save();
            };
        }
        ServerHosting.RegisterCommand("gameplay.hints", "gameplay.hints [reset | show <mod:id>]: this machine's hints, the level and what "
            + "waits; reset forgets which were shown; show puts one up now, past every wait (testing).", Command);
        Refresh();
    }

    internal static void Reset() => Queue.Clear();

    private static void Fought(in GameplayEvent e) => _lastFight = Time.unscaledTime;

    private static void Refresh()
    {
        ById.Clear();
        foreach (var def in Definitions.All<HintDefinition>()) ById[def.Id] = def;
        Queue.RemoveAll(id => !ById.ContainsKey(id));
        foreach (var subscription in WhenSubscriptions) subscription.Dispose();
        WhenSubscriptions.Clear();
        ByWhen.Clear();
        if (GameBuild.IsDedicatedServer) return;
        foreach (var group in ById.Values.Where(def => def.When != null).GroupBy(def => def.When.Value))
        {
            ByWhen[group.Key] = group.ToArray();
            WhenSubscriptions.Add(GameplayEvents.Subscribe(group.Key, When, EventSide.Local));
        }
    }

    // A hint's "when" is one event of this machine's player's own.
    private static void When(in GameplayEvent e)
    {
        if (!ByWhen.TryGetValue(e.Kind, out var defs)) return;
        foreach (var def in defs)
            if ((def.WhenKey == null || def.WhenKey == e.Key) && (def.WhenItem == 0 || def.WhenItem == e.ItemId)) Request(def.Id);
    }

    private static bool Allowed(HintDefinition def)
    {
        var level = Level;
        if (level == HintLevel.Off || level < def.Level) return false;
        Load();
        return !SeenById.TryGetValue(def.Id, out var seen) || seen.Count < def.Shows;
    }

    // The game's own Tutorials option, which also hides its hints: off silences ours too.
    private static bool TutorialsOn
    {
        get
        {
            try { return !UiManager._tutorialsUiOffUserOverride && !UiManager._allOffUserOverride; }
            catch (Exception) { return true; }
        }
    }

    /// <summary>Runs from the objectives' tick at 10 Hz; shows the first waiting hint play allows.</summary>
    internal static void Tick(float now)
    {
        if (Queue.Count == 0) return;
        if (now - _lastShown < GapSeconds || Fighting || Hud.Context != HudContext.InWorld || !TutorialsOn) return;
        var minute = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
        for (var i = 0; i < Queue.Count; i++)
        {
            if (!ById.TryGetValue(Queue[i], out var def) || !Allowed(def))
            {
                Queue.RemoveAt(i--);
                continue;
            }
            if (SeenById.TryGetValue(def.Id, out var seen) && minute - seen.Minute < def.CooldownMinutes) continue;
            Queue.RemoveAt(i);
            Show(def, minute);
            return;
        }
    }

    private static bool Show(HintDefinition def, long minute)
    {
        var text = Strings.For(def.Id.Mod)[def.TextKey];
        if (!Hud.Toast(new ToastSpec(text, ToastSeconds, "hint") { Keybind = def.Keybind })) return false;
        Load();
        if (!SeenById.TryGetValue(def.Id, out var seen)) SeenById[def.Id] = seen = new Seen();
        seen.Count++;
        seen.Minute = minute;
        if (!ManualList.Contains(def.Id)) ManualList.Add(def.Id);
        _dirty = true;
        _lastShown = Time.unscaledTime;
        var handlers = Shown;
        if (handlers != null)
            foreach (var handler in Delegate.EnumerateInvocationList(handlers))
            {
                try { handler(def.Id); }
                catch (Exception error) { GameplayRuntime.ReportHandler("hints", error); }
            }
        return true;
    }

    // "mod:id*count*minute", comma separated, oldest showing first, which is the Field manual's order.
    private static void Load()
    {
        if (_loaded) return;
        _loaded = true;
        var text = RuntimePreferences.ReadText(SeenSetting, "");
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = part.Split('*');
            if (fields.Length != 3 || !DefId.TryParse(fields[0].Trim(), out var id)
                || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var count)
                || !long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var minute) || SeenById.ContainsKey(id)) continue;
            SeenById[id] = new Seen { Count = Math.Min(count, MaxShows), Minute = minute };
            ManualList.Add(id);
        }
    }

    private static void Save()
    {
        if (!_dirty) return;
        var text = new StringBuilder();
        foreach (var id in ManualList)
        {
            if (!SeenById.TryGetValue(id, out var seen)) continue;
            if (text.Length > 0) text.Append(',');
            text.Append(id).Append('*').Append(seen.Count.ToString(CultureInfo.InvariantCulture)).Append('*')
                .Append(seen.Minute.ToString(CultureInfo.InvariantCulture));
        }
        if (RuntimePreferences.WriteText(SeenSetting, text.ToString(), out _)) _dirty = false;
    }

    private static bool Parse(DefId id, JsonElement json, out HintDefinition definition, out string error)
    {
        definition = null;
        var text = Text(json, "text");
        var level = Text(json, "level") switch
        {
            "essentials" => HintLevel.Essentials, "helpful" => HintLevel.Helpful, "all" => HintLevel.All, _ => (HintLevel?)null
        };
        var shows = json.TryGetProperty("shows", out var s) && s.TryGetInt32(out var n) ? n : 1;
        var cooldown = json.TryGetProperty("cooldown", out var c) && c.TryGetSingle(out var minutes) ? minutes : 0f;
        error = text == null ? "it needs a \"text\" key"
            : level == null ? "\"level\" is essentials, helpful or all"
            : shows < 1 || shows > MaxShows ? "\"shows\" is from 1 to " + MaxShows
            : !(cooldown >= 0 && cooldown <= MaxCooldownMinutes) ? "\"cooldown\" is real minutes, at most a week" : null;
        if (error != null) return false;
        GameplayEventKind? when = null;
        string whenKey = null;
        var whenItem = 0;
        if (json.TryGetProperty("when", out var w))
        {
            var name = Text(w, "event");
            if (name == null || !Enum.TryParse(name, false, out GameplayEventKind kind) || !Enum.IsDefined(kind))
            {
                error = "\"when\" names one gameplay event: { \"event\": \"Custom\", \"key\": \"...\" }";
                return false;
            }
            when = kind;
            whenKey = Text(w, "key");
            whenItem = w.TryGetProperty("item", out var item) && item.TryGetInt32(out var itemId) ? itemId : 0;
        }
        definition = new HintDefinition(id, text, level.Value, Text(json, "keybind"), shows, cooldown, when, whenKey, whenItem);
        return true;
    }

    private static string Text(JsonElement json, string name)
        => json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString() : null;

    private static ServerHostReply Command(ServerHostRequest request)
    {
        var args = request.Arguments.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        if (args.Length == 1 && args[0] == "reset")
        {
            Load();
            SeenById.Clear();
            ManualList.Clear();
            Queue.Clear();
            _lastShown = float.NegativeInfinity;
            _dirty = true;
            return ServerHostReply.Ok(null, "Hints forgotten; each can show again. Written at the next save or quit.");
        }
        if (args.Length == 2 && args[0] == "show")
        {
            if (!DefId.TryParse(args[1], out var id) || !ById.TryGetValue(id, out var def))
                return ServerHostReply.Fail("invalid-arguments", "No hint " + args[1] + ".");
            return Show(def, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60) ? ServerHostReply.Ok(null, "Showing " + id + ".")
                : ServerHostReply.Fail("unavailable", "No HUD to show it on.");
        }
        if (args.Length > 0) return ServerHostReply.Fail("invalid-arguments", "gameplay.hints [reset | show <mod:id>]");
        Load();
        var lines = new List<string>
        {
            "level " + Level + " (player " + PlayerLevel + ", world " + Objectives.HintCap + "), game tutorials " + (TutorialsOn ? "on" : "off")
                + ", " + Queue.Count + " waiting" + (Queue.Count > 0 ? ": " + string.Join(", ", Queue) : "") + ", fight "
                + (Fighting ? "now" : "none") + ", context " + Hud.Context
        };
        foreach (var def in ById.Values.OrderBy(d => d.Id.ToString(), StringComparer.Ordinal))
            lines.Add("  " + def.Id + " [" + def.Level.ToString().ToLowerInvariant() + "] shown " + (SeenById.TryGetValue(def.Id, out var seen) ? seen.Count : 0)
                + "/" + def.Shows + (def.Keybind != null ? ", names " + def.Keybind : "") + (def.When != null ? ", on " + def.When + (def.WhenKey != null
                    ? " " + def.WhenKey : "") : ""));
        return ServerHostReply.Ok(null, string.Join("\n", lines));
    }
}
