// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.IO;

namespace Modstoke.Sons
{
    /// <summary>
    /// Where the files mods keep for a save slot live, and which copy of the slot's world they go with. For a slot the
    /// game names Saves/profile/kind/id, each mod keeps them under Slots/profile/kind/id in its folder, with
    /// world.sha256: the hash of the slot's SaveData.zip when they were last written. Older Loaders kept them under
    /// Slots/id, which slots of two kinds or profiles could share; that folder is read until the slot's own one exists,
    /// and its files move into the new one the first time it is made.
    /// </summary>
    internal static class SaveSidecars
    {
        private const string SlotsFolder = "Slots";
        private const string RecordFile = "world.sha256";

        /// <summary>The slot's own folder in a mod's folder, or null for a folder the game doesn't name as a slot.</summary>
        internal static string Folder(string modDirectory, string slotDirectory)
        {
            if (string.IsNullOrEmpty(modDirectory) || !SaveHistoryStore.TrySlot(slotDirectory, out var profile, out var kind, out var id))
                return null;
            return Path.Combine(modDirectory, SlotsFolder, SaveData.NormalizeModId(profile), kind, id);
        }

        /// <summary>The folder older Loaders used for the slot, named by its folder name alone.</summary>
        internal static string Legacy(string modDirectory, string slotDirectory)
            => Path.Combine(modDirectory, SlotsFolder, SaveData.NormalizeModId(Path.GetFileName(SaveHistoryStore.Normalize(slotDirectory))));

        /// <summary>The folder a mod's files for the slot are read from: its own once it exists, else the older one.</summary>
        internal static string ReadFolder(string modDirectory, string slotDirectory)
        {
            var own = Folder(modDirectory, slotDirectory);
            return own != null && Directory.Exists(own) ? own : Legacy(modDirectory, slotDirectory);
        }

        /// <summary>
        /// The slot's own folder, made if needed, ready to be written. A new one first takes the files of the older
        /// folder, which stays as it was. Null for a folder the game doesn't name as a slot.
        /// </summary>
        internal static string Prepare(string modDirectory, string slotDirectory)
        {
            var own = Folder(modDirectory, slotDirectory);
            if (own == null || Directory.Exists(own))
                return own;
            var legacy = Legacy(modDirectory, slotDirectory);
            var incoming = own + ".incoming-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(incoming);
            try
            {
                if (Directory.Exists(legacy))
                    foreach (var file in Directory.GetFiles(legacy, "*.json"))
                        File.Copy(file, Path.Combine(incoming, Path.GetFileName(file)));
                // Whole or not at all: a folder that exists is the only one read from then on.
                Directory.Move(incoming, own);
            }
            catch (IOException) when (Directory.Exists(own))
            {
                // Another save made it first.
            }
            finally
            {
                if (Directory.Exists(incoming))
                    Directory.Delete(incoming, true);
            }
            return own;
        }

        /// <summary>The hash of the world the folder's files were last written with, or null when none was recorded.</summary>
        internal static string Recorded(string folder)
        {
            try
            {
                var hash = File.ReadAllText(Path.Combine(folder, RecordFile)).Trim();
                return hash.Length == 64 ? hash : null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>Notes that the folder's files go with the world whose SaveData.zip has this hash.</summary>
        internal static void Record(string folder, string archiveHash)
        {
            var path = Path.Combine(folder, RecordFile);
            if (string.IsNullOrEmpty(archiveHash))
            {
                File.Delete(path);
                return;
            }
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, archiveHash);
            File.Move(temporary, path, true);
        }
    }
}
