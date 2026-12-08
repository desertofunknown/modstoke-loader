// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Linq;
using Modstoke.Loader;
using Modstoke.Localization;
using global::Sons.Gameplay.GameSetup;

namespace Modstoke.Sons.Gameplay;

/// <summary>Where Modstoke rule values live: the world save on an authority, NetState on a client, held during creation.</summary>
internal static class RuleValues
{
    internal const string IntentName = "rules.set";
    private static IWorldState<RulesRecord> _store;
    private static NetStateKey<RulesView> _view;
    private static RulesRecord _pending;
    private static RulesView _lastView;
    private static long _sequence, _announced;
    private static bool _startingCustom;

    /// <summary>The saved form: the preset the world started from and the rules set away from it.</summary>
    internal sealed class RulesRecord
    {
        public Preset Base = Preset.Vanilla;
        public Dictionary<string, string> Overrides = new(StringComparer.Ordinal);
        /// <summary>The host picked the preset; false for an older world waiting for the host to choose.</summary>
        public bool Chosen;
    }

    /// <summary>What clients receive, with the last change for their announcement.</summary>
    internal sealed class RulesView
    {
        public Preset Base;
        public Dictionary<string, string> Overrides = new(StringComparer.Ordinal);
        public long Sequence;
        public string LastRule, LastValue, LastBy;
    }

    internal sealed record Snapshot(Preset Base, IReadOnlyDictionary<string, string> Overrides)
    {
        internal string Value(RuleDef def) => Overrides != null && Overrides.TryGetValue(def.Id, out var value) && def.Allows(value)
            ? value : def.ValueFor(Base);

        internal Preset Preset => WorldRules.Modstoke.Any(def => Value(def) != def.ValueFor(Base)) ? Preset.Custom : Base;
    }

    internal static Snapshot Current
    {
        get
        {
            if (StoreDocuments.Route == StoreRoute.ClientMirror)
                return _view != null && _view.TryGet(out var view) ? new Snapshot(view.Base, view.Overrides) : new Snapshot(Preset.Vanilla, null);
            if (StoreDocuments.Route == StoreRoute.WorldRecords && _store is { IsReady: true } && _store.TryRead(out var record))
                return new Snapshot(record.Base, record.Overrides);
            var held = Pending;
            return new Snapshot(held.Base, held.Overrides);
        }
    }

    /// <summary>The rules held for a world being created, starting from the native mode the player picked.</summary>
    internal static RulesRecord Pending => _pending ??= new RulesRecord { Base = WorldRules.FromNativeMode(NativeMode()) };

    internal static bool NeedsChoice => _store is { IsReady: true } && _store.TryRead(out var record) && !record.Chosen;

    internal static void Initialize()
    {
        _store = GameplayStore.RegisterWorld<RulesRecord>("modstoke", "rules", 1, null, null);
        _store.Loaded += OnWorldLoaded;
        _view = NetState.Register("modstoke", "rules", NetScope.World, NetCodecs.Json<RulesView>());
        _view.Changed += OnViewChanged;
        NetIntents.Handle(GameplayNet.LoaderModule, IntentName, NetCodecs.Json<RuleRequest>(), HandleRequest);
    }

    /// <summary>Starts a fresh set of held rules for the custom game page.</summary>
    internal static void BeginCreation()
    {
        _pending = new RulesRecord { Base = WorldRules.FromNativeMode(NativeMode()) };
        _startingCustom = false;
    }

    /// <summary>The custom game page is starting its world, so the held rules are that world's.</summary>
    internal static void StartingCustomGame() => _startingCustom = true;

    /// <summary>Any other new game, or the title again: rules held by an abandoned custom game page don't carry over.</summary>
    internal static void ForgetCreation()
    {
        _pending = null;
        _startingCustom = false;
    }

    internal static void Reset(bool title)
    {
        _announced = 0;
        _lastView = null;
        if (title) ForgetCreation();
    }

    internal static RuleSetResult TrySet(RuleDef def, string value, RuleActor actor)
    {
        switch (StoreDocuments.Route)
        {
            case StoreRoute.None:
                Apply(Pending, def, value);
                return new RuleSetResult(RuleSetStatus.Applied, null);
            case StoreRoute.ClientMirror:
                return Ask(new RuleRequest { Rule = def.Id, Value = value });
        }
        if (!_store.IsReady || !_store.TryRead(out var record) || record == null)
            return new RuleSetResult(RuleSetStatus.Unavailable, "The world's rules haven't loaded yet.");
        if (Refusal(def, actor, Role(actor)) is { } refused) return refused;
        var before = new Snapshot(record.Base, record.Overrides).Value(def);
        if (before == value) return new RuleSetResult(RuleSetStatus.Unchanged, null);
        Apply(record, def, value);
        Commit(record, actor, def, value);
        WorldRules.Raise(new RuleChanged(def.Id, before, value, actor));
        return new RuleSetResult(RuleSetStatus.Applied, null);
    }

    internal static RuleSetResult TryApplyPreset(Preset preset, RuleActor actor)
    {
        if (preset == Preset.Custom) return new RuleSetResult(RuleSetStatus.InvalidValue, "Custom is what changing a rule gives; pick a preset to start from.");
        switch (StoreDocuments.Route)
        {
            case StoreRoute.None:
                _pending = new RulesRecord { Base = preset };
                return new RuleSetResult(RuleSetStatus.Applied, null);
            case StoreRoute.ClientMirror:
                return Ask(new RuleRequest { Preset = preset.ToString() });
        }
        if (!_store.IsReady || !_store.TryRead(out var record) || record == null)
            return new RuleSetResult(RuleSetStatus.Unavailable, "The world's rules haven't loaded yet.");
        var before = new Snapshot(record.Base, record.Overrides);
        // A preset is a live change of every rule it moves, so each must be one this actor may change in play. The
        // preset itself is the world's record, so a player who isn't the host or an admin can't set it even when no
        // rule would move.
        var role = Role(actor);
        if (actor.Kind == RuleActorKind.Player && role is not (GameRole.Admin or GameRole.Owner))
            return new RuleSetResult(RuleSetStatus.NotAllowed, LocalizationStartup.Text.Get("rules.refusedAdmin",
                ("rule", LocalizationStartup.Text["rules.section.preset"])));
        foreach (var def in WorldRules.Modstoke)
            if (before.Value(def) != def.ValueFor(preset) && Refusal(def, actor, role) is { } refused) return refused;
        record.Base = preset;
        record.Overrides.Clear();
        record.Chosen = true;
        Commit(record, actor, null, preset.ToString());
        foreach (var def in WorldRules.Modstoke)
        {
            var was = before.Value(def);
            var now = def.ValueFor(preset);
            if (was != now) WorldRules.Raise(new RuleChanged(def.Id, was, now, actor));
        }
        return new RuleSetResult(RuleSetStatus.Applied, null);
    }

    private static void Apply(RulesRecord record, RuleDef def, string value)
    {
        if (value == def.ValueFor(record.Base)) record.Overrides.Remove(def.Id);
        else record.Overrides[def.Id] = value;
    }

    private static void Commit(RulesRecord record, RuleActor actor, RuleDef def, string value)
    {
        record.Chosen = true;
        _store.Write(record);
        RuntimeEntryPoint.LogSource?.LogInfo("Rules: " + Describe(actor) + " set " + (def?.Id ?? "the preset") + " to " + value + ".");
        // Players are named as the game knows them; anyone else by role, which each client puts in its own language.
        var who = actor.Kind == RuleActorKind.Player && !string.IsNullOrWhiteSpace(actor.Name) ? actor.Name
            : "@" + (actor.Kind == RuleActorKind.Player ? "player" : actor.Kind.ToString().ToLowerInvariant());
        Publish(record, def?.Id ?? "", value, who);
        if (!GameplayAuthority.IsDedicated) Announce(def?.Id ?? "", value, who);
    }

    private static void Publish(RulesRecord record, string rule, string value, string by)
    {
        if (GameplayAuthority.Mode != GameplayMode.Server) return;
        _view.TrySet(new RulesView
        {
            Base = record.Base, Overrides = new Dictionary<string, string>(record.Overrides, StringComparer.Ordinal),
            Sequence = ++_sequence, LastRule = rule, LastValue = value, LastBy = by
        });
    }

    private static void OnWorldLoaded()
    {
        _sequence = 0;
        _announced = 0;
        if (!_store.TryRead(out var record) || record == null)
        {
            var fromSave = GameSetupManager.GameLoadedFromSave();
            record = GameplayAuthority.IsDedicated || fromSave ? new RulesRecord { Base = Preset.Vanilla }
                : _startingCustom ? Pending
                : new RulesRecord { Base = WorldRules.FromNativeMode(NativeMode()) };
            record.Chosen = !fromSave && !GameplayAuthority.IsDedicated;
            _store.Write(record);
            RuntimeEntryPoint.LogSource?.LogInfo(fromSave && !GameplayAuthority.IsDedicated
                ? "Rules: this world predates Modstoke rules, so it stays Vanilla until the host picks a preset in Pause > Rules."
                : "Rules: this world starts on the " + record.Base + " preset.");
        }
        _pending = null;
        _startingCustom = false;
        if (GameplayAuthority.IsDedicated) ApplyServerConfig(record);
        Publish(record, "", "", "");
    }

    // A dedicated server's owner sets rules in the Loader settings file: rules.preset and rules.<id>.
    private static void ApplyServerConfig(RulesRecord record)
    {
        var settings = RuntimePreferences.ReadSettings("rules.");
        if (settings.Count == 0) return;
        var actor = new RuleActor(RuleActorKind.Config, default, "server config");
        if (settings.TryGetValue("rules.preset", out var name))
        {
            // Only a different preset is applied, so rules admins changed in play survive a restart.
            if (Enum.TryParse<Preset>(name, true, out var preset) && preset != Preset.Custom)
            {
                if (record.Base != preset || !record.Chosen) TryApplyPreset(preset, actor);
            }
            else RuntimeEntryPoint.LogSource?.LogWarning("Rules: rules.preset = " + name + " is not one of Vanilla, Story, Standard, Hard, Hardcore.");
        }
        var created = !GameSetupManager.GameLoadedFromSave();
        foreach (var (key, value) in settings)
        {
            if (key.Equals("rules.preset", StringComparison.OrdinalIgnoreCase)) continue;
            var id = key["rules.".Length..];
            if (id.StartsWith(NativeRules.Prefix, StringComparison.Ordinal))
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Rules: " + key + " is ignored; the game's own rules are set in dedicatedserver.cfg.");
                continue;
            }
            if (!WorldRules.TryFind(id, out var def))
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Rules: the server config names " + key + ", but no installed mod has that rule.");
                continue;
            }
            if (def.When == RuleChange.CreationOnly && !created)
            {
                if (WorldRules.Get(id) != value)
                    RuntimeEntryPoint.LogSource?.LogWarning("Rules: " + key + " = " + value + " is ignored; " + id + " is fixed once the world exists.");
                continue;
            }
            var result = def.When == RuleChange.CreationOnly ? ApplyAtCreation(def, value, actor) : WorldRules.TrySet(id, value, actor);
            if (!result.Succeeded) RuntimeEntryPoint.LogSource?.LogWarning("Rules: " + key + " = " + value + " was not applied: " + result.Reason);
        }
    }

    private static RuleSetResult ApplyAtCreation(RuleDef def, string value, RuleActor actor)
    {
        if (!def.Allows(value) || !_store.TryRead(out var record)) return new RuleSetResult(RuleSetStatus.InvalidValue, value + " is not one of its choices.");
        Apply(record, def, value);
        Commit(record, actor, def, value);
        return new RuleSetResult(RuleSetStatus.Applied, null);
    }

    private static RuleSetResult? Refusal(RuleDef def, RuleActor actor, GameRole? role)
    {
        var text = LocalizationStartup.Text;
        if (def.When == RuleChange.CreationOnly && actor.Kind != RuleActorKind.System)
            return new RuleSetResult(RuleSetStatus.CreationOnly, text.Get("rules.refusedCreation", ("rule", Name(def))));
        if (actor.Kind != RuleActorKind.Player || def.When == RuleChange.LiveAdminOnly && role is GameRole.Admin or GameRole.Owner)
            return null;
        return new RuleSetResult(RuleSetStatus.NotAllowed,
            text.Get(def.When == RuleChange.Live ? "rules.refusedHost" : "rules.refusedAdmin", ("rule", Name(def))));
    }

    private static string Name(RuleDef def) => Strings.For(def.Module)[def.NameKey];

    private static GameRole? Role(RuleActor actor)
    {
        if (actor.Kind != RuleActorKind.Player || !actor.Player.IsValid) return null;
        foreach (var player in ServerSessions.Players)
            if (player.Session.RegisteredSteamId == actor.Player.SteamId
                && ServerSessions.TryReadIdentity(player.Session, out var identity, out _))
                return identity.StoredRole;
        return null;
    }

    private static string Describe(RuleActor actor) => actor.Kind switch
    {
        RuleActorKind.Player => string.IsNullOrWhiteSpace(actor.Name) ? "player " + actor.Player : actor.Name,
        RuleActorKind.Config => "the server config",
        RuleActorKind.Console => "the console",
        RuleActorKind.System => "Modstoke",
        _ => "the host"
    };

    internal sealed class RuleRequest
    {
        public string Rule, Value, Preset;
    }

    private static RuleSetResult Ask(RuleRequest request)
    {
        if (!NetState.IsConnected) return new RuleSetResult(RuleSetStatus.Unavailable, "This server doesn't run Modstoke rules.");
        return NetIntents.TrySend(GameplayNet.LoaderModule, IntentName, request, out _)
            ? new RuleSetResult(RuleSetStatus.Sent, null)
            : new RuleSetResult(RuleSetStatus.Unavailable, "The request could not be sent.");
    }

    private static IntentVerdict HandleRequest(IntentContext<RuleRequest> context)
    {
        var request = context.Request;
        var name = context.Source != null && ServerSessions.TryReadIdentity(context.Source, out var identity, out _)
            ? identity.DisplayName : null;
        var actor = context.IsLocal ? RuleActor.Host : new RuleActor(RuleActorKind.Player, context.Sender, name);
        RuleSetResult result;
        if (request?.Preset != null)
            result = Enum.TryParse<Preset>(request.Preset, true, out var preset) ? TryApplyPreset(preset, actor)
                : new RuleSetResult(RuleSetStatus.InvalidValue, request.Preset + " is not a preset.");
        else result = WorldRules.TrySet(request?.Rule, request?.Value, actor);
        if (!result.Succeeded)
            RuntimeEntryPoint.LogSource?.LogInfo("Rules: refused " + Describe(actor) + " setting " + (request?.Rule ?? request?.Preset) + ": " + result.Reason);
        return result.Succeeded ? IntentVerdict.Accept() : IntentVerdict.Reject(result.Reason);
    }

    // A client's first view after joining is the world as it is, not a change to announce.
    private static void OnViewChanged(RulesView view)
    {
        if (GameplayAuthority.IsAuthority || view == null) return;
        var before = _lastView;
        _lastView = view;
        if (before == null || view.Sequence <= _announced)
        {
            _announced = view.Sequence;
            return;
        }
        _announced = view.Sequence;
        if (!string.IsNullOrEmpty(view.LastBy)) Announce(view.LastRule, view.LastValue, view.LastBy);
        var was = new Snapshot(before.Base, before.Overrides);
        var now = new Snapshot(view.Base, view.Overrides);
        var actor = new RuleActor(RuleActorKind.Host, default, view.LastBy);
        foreach (var def in WorldRules.Modstoke)
            if (now.Value(def) != was.Value(def)) WorldRules.Raise(new RuleChanged(def.Id, was.Value(def), now.Value(def), actor));
    }

    private static void Announce(string rule, string value, string by)
    {
        var text = LocalizationStartup.Text;
        if (by.StartsWith('@')) by = text["rules.by." + by[1..]];
        string message;
        if (WorldRules.TryFind(rule, out var def))
            message = text.Get("rules.changed", ("who", by), ("rule", Name(def)), ("value", ChoiceName(def, value)));
        else
            message = text.Get("rules.presetChanged", ("who", by), ("preset", text["rules.preset." + value.ToLowerInvariant()]));
        Toast(message, "rules/" + (rule.Length > 0 ? rule : "preset"));
    }

    // One plate per rule, so a run of changes to one rule updates in place.
    internal static void Toast(string text, string key) => Hud.Toast(new ToastSpec(text, 5f, key));

    internal static string ChoiceName(RuleDef def, string value)
    {
        var index = Array.IndexOf(def.Choices, value);
        if (def.ChoiceKeys != null && index >= 0) return Strings.For(def.Module)[def.ChoiceKeys[index]];
        return LocalizationStartup.Text["rules.choice." + value];
    }

    private static string NativeMode()
    {
        try { return GameSetupManager.GetMode(Mode.Normal).ToString(); }
        catch (Exception) { return "Normal"; }
    }
}
