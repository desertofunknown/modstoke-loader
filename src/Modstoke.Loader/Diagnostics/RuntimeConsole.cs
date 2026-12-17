// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Linq;
using Modstoke.Diagnostics;
using Modstoke.Sons;

namespace Modstoke.Loader
{
    internal static class RuntimeConsole
    {
        private static readonly Dictionary<string, (string Provider, string Command)> Routes = new(StringComparer.Ordinal);
        private static readonly HashSet<string> Unlisted = new(StringComparer.Ordinal);
        private static readonly char[] NameBreaks = { ' ', '\t', '\r', '\n', '\0' };
        private static int _ownerThread;
        private static long _nextCatalog;
        private static long _catalogExpires;
        private static long _nextSignature;
        private static IReadOnlyList<MenuProviderSnapshot> _catalogProviders;
        private static ModInventoryState _catalogInventory;
        private static long _catalogContentRevision;
        private static int _catalogSignature;
        private static bool _stopped;

        internal static void Initialize()
        {
            _ownerThread = Environment.CurrentManagedThreadId;
            LogBench.Register();
            RefreshCatalog();
            if (Host.IsServer)
                ServerConsoleInput.Start();
        }

        internal static void Update()
        {
            if (_stopped || _ownerThread == 0 || Environment.CurrentManagedThreadId != _ownerThread) return;
            LogBench.Step();
            if (Environment.TickCount64 >= _nextCatalog) RefreshCatalog();
            // Bound work per frame, including providers that enqueue another command from their callback.
            for (int i = 0; i < 4 && ConsoleHub.TryTake(out var submission); i++)
                Execute(submission);
        }

        // The catalog is republished only when the registry, a provider's content revision, the inventory or
        // the listed commands change, with a slow fallback for anything the signature misses.
        private static void RefreshCatalog()
        {
            var now = Environment.TickCount64;
            _nextCatalog = now + 2000;
            var providers = MenuRegistry.Snapshot();
            var inventory = LoaderState.CurrentInventory;
            long contentRevision = 0;
            for (int i = 0; i < providers.Count; i++)
                contentRevision = Math.Max(contentRevision, MenuRegistry.GetContentRevision(providers[i].Id));
            bool unchanged = now < _catalogExpires && ReferenceEquals(providers, _catalogProviders)
                && ReferenceEquals(inventory, _catalogInventory) && contentRevision == _catalogContentRevision;
            // The signature asks every provider for its commands, 35 KB of snapshots each time; with nothing else
            // changed it runs every ten seconds instead of every two.
            if (unchanged && now < _nextSignature) return;
            _nextSignature = now + 10000;
            var signature = CommandSignature(providers);
            if (unchanged && signature == _catalogSignature)
                return;

            _catalogExpires = now + 30000;
            _catalogProviders = providers;
            _catalogInventory = inventory;
            _catalogContentRevision = contentRevision;
            _catalogSignature = signature;
            PublishCatalog(providers, inventory);
        }

        // Providers rarely report content changes, so commands that become available are noticed here.
        private static int CommandSignature(IReadOnlyList<MenuProviderSnapshot> providers)
        {
            var hash = new HashCode();
            foreach (var provider in providers)
            {
                if (!provider.HasCommands || !MenuRegistry.TryGetProviderCommands(provider.Id, out var snapshot)) continue;
                hash.Add(provider.Id);
                hash.Add(provider.Enabled);
                hash.Add(provider.RequiresAuthorization);
                hash.Add(MenuRegistry.AcceptsArguments(provider.Id));
                foreach (var command in snapshot.Commands)
                {
                    hash.Add(command.Id);
                    hash.Add(command.DisplayName);
                    hash.Add(command.Description);
                    hash.Add(command.Enabled);
                    hash.Add(command.RequiresConfirmation);
                }
            }
            return hash.ToHashCode();
        }

        private static void PublishCatalog(IReadOnlyList<MenuProviderSnapshot> providers, ModInventoryState inventory)
        {
            var commands = new List<ConsoleCommandInfo>
            {
                new("help", "Show console usage and the available commands.", true, false),
                new("status", "Show the current Loader status.", true, false),
                new("mods", "List the currently discovered mods and their status.", true, false),
                new("desktop", "Open the desktop console window.", true, false),
                new("boltwidths", "Report the bit width of each networked item-id field (writes UserData/bolt-widths.txt).", true, false),
                new("crafting", "crafting check: ask the crafting mat which recipe each mod recipe's ingredients would make.", true, false, true),
                new("frontend", "frontend open custom|host: open the custom game or host page over the title; \"frontend show <tab> [row]\" shows a tab and row of it; \"frontend close\" closes the top screen (desktop console).", true, false, true),
                new("language", "Show the language in use; \"language reload\" reads language files again.", true, false, true),
                new("wakeup", "Show where a first death here would wake the player, the wake-up spots the game has loaded, and any wake-up under way.", true, false),
                new("narration", "Show menu narration's setting, voice and last lines read; \"narration say <text>\" reads a line aloud, \"narration look\" shows what looking reads now and the game's interaction marks near the view.", true, false, true),
                new("sounds", "The game's sound events: \"sounds events [text]\" writes every path to the Diagnostics folder in UserData, \"sounds heard [seconds]\" records each new sound heard with its distance and direction, \"sounds output [mono|stereo [balance]]\" shows or sets the output mix with each speaker's level.", true, false, true),
                new("safestart", "Show how the last run ended and whether this start left mods out; \"safestart off\" turns those mods off, \"safestart keep\" loads them again next start.", true, false, true),
                new("photo", "photo open | close | shoot [screen|4k|...] | proof [size] (kept out of Pictures and Steam) | world [time 18:30|weather rain|clouds 0.6|fog 0.4|reset] | camera [eye|held|at x y z] [heading pitch metres mm] | status: drive photo mode and report its last photo.", true, false, true)
            };
            commands.AddRange(HostCommands.Catalog());
            Routes.Clear();
            // A short prefix is listed only while exactly one provider claims it and no provider has it as its id.
            var prefixes = providers.Select(provider => (provider.Id, Prefix: MenuRegistry.GetConsolePrefix(provider.Id)))
                .Where(entry => entry.Prefix != null).GroupBy(entry => entry.Prefix, StringComparer.Ordinal)
                .Where(group => group.Count() == 1 && providers.All(provider =>
                    !string.Equals(provider.Id, group.Key, StringComparison.OrdinalIgnoreCase)))
                .ToDictionary(group => group.Single().Id, group => group.Key, StringComparer.Ordinal);
            foreach (var provider in providers)
            {
                if (!provider.HasCommands || !MenuRegistry.TryGetProviderCommands(provider.Id, out var snapshot)) continue;
                var acceptsArguments = MenuRegistry.AcceptsArguments(provider.Id);
                prefixes.TryGetValue(provider.Id, out var prefix);
                foreach (var command in snapshot.Commands)
                {
                    if (commands.Count >= 512) break;
                    string fullName = provider.Id + "/" + command.Id;
                    var route = (provider.Id, command.Id);
                    var routedFullName = IsConsoleName(fullName) && Routes.TryAdd(fullName, route);
                    string shortName = prefix == null ? null : prefix + "/" + command.Id;
                    string name = shortName != null && IsConsoleName(shortName) && Routes.TryAdd(shortName, route)
                        ? shortName : routedFullName ? fullName : null;
                    if (name == null)
                    {
                        if (Unlisted.Add(fullName))
                            RuntimeEntryPoint.LogSource?.LogWarning("Console command \"" + ConsoleHub.Bound(fullName, 96)
                                + "\" is not listed: its name has a space, exceeds 256 characters or is already taken.");
                        continue;
                    }
                    commands.Add(new ConsoleCommandInfo(name, command.DisplayName + " — " + command.Description
                        + (provider.RequiresAuthorization ? " (Provider authorization required.)" : ""),
                        provider.Enabled && command.Enabled, command.RequiresConfirmation, acceptsArguments));
                }
                if (commands.Count >= 512) break;
            }
            var mods = (inventory?.Entries ?? Array.Empty<ModInventoryEntry>()).Select(entry =>
                ModNames.Label(entry.DisplayName, entry.Version) + (string.IsNullOrWhiteSpace(entry.Status) ? "" : " · " + entry.Status));
            string summary = ModNames.Label("Modstoke", RuntimeEntryPoint.Version) + " · "
                + (inventory == null ? "Mod discovery is pending." : inventory.Summary.Total
                    + (inventory.Summary.Total == 1 ? " discovered entry, " : " discovered entries, ")
                    + inventory.Summary.Hosted + " hosted, " + inventory.Summary.Libraries
                    + (inventory.Summary.Libraries == 1 ? " library." : " libraries."));
            ConsoleHub.SetRuntime(summary, mods, commands);
        }

        private static void Execute(ConsoleSubmission submission)
        {
            try
            {
                if (HostCommands.TryExecute(submission)) return;
                var text = submission.Command;
                if (text == "desktop")
                {
                    bool opened = ConsoleHost.TryOpenDesktop(out var detail);
                    Report(submission, opened ? "Info" : "Warning", detail);
                    return;
                }
                if (text == "crafting")
                {
                    var arguments = submission.Arguments.Trim();
                    var desktop = submission.Origin == ConsoleOrigin.DesktopConsole;
                    var turnCog = arguments.StartsWith("try ", StringComparison.Ordinal);
                    var named = turnCog || arguments.StartsWith("lay ", StringComparison.Ordinal) ? arguments[4..].Trim() : "";
                    var itemIds = new List<int>();
                    foreach (var word in named.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                        if (int.TryParse(word, out var itemId)) itemIds.Add(itemId);
                        else { itemIds.Clear(); break; }
                    Report(submission, "Info", arguments == "check" ? CraftingRecipeRegistration.Check()
                        : desktop && arguments == "places" ? CraftingRecipeRegistration.Places()
                        : desktop && arguments == "mat" ? CraftingRecipeRegistration.MatState()
                        : desktop && arguments == "cog" ? CraftingRecipeRegistration.Cog()
                        : desktop && arguments.StartsWith("hover ", StringComparison.Ordinal) ? CraftingRecipeRegistration.Hover(arguments[6..].Trim())
                        : desktop && arguments.StartsWith("stock ", StringComparison.Ordinal)
                            ? CraftingRecipeRegistration.Stock(arguments[6..].Trim())
                        : desktop && itemIds.Count > 0 ? CraftingRecipeRegistration.TryCraftItems(itemIds, turnCog)
                        : desktop && named.Length > 0 ? CraftingRecipeRegistration.TryCraft(named, turnCog)
                            : "Usage: crafting check | crafting mat|places|cog | crafting hover <item id>|info|off | crafting stock|lay|try <mod:key> | crafting lay|try <item id> ... (all but check: desktop console)");
                    return;
                }
                if (text == "wakeup")
                {
                    Report(submission, "Info", DeathWakeup.Report());
                    return;
                }
                if (text == "boltwidths")
                {
                    Report(submission, "Info", BoltWidths.Run());
                    return;
                }
                if (text == "language" || text.StartsWith("language ", StringComparison.Ordinal))
                {
                    Report(submission, "Info", LocalizationStartup.RunCommand(text.Substring("language".Length)));
                    return;
                }
                if (text == "frontend")
                {
                    Report(submission, "Info", submission.Origin == ConsoleOrigin.DesktopConsole ? FrontEnd.RunCommand(submission.Arguments)
                        : "frontend: desktop console only.");
                    return;
                }
                if (text == "narration")
                {
                    Report(submission, "Info", Narration.RunCommand(submission.Arguments));
                    return;
                }
                if (text == "sounds")
                {
                    Report(submission, "Info", global::Modstoke.Sons.GameSounds.RunCommand(submission.Arguments));
                    return;
                }
                if (text == "photo")
                {
                    Report(submission, "Info", PhotoSession.RunCommand(submission.Arguments));
                    return;
                }
                if (text == "safestart")
                {
                    Report(submission, "Info", HostRun.RunCommand(submission.Arguments));
                    return;
                }
                if (text == "steamrules" || text.StartsWith("steamrules ", StringComparison.Ordinal))
                {
                    Report(submission, "Info", SteamRulesProbe.Run(text.Substring("steamrules".Length)));
                    return;
                }
                if (text is "help" or "status" or "mods")
                {
                    var state = ConsoleHub.Read(long.MaxValue, 1);
                    string detail = text == "status" ? state.Summary
                        : text == "mods" ? string.Join(Environment.NewLine, state.Mods)
                        : submission.Origin == ConsoleOrigin.ServerConsole ? ServerHelp(state.Commands)
                        : "Select an exact name from Commands, then submit it in either view. "
                            + state.Commands.Length + " commands are listed. Confirm actions only when prompted. "
                            + "Commands run on the game thread; providers retain their own authorization rules.";
                    Report(submission, "Info", string.IsNullOrEmpty(detail) ? "No mods have been discovered yet." : detail);
                    return;
                }
                if (!Routes.TryGetValue(text, out var route)
                    || !MenuRegistry.TryGetProviderCommands(route.Provider, out var current))
                {
                    Report(submission, "Warning", "Unknown or unavailable command. Select an exact name from Commands.",
                        unknown: true);
                    return;
                }
                var command = current.Commands.FirstOrDefault(value => string.Equals(value.Id, route.Command, StringComparison.Ordinal));
                if (command == null || !command.Enabled)
                {
                    Report(submission, "Warning", "That command is no longer available.");
                    return;
                }
                if (command.RequiresConfirmation && !submission.Confirmed)
                {
                    Report(submission, "Warning", submission.Origin == ConsoleOrigin.ServerConsole
                        ? "That command requires confirmation: run it again as \"confirm " + text
                            + (submission.Arguments.Length == 0 ? "" : " " + submission.Arguments) + "\"."
                        : "That command requires explicit confirmation in the console view.");
                    return;
                }
                var invocation = new CommandInvocation(OriginOf(submission.Origin), submission.Arguments,
                    submission.Confirmed);
                bool invoked = MenuRegistry.TryInvokeProviderCommand(route.Provider, route.Command, invocation,
                    out var result);
                Report(submission, invoked ? "Info" : "Warning",
                    command.DisplayName + ": " + (result?.Detail ?? (invoked ? "Completed." : "Not invoked.")));
                // A command can change what its provider offers without notifying the registry.
                _nextCatalog = 0;
                _catalogExpires = 0;
            }
            catch (Exception error)
            {
                Report(submission, "Error", "Command failed: " + error);
            }
        }

        // Names are typed as the first word of a console line.
        private static bool IsConsoleName(string name) =>
            name.Length <= 256 && name.IndexOfAny(NameBreaks) < 0;

        private static CommandOrigin OriginOf(ConsoleOrigin origin) => origin switch
        {
            ConsoleOrigin.InGameConsole => CommandOrigin.InGameConsole,
            ConsoleOrigin.DesktopConsole => CommandOrigin.DesktopConsole,
            ConsoleOrigin.ServerConsole => CommandOrigin.ServerConsole,
            _ => CommandOrigin.OtherMod
        };

        private static string ServerHelp(ConsoleCommandInfo[] commands) =>
            "Type a command name, optionally followed by arguments. Prefix \"confirm \" to run a command that asks"
            + " for confirmation. Start a line with \"#<id> \" or add --json for a one-line \"@modstoke\" JSON reply."
            + Environment.NewLine + string.Join(Environment.NewLine, commands.Select(command =>
                command.Name + (command.Enabled ? "" : " (unavailable)") + " — " + command.Description));

        internal static void Report(ConsoleSubmission submission, string level, string text, bool unknown = false)
        {
            ReportHuman(submission, level, text);
            if (!HostOutput.WantsReply(submission))
                return;
            if (level == "Info")
                HostOutput.Reply(submission, true, new { text, level });
            else
                HostOutput.Reply(submission, false,
                    new { error = unknown ? "unknown-command" : "failed", detail = text, level });
        }

        // Server console results go through the log so they print in the server's own window; the console
        // listener copies log lines into the hub for the other views.
        internal static void ReportHuman(ConsoleSubmission submission, string level, string text)
        {
            var log = RuntimeEntryPoint.LogSource;
            if (submission.Origin != ConsoleOrigin.ServerConsole || log == null)
            {
                ConsoleHub.Append(level, "Commands", text);
                return;
            }
            if (level == "Info") log.LogMessage(text);
            else if (level == "Warning") log.LogWarning(text);
            else log.LogError(text);
        }

        internal static void Shutdown()
        {
            _stopped = true;
            ServerConsoleInput.Stop();
            ConsoleHub.StopCommands("Closing", "The game is shutting down. Final logs remain available in the desktop window.");
        }
    }
}
