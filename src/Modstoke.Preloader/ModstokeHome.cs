// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.IO;
using BepInEx;

namespace Modstoke.Preloader;

// The folder that holds Modstoke's own Modstoke\, BepInEx\ and dotnet\ folders, as the Bootstrap found it: the game
// folder for an installed copy, or the Modstoke home the runner started the game from.
internal static class ModstokeHome
{
    internal static string Directory
    {
        get
        {
            var home = Environment.GetEnvironmentVariable("MODSTOKE_HOME");
            if (!string.IsNullOrWhiteSpace(home) && System.IO.Directory.Exists(home))
                return Path.GetFullPath(home);
            return Paths.GameRootPath;
        }
    }
}
