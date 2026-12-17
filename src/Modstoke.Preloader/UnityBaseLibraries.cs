// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper
// Adapted from BepInEx's Il2CppInteropManager.DownloadUnityAssemblies,
// Copyright (C) BepInEx contributors (upstream LGPL-2.1).

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using BepInEx.Logging;

namespace Modstoke.Preloader
{
    internal static class UnityBaseLibraries
    {
        // The archive's DLLs become code the game runs, so a known Unity version's archive must be exactly the one we
        // checked, whether it was downloaded or left in unity-libs. Every install we have holds this one for 2022.2.16.
        private static readonly Dictionary<string, string> KnownArchives = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["2022.2.16.zip"] = "2341EFC7635E0982E93C61680A8CE6C99DE2EA0E2AB1BC2785D44B1D2B7F838E",
        };

        internal static void EnsureAvailable(string directory, string source, ManualLogSource log)
        {
            if (string.IsNullOrEmpty(source))
                return;

            var destination = Path.GetFullPath(directory);
            RejectReparsePointAncestors(destination);
            var isWeb = Uri.TryCreate(source, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
            var fileName = Path.GetFileName(isWeb ? uri.AbsolutePath : source);
            if (string.IsNullOrEmpty(fileName) || fileName == "." || fileName == ".."
                || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new ArgumentException("Unity base libraries source must specify a valid archive filename.", nameof(source));
            var canDownload = isWeb && uri.Scheme == Uri.UriSchemeHttps;
            KnownArchives.TryGetValue(fileName, out var known);

            string downloadPath = null;
            try
            {
                using (var staged = new StagedDirectory(destination))
                {
                    var cachePath = Path.Combine(staged.StagingPath, fileName);
                    string archivePath = null;
                    var cached = Path.Combine(destination, fileName);
                    if (File.Exists(cached))
                    {
                        RejectReparsePointAncestors(cached);
                        File.Copy(cached, cachePath, overwrite: false);
                        if (known == null || IsKnown(cachePath, known))
                            archivePath = cachePath;
                        else if (!canDownload)
                            throw new InvalidDataException($"The Unity base libraries archive \"{cached}\" is not the one checked for this Unity version. Remove it, or set an https source to download it again.");
                        else
                        {
                            InteropGenerationDiagnostics.Log(LogLevel.Warning, $"The Unity base libraries archive \"{cached}\" is not the one checked for this Unity version; downloading it again.", source: log);
                            File.Delete(cachePath);
                        }
                    }

                    if (archivePath == null)
                    {
                        if (!canDownload)
                            throw new ArgumentException(isWeb
                                ? $"Unity base libraries are only downloaded over https, not from \"{source}\"."
                                : $"Unity base libraries source \"{source}\" is not an https URL and its archive does not exist locally. Place the archive in \"{destination}\" for offline use.", nameof(source));

                        InteropGenerationDiagnostics.Log(LogLevel.Message, $"Downloading unity base libraries from {source}", source: log);
                        var temporaryPath = Path.Combine(Path.GetTempPath(), "openacai-unity-" + Guid.NewGuid().ToString("N") + ".zip");
                        RejectReparsePointAncestors(Path.GetDirectoryName(temporaryPath));
                        using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            // Ownership starts only after CreateNew succeeds.
                            downloadPath = temporaryPath;
                            Download(uri, output);
                        }
                        if (known != null && !IsKnown(downloadPath, known))
                            throw new InvalidDataException($"The Unity base libraries downloaded from {source} are not the ones checked for this Unity version.");
                        if (known == null)
                            InteropGenerationDiagnostics.Log(LogLevel.Warning, $"No checked hash is known for {fileName}; using it as downloaded over https.", source: log);
                        // Kept before the old folder's files are merged in, so a rejected archive can't take its place.
                        File.Copy(downloadPath, cachePath, overwrite: false);
                        archivePath = cachePath;
                    }

                    InteropGenerationDiagnostics.Log(LogLevel.Message, $"Extracting unity base libraries from {archivePath}", source: log);
                    RejectReparsePointAncestors(archivePath);
                    ExtractArchive(archivePath, staged.StagingPath, fileName);
                    ValidateAssemblies(staged.StagingPath);
                    if (Directory.Exists(destination))
                        CopyExistingDirectory(destination, staged.StagingPath, true);

                    RejectReparsePointAncestors(destination);
                    staged.Promote();
                    staged.DeleteBackup();
                }
            }
            finally
            {
                if (downloadPath != null)
                {
                    try
                    {
                        RejectReparsePointAncestors(downloadPath);
                        File.Delete(downloadPath);
                    }
                    catch (Exception ex)
                    {
                        InteropGenerationDiagnostics.Log(LogLevel.Warning, "Could not remove owned unity base libraries download: " + downloadPath, ex, log);
                    }
                }
            }
        }

        private static bool IsKnown(string path, string hash)
        {
            using var stream = File.OpenRead(path);
            return string.Equals(Convert.ToHexString(SHA256.HashData(stream)), hash, StringComparison.OrdinalIgnoreCase);
        }

        // A Unity managed-library set is tens of MB; these limits only stop runaway or hostile responses.
        private const long MaxArchiveBytes = 512L * 1024 * 1024;
        private const long MaxExtractedBytes = 2L * 1024 * 1024 * 1024;
        private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(100);

        // The timeout applies per read, so a slow but progressing first-run download still completes.
        private static void Download(Uri uri, Stream output)
        {
            using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            using var idle = new CancellationTokenSource(ReadTimeout);
            using var response = client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, idle.Token).GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaxArchiveBytes)
                throw new InvalidDataException($"Unity base libraries archive is larger than {MaxArchiveBytes} bytes: {uri}");

            using var input = response.Content.ReadAsStreamAsync(idle.Token).GetAwaiter().GetResult();
            var buffer = new byte[81920];
            long total = 0;
            while (true)
            {
                idle.CancelAfter(ReadTimeout);
                var read = input.ReadAsync(buffer, idle.Token).AsTask().GetAwaiter().GetResult();
                if (read == 0)
                    return;
                total += read;
                if (total > MaxArchiveBytes)
                    throw new InvalidDataException($"Unity base libraries archive is larger than {MaxArchiveBytes} bytes: {uri}");
                output.Write(buffer, 0, read);
            }
        }

        private static void CopyExistingDirectory(string source, string destination, bool isRoot)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(source))
            {
                var attributes = File.GetAttributes(entry);
                RejectReparsePoint(entry, attributes);
                var target = Path.Combine(destination, Path.GetFileName(entry));
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (File.Exists(target))
                        continue;
                    Directory.CreateDirectory(target);
                    CopyExistingDirectory(entry, target, false);
                }
                else if ((!isRoot || !IsDll(entry)) && !File.Exists(target) && !Directory.Exists(target))
                {
                    // The selected archive owns its entries; preserve unrelated support files.
                    File.Copy(entry, target, overwrite: false);
                }
            }
        }

        private static void ExtractArchive(string archivePath, string destination, string archiveName)
        {
            using (var input = File.OpenRead(archivePath))
            using (var archive = new ZipArchive(input, ZipArchiveMode.Read))
            {
                var cachePath = Path.Combine(destination, archiveName);
                long extractedBytes = 0;
                foreach (var entry in archive.Entries)
                {
                    extractedBytes += entry.Length;
                    if (extractedBytes > MaxExtractedBytes)
                        throw new InvalidDataException($"Unity base libraries archive expands to more than {MaxExtractedBytes} bytes.");
                    var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
                    if (unixType == 0xA000 || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException($"Unity base libraries archive contains a symbolic link or reparse-point entry: {entry.FullName}");
                    if (string.Equals(Path.GetFullPath(Path.Combine(destination, entry.FullName)),
                        cachePath, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Unity base libraries archive contains its own cache filename: " + entry.FullName);
                }

                // The framework checks traversal and duplicate files before support files are merged.
                archive.ExtractToDirectory(destination);
            }
        }

        private static void ValidateAssemblies(string directory)
        {
            var count = 0;
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
            {
                if (!IsDll(file))
                    continue;

                try
                {
                    AssemblyName.GetAssemblyName(file);
                }
                catch (Exception ex)
                {
                    throw new InvalidDataException($"Extracted unity base library is not a readable managed assembly: {file}", ex);
                }
                count++;
            }

            if (count == 0)
                throw new InvalidDataException("Unity base libraries archive contains no top-level DLL assemblies.");
        }

        private static bool IsDll(string path)
        {
            return string.Equals(Path.GetExtension(path), ".dll", StringComparison.OrdinalIgnoreCase);
        }

        // Links are refused only below the game folder or the temp folder. Everything above them is the host's
        // layout, which a mod cannot plant: under Wine, drive letters and container volume mounts both report as
        // reparse points.
        private static void RejectReparsePointAncestors(string path)
        {
            if (string.IsNullOrEmpty(path))
                return;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var trusted = TrustedAncestor(full);
            for (var current = full; current != null && !SamePath(current, trusted); current = Path.GetDirectoryName(current))
            {
                try
                {
                    RejectReparsePoint(current, File.GetAttributes(current));
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
        }

        private static string TrustedAncestor(string path)
        {
            foreach (var root in new[] { BepInEx.Paths.GameRootPath, ModstokeHome.Directory, Path.GetTempPath() })
            {
                if (string.IsNullOrEmpty(root))
                    continue;
                var trusted = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                if (SamePath(path, trusted) || path.StartsWith(trusted + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return trusted;
            }
            return Path.TrimEndingDirectorySeparator(Path.GetPathRoot(path) ?? "");
        }

        private static bool SamePath(string left, string right) =>
            string.Equals(Path.TrimEndingDirectorySeparator(left), right, StringComparison.OrdinalIgnoreCase);

        private static void RejectReparsePoint(string path, FileAttributes attributes)
        {
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Unity base libraries cannot use reparse-point entry: {path}");
        }
    }
}
