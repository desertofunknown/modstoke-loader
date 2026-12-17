// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

namespace Modstoke.Loader
{
    /// <summary>
    /// The Accessibility tab's own settings, for every Modstoke screen: narration, reduced motion and high contrast.
    /// Kept in the Loader settings and read when the menus measure the screen and whenever one changes.
    /// </summary>
    internal static class Access
    {
        private static bool _read;

        /// <summary>Focus moves without gliding, text keeps still and screens fade in place.</summary>
        internal static bool ReducedMotion { get; private set; }

        /// <summary>Deeper veils, brighter secondary text, firmer lines and surfaces.</summary>
        internal static bool HighContrast { get; private set; }

        /// <summary>A Windows voice reads the menus aloud.</summary>
        internal static bool Narration { get; private set; }

        /// <summary>After an item's name and value, narration reads what it does.</summary>
        internal static bool NarrateDetails { get; private set; }

        /// <summary>While narration is on, the game's messages and banners are read as they come up in play.</summary>
        internal static bool NarrateMessages { get; private set; }

        /// <summary>While narration is on, what the player looks at in play is read: the thing the interact key would take.</summary>
        internal static bool NarrateLook { get; private set; }

        /// <summary>Windows' speech rate for narration, -10 to 10.</summary>
        internal static int NarrationRate { get; private set; }

        internal static void Read()
        {
            _read = true;
            ReducedMotion = RuntimePreferences.ReadBoolean("reduceMotion", false);
            HighContrast = RuntimePreferences.ReadBoolean("highContrast", false);
            Narration = RuntimePreferences.ReadBoolean("narration", false);
            NarrateDetails = RuntimePreferences.ReadBoolean("narrationDetails", true);
            NarrateMessages = RuntimePreferences.ReadBoolean("narrationMessages", true);
            NarrateLook = RuntimePreferences.ReadBoolean("narrationLook", true);
            NarrationRate = RuntimePreferences.ReadText("narrationSpeed", "normal") switch
            {
                "slow" => -3,
                "fast" => 3,
                "fastest" => 6,
                _ => 0
            };
        }

        /// <summary>Reads the settings once, for the first screen built this session.</summary>
        internal static void Ensure()
        {
            if (!_read) Read();
        }

        /// <summary>A setting changed; one that changes how screens are drawn builds every screen again.</summary>
        internal static void Changed()
        {
            var contrast = HighContrast;
            Read();
            if (contrast != HighContrast) FrontEnd.ScaleChanged();
        }
    }
}
