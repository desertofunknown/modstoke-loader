// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;

namespace Modstoke.Loader
{
    /// <summary>
    /// The player's HUD profile on the Options screen's Gameplay tab, kept in the Loader's settings file. Immersive leaves
    /// the screen to toasts (and the watch, where Field Devices takes the game's vitals onto the wrist); Field shows what
    /// matters while it matters; Full shows it all.
    /// </summary>
    internal static class HudProfiles
    {
        private const string SectionId = "modstoke.hud", Key = "hudProfile";
        private static readonly string[] Choices = { "immersive", "field", "full" };

        internal static void Install()
        {
            if (GameBuild.IsDedicatedServer) return;
            HudComposer.Profile = Parse(RuntimePreferences.ReadText(Key, "field"));
            var text = LocalizationStartup.Text;
            ModOptions.TryAddSection(SectionId, OptionsPage.Gameplay, () => text["hud.section"], new OptionsSetting[]
            {
                new OptionsChoice("profile", () => text["hud.profile.name"], () => text["hud.profile.about"],
                    Array.ConvertAll(Choices, choice => (choice, (Func<string>)(() => text["hud.profile." + choice]))),
                    () => Choices[(int)HudComposer.Profile], Write, "field")
            });
        }

        private static void Write(string value)
        {
            var profile = Parse(value);
            if (!RuntimePreferences.WriteText(Key, Choices[(int)profile], out var error))
                RuntimeEntryPoint.LogSource?.LogWarning("HUD: the profile could not be saved: " + error);
            HudComposer.Profile = profile;
        }

        private static HudProfile Parse(string value) => Array.IndexOf(Choices, value) is var index and >= 0 ? (HudProfile)index : HudProfile.Field;
    }
}
