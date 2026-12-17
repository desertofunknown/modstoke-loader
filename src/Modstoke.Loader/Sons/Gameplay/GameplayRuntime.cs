// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Modstoke.Loader;
using UnityEngine;

namespace Modstoke.Sons.Gameplay;

/// <summary>Starts the gameplay foundations, ticks them, and gives them console commands and a diagnostics page.</summary>
internal static class GameplayRuntime
{
    internal const string ServiceKey = "openacai.sons.gameplay";
    private const string ProviderId = "openacai.menu.sons.gameplay";
    private static readonly HashSet<string> ReportedHandlers = new(StringComparer.Ordinal);
    private static bool _installed;
    private static float _next;

    internal static void Install(HarmonySupportSnapshot support, Action<string> warning)
    {
        if (_installed) return;
        _installed = true;
        if (support?.SafeForHarmonyPatches == true)
        {
            var harmony = new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-gameplay");
            if (!GameBuild.IsDedicatedServer) GameplayFeeders.Install(harmony, warning);
            CombatEvidence.Install(harmony, warning);
        }
        else warning?.Invoke("Gameplay feeders and combat evidence were not installed: " + (support?.Detail ?? "Harmony is unavailable."));
        try
        {
            GameplayNet.Initialize();
            RuleValues.Initialize();
            GameplayClaims.Initialize();
            RemoteFeeders.Install();
            Codex.Install();
            Objectives.Install();
            Npc.NpcRuntime.Install(support?.SafeForHarmonyPatches == true ? new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-npc") : null, warning);
            Combat.CombatHooks.Initialize();
            CompanionCommands.Install(support, warning);
            ThermalProviders.Initialize(support?.SafeForHarmonyPatches == true, warning);
            Effects.Install();
            WeaponMagazines.Install();
            HandTrack.Install();
            Combat.WeaponHandling.InstallAims();
            StandingProviders.Install(support?.SafeForHarmonyPatches == true ? new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-gameplay") : null, warning);
            HudProfiles.Install();
            WaterRuntime.Install(support?.SafeForHarmonyPatches == true ? new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-water") : null, warning);
            SaveLifecycle.Lifecycle += OnSaveLifecycle;
            GameRuntime.SceneChanged += OnScene;
            NetIntents.Answered += OnAnswered;
            RegisterCommands();
            MenuRegistry.RegisterOrUpdateBuiltInProvider(new Provider());
            Modding.SetService(ServiceKey, "1");
        }
        catch (Exception error)
        {
            warning?.Invoke("Gameplay foundations did not start: " + error);
        }
    }

    internal static void Tick()
    {
        if (!_installed) return;
        var now = Time.unscaledTime;
        // The NPC pass spreads its work over frames, so it is stepped every frame and keeps its own beat.
        Npc.NpcRuntime.Tick(now);
        // The condition plate follows the inventory's item info every frame while the inventory is open.
        ItemCondition.Tick(now);
        DeathWakeup.Tick();
        // Warm-ups mods asked for while the game started, a few milliseconds a frame.
        Warmup.Tick();
        ServerPlayerEnvironment.Warm();
        using (Timings.MeasureCapture("Sons.Gameplay.Water")) WaterRuntime.Frame(now);
        // Nothing here needs every frame: the gate and clock step at 4 Hz, movement at 1 Hz, the rest at 10 Hz.
        if (now < _next) return;
        _next = now + 0.1f;
        using (Timings.MeasureCapture("Sons.Gameplay"))
        {
            // Named parts for captures: this block once took 6.5 ms with nothing below it named.
            var part = Timings.MeasureCapture("Sons.Gameplay.Gate");
            GameplayGate.Update(now);
            GameClock.Update(now);
            part.Dispose(); part = Timings.MeasureCapture("Sons.Gameplay.Documents");
            StoreDocuments.Tick();
            part.Dispose(); part = Timings.MeasureCapture("Sons.Gameplay.Definitions");
            Definitions.Watch(now);
            part.Dispose(); part = Timings.MeasureCapture("Sons.Gameplay.Movement");
            GameplayFeeders.SampleMovement(now);
            RemoteFeeders.Sample(now);
            part.Dispose(); part = Timings.MeasureCapture("Sons.Gameplay.Codex");
            Codex.Tick(now);
            Objectives.Tick(now);
            part.Dispose(); part = Timings.MeasureCapture("Sons.Gameplay.Effects");
            Effects.Tick(now);
            StandingProviders.Tick(now);
            WeaponBrass.Tick(now);
            WaterRuntime.Tick();
            part.Dispose(); part = Timings.MeasureCapture("Sons.Gameplay.Net");
            GameplayNet.Tick(Environment.TickCount64);
            GameplayClaims.Tick(Environment.TickCount64);
            part.Dispose();
        }
    }

    /// <summary>The end-of-frame batch: everything recorded this frame reaches its subscribers here.</summary>
    internal static void LateTick()
    {
        using (Timings.MeasureCapture("Sons.GameplayEvents"))
        {
            RemoteFeeders.Confirm();
            GameplayEvents.Flush();
        }
        if (!_installed) return;
        WeaponBrass.Frame();
        Combat.CombatHooks.Tick();
        try
        {
            Combat.MeleeGuard.Tick();
        }
        catch (Exception error) { ReportHandler("melee guard", error); }
    }

    internal static void ReportHandler(string area, Exception error)
    {
        var key = area + ":" + error.TargetSite?.DeclaringType?.FullName;
        if (!ReportedHandlers.Add(key)) return;
        RuntimeEntryPoint.LogSource?.LogWarning("Gameplay " + area + ": a handler failed (" + error.GetType().Name + ": " + error.Message
            + "); further failures from it are not logged.\n" + error.StackTrace);
    }

    private static void OnSaveLifecycle(SaveLifecycleEvent e)
    {
        if (e.Operation != "Save" || e.Phase != "Before" || e.SavePlayerOnly == true) return;
        StoreDocuments.BeforeSave();
        WorldTrees.BeforeSave();
    }

    private static void OnScene(SceneEvent scene)
    {
        if (scene.Phase != "Loaded" || scene.SceneKind is not (SceneKind.Title or SceneKind.Loading)) return;
        StoreDocuments.Unload();
        GameplayEvents.Clear();
        GameplayGate.Reset();
        GameClock.Reset();
        GameplayFeeders.ResetMovement();
        RemoteFeeders.Reset();
        CompanionCommands.Reset();
        GameplayClaims.Reset();
        Codex.Reset();
        Objectives.Reset();
        if (scene.SceneKind == SceneKind.Loading)
        {
            Codex.Warm();
            Objectives.Warm();
            Localization.Strings.ReadAll();
        }
        HudBanner.Reset();
        Effects.Reset();
        StandingProviders.Reset();
        ServerPlayerEnvironment.Reset();
        WaterRuntime.Reset();
        PlayerModifiers.ResetNative();
        RuleValues.Reset(scene.SceneKind == SceneKind.Title);
    }

    private static void OnAnswered(IntentAnswer answer)
    {
        if (answer.Accepted || answer.ModId != GameplayNet.LoaderModule || answer.Name != RuleValues.IntentName) return;
        RuntimeEntryPoint.LogSource?.LogInfo("Rules: the server refused the change: " + answer.Reason);
        RuleValues.Toast(answer.Reason ?? LocalizationStartup.Text["rules.refused"], "rules/refused");
    }

    private static void RegisterCommands()
    {
        Command("gameplay.events", "gameplay.events tail [n]: the newest gameplay events with their frame, oldest first (default 20).", Events);
        Command("gameplay.gate", "gameplay.gate: what holds gameplay still for the local player and the world.", _ => Lines(GameplayGate.Lines()));
        ServerHosting.RegisterCommand("gameplay.records", "gameplay.records dump [mod] | budget | compact <mod> <game hours>: the gameplay "
            + "records as they would be saved now; compact summarizes players unseen that long at once (server or desktop console, "
            + "for checking compaction).", Records);
        Command("gameplay.defs", "gameplay.defs [reload]: definition kinds, problems and the network digest; reload reads the files again.", Defs);
        Command("gameplay.net", "gameplay.net: NetState keys and the Modstoke peers they reach.", _ => Lines(GameplayNet.Lines()));
        Command("gameplay.remote", "gameplay.remote: the joined players a server samples, with their last move and gate.", _ => Lines(RemoteFeeders.Lines()));
        ServerHosting.RegisterCommand("gameplay.claims", "gameplay.claims [forge]: the kinds of client claims taken here and per player; "
            + "forge sends claims the server must refuse (a joined client's desktop or in-game console).", Claims);
        Command("gameplay.codex", "gameplay.codex [steamId] | unlock <mod:entry> [steamId]: a player's codex entries; unlock one for testing "
            + "(authority only, logged).", Codex.Command);
        Command("gameplay.hud", "gameplay.hud [profile <Immersive|Field|Full>]: the HUD's context, profile and widgets; set the profile for "
            + "this session.", HudComposer.Command);
        Command("gameplay.effects", "gameplay.effects list | apply <mod:effect> | apply <Channel> <value> [game minutes] | clear, then [steamId]: "
            + "a player's effects; apply and clear work on the authority and are logged.", Effects.Command);
        Command("gameplay.modifiers", "gameplay.modifiers: this machine's player's modified channels with their game fields, thermal providers, "
            + "stats and the environment the authority samples.", _ => Lines(PlayerModifiers.Lines().Concat(ThermalProviders.Lines())
            .Concat(Stats.Lines()).Concat(ServerPlayerEnvironment.Lines())));
        Command("rules.list", "rules.list: every world rule with its value, and the preset.", _ => Lines(RuleLines()));
        Command("rules.set", "rules.set <rule> <value>: change a world rule. A client asks the server, which checks its role.", SetRule);
        Command("rules.preset", "rules.preset <Vanilla|Story|Standard|Hard|Hardcore>: apply a preset to every Modstoke rule.", ApplyPreset);
    }

    private static void Command(string name, string description, Func<string[], ServerHostReply> run)
    {
        ServerHosting.RegisterCommand(name, description, request =>
            run(request.Arguments.Split((char[])null, StringSplitOptions.RemoveEmptyEntries)));
    }

    private static ServerHostReply Lines(IEnumerable<string> lines) => ServerHostReply.Ok(null, string.Join("\n", lines));

    private static ServerHostReply Events(string[] args)
    {
        if (args.Length == 0 || args[0] != "tail")
            return ServerHostReply.Fail("invalid-arguments", "gameplay.events tail [n]");
        var count = args.Length > 1 && int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? Math.Clamp(n, 1, 512) : 20;
        var events = new GameplayEvent[count];
        var copied = GameplayEvents.CopyRecent(events);
        var state = GameplayEvents.State;
        var lines = new List<string> { "frame " + Time.frameCount + ", " + state.Bridges + " native bridges, " + state.Published + " published, "
            + state.Dropped + " dropped" };
        for (var i = 0; i < copied; i++)
            lines.Add("f" + events[i].Frame + " h" + events[i].GameHours.ToString("0.00", CultureInfo.InvariantCulture) + " " + events[i]);
        return Lines(lines);
    }

    private static ServerHostReply Records(ServerHostRequest request)
    {
        var args = request.Arguments.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        if (args.Length > 0 && args[0] == "budget")
            return Lines(StoreDocuments.Documents.Select(d => d.ModId).Distinct().SelectMany(mod =>
            {
                var budget = GameplayStore.Budget(mod);
                return StoreDocuments.Documents.Where(d => d.ModId == mod)
                    .Select(d => "  " + d.Key + " " + d.SavedBytes + " bytes saved" + (d.SavedParts > 0
                        ? " in " + d.SavedParts + " parts (generation " + d.SavedGeneration + ")" : " whole"))
                    .Prepend(mod + " " + budget.UsedBytes + " / " + budget.AllowedBytes + " bytes" + (budget.Over ? " (over)" : ""));
            }).Prepend("route " + GameplayStore.Route));
        if (args.Length > 0 && args[0] == "compact") return Compact(request, args);
        if (args.Length == 0 || args[0] != "dump") return ServerHostReply.Fail("invalid-arguments", "gameplay.records dump [mod] | budget | compact <mod> <game hours>");
        return Lines(StoreDocuments.Dump(args.Length > 1 ? args[1] : null).Prepend("route " + GameplayStore.Route));
    }

    // Summaries normally wait for a save over budget and 60 unseen game days; this runs one now so a test world can
    // show it. The next save writes the result.
    private static ServerHostReply Compact(ServerHostRequest request, string[] args)
    {
        if (request.Origin is not ("stdin" or "tcp" or "pipe"))
            return ServerHostReply.Fail("unavailable", "Compaction is checked from the server or desktop console.");
        if (args.Length != 3 || !double.TryParse(args[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var hours) || !(hours >= 0))
            return ServerHostReply.Fail("invalid-arguments", "gameplay.records compact <mod> <game hours unseen>");
        var compacted = StoreDocuments.Documents.Where(d => d.ModId == args[1]).Count(d => d.Compact(hours));
        RuntimeEntryPoint.LogSource?.LogInfo("Gameplay records: " + args[1] + " compacted from the console (unseen " + args[2] + " game hours): "
            + compacted + " document(s) changed.");
        return ServerHostReply.Ok(null, args[1] + ": " + compacted + " document(s) summarized; they are written at the next save.");
    }

    private static ServerHostReply Claims(ServerHostRequest request)
    {
        if (request.Arguments.Trim() != "forge") return Lines(GameplayClaims.Lines());
        if (request.Origin is not ("pipe" or "game"))
            return ServerHostReply.Fail("unavailable", "Forged claims are sent from a joined client's desktop or in-game console.");
        return GameplayClaims.SendForged()
            ? ServerHostReply.Ok(null, "Sent claims no honest client sends; the server should refuse them and log the refusal.")
            : ServerHostReply.Fail("unavailable", "Not joined to a Modstoke server.");
    }

    private static ServerHostReply Defs(string[] args)
    {
        if (args.Length > 0 && args[0] == "reload")
        {
            var result = Definitions.Reload();
            return Lines(Definitions.Lines().Prepend("reloaded: " + result.Loaded + " loaded, " + result.Problems + " problem(s)"));
        }
        return Lines(Definitions.Lines());
    }

    private static IEnumerable<string> RuleLines()
    {
        yield return "preset " + WorldRules.Preset + (WorldRules.Preset == Preset.Custom ? " (from " + WorldRules.BasePreset + ")" : "")
            + (RuleValues.NeedsChoice ? ", waiting for the host to choose" : "");
        foreach (var def in WorldRules.Rules)
            yield return def.Id + " = " + WorldRules.Get(def.Id) + "  [" + string.Join("|", def.Choices) + "] " + def.When;
    }

    private static ServerHostReply SetRule(string[] args)
    {
        if (args.Length != 2) return ServerHostReply.Fail("invalid-arguments", "rules.set <rule> <value>");
        var result = WorldRules.TrySet(args[0], args[1], Actor());
        return result.Succeeded ? ServerHostReply.Ok(null, args[0] + ": " + result.Status)
            : ServerHostReply.Fail("refused", result.Reason ?? result.Status.ToString());
    }

    private static ServerHostReply ApplyPreset(string[] args)
    {
        if (args.Length != 1 || !Enum.TryParse<Preset>(args[0], true, out var preset))
            return ServerHostReply.Fail("invalid-arguments", "rules.preset <Vanilla|Story|Standard|Hard|Hardcore>");
        var result = WorldRules.TryApplyPreset(preset, Actor());
        return result.Succeeded ? ServerHostReply.Ok(null, "preset " + preset + ": " + result.Status)
            : ServerHostReply.Fail("refused", result.Reason ?? result.Status.ToString());
    }

    // The console speaks for whoever runs it: the host on an authority, the player on a client (the server checks).
    private static RuleActor Actor() => GameplayAuthority.IsDedicated
        ? new RuleActor(RuleActorKind.Console, default, null) : RuleActor.Host;

    private static MenuContentSnapshot CreateContent()
    {
        var sections = new List<MenuSectionSnapshot>
        {
            new("Authority", new[]
            {
                Row("Mode", GameplayAuthority.Mode.ToString(), "INFO", "Offline is single player; Server and Client are multiplayer."),
                Row("Local player", GameplayAuthority.TryGetLocalKey(out var key) ? key.ToString() : "none", "INFO",
                    "The local Steam account every record and event is keyed by."),
                Row("Gate", GameplayGate.Describe(GameplayGate.Local), GameplayGate.Local == GateReason.None ? "READY" : "INFO",
                    "What holds gameplay systems still for the local player."),
                Row("Game time", GameClock.IsRunning ? "day " + GameClock.Day + ", " + GameClock.HourOfDay.ToString("0.0", CultureInfo.InvariantCulture) + " h" : "stopped",
                    "INFO", "The world's clock as gameplay systems step it.")
            }),
            new("Events", new[]
            {
                Row("Native bridges", GameplayEvents.State.Bridges.ToString(CultureInfo.InvariantCulture), GameplayEvents.State.Bridges > 0 ? "READY" : "CHECK",
                    "Game events the bus listens to."),
                Row("Published", GameplayEvents.State.Published.ToString(CultureInfo.InvariantCulture), "INFO", "Events recorded since the game started."),
                Row("Handler failures", GameplayEvents.State.HandlerFailures.ToString(CultureInfo.InvariantCulture),
                    GameplayEvents.State.HandlerFailures > 0 ? "CHECK" : "INFO", "Subscribers that threw; each is logged once."),
                Row("Combat evidence", CombatEvidence.Hurt + " hurt, " + CombatEvidence.Killed + " killed", "INFO", "Player hits on NPCs seen on this authority."),
                Row("Joined players", RemoteFeeders.Published.ToString(CultureInfo.InvariantCulture) + " observed", "INFO",
                    "What this server saw its joined players do: trees, builds, pickups, revives, Kelvin's orders, sleep, days, deaths and movement.")
            }),
            new("Records", StoreDocuments.Documents.Select(d => Row(d.Key, d.State + ", " + d.SavedBytes + " bytes saved",
                d.IsReadOnly ? "CHECK" : "INFO", "Version " + d.Version + (d.Dirty ? "; changes wait for the next save." : ".")))
                .Prepend(Row("Route", GameplayStore.Route.ToString(), "INFO", "Where gameplay records live in this session.")).ToArray()),
            new("Definitions", Definitions.Problems.Select(p => Row(p.File, p.Reason, "FAILED", p.Id != null ? p.Id : "The file was skipped; the others loaded."))
                .Prepend(Row("Network digest", Definitions.NetworkDigest, "INFO", "Equal on both sides when networked definitions match.")).ToArray()),
            new("Rules", new[]
            {
                Row("Preset", WorldRules.Preset.ToString(), "INFO", RuleValues.NeedsChoice
                    ? "This world predates Modstoke rules and stays Vanilla until the host picks a preset." : "The world's preset."),
                Row("Modstoke rules", WorldRules.Modstoke.Count().ToString(CultureInfo.InvariantCulture), "INFO", "Rules registered by mods."),
                Row("Network", NetState.IsConnected ? GameplayNet.PeerCount + " Modstoke peer(s)" : "not connected", "INFO",
                    "Modstoke players receiving world rules and other NetState keys.")
            }),
            new("Codex and HUD", new[]
            {
                Row("Codex", Codex.Entries.Count == 0 ? "no entries" : Codex.Found + " of " + Codex.Entries.Count + " found here",
                    Codex.Entries.Count > 0 ? "READY" : "INFO", "Entries mods define, unlocked per player from what they saw."),
                Row("HUD", HudComposer.Count + " widget(s), " + HudComposer.Context + ", " + HudComposer.Profile, "INFO",
                    "Mods' HUD widgets and what the HUD shows for now.")
            })
        };
        return new MenuContentSnapshot("Gameplay foundations", "Events, records, definitions, rules and replicated state.", sections);
    }

    private static MenuRowSnapshot Row(string label, string value, string status, string detail) => new(label, value, status, detail);

    private sealed class Provider : IMenuContentProvider
    {
        public string Id => ProviderId;
        public string DisplayName => "Sons Gameplay";
        public string Kind => MenuProviderKinds.Status;
        public int Priority => 724;
        public string Source => "Modstoke Loader";
        public string Description => "Gameplay foundations: events, records, definitions and rules.";
        public bool RequiresAuthorization => false;
        public bool Enabled => true;
        public MenuContentSnapshot CreateContent() => GameplayRuntime.CreateContent();
    }
}
