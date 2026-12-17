// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Logging;

namespace Modstoke.Preloader
{
    internal static class InteropCache
    {
        internal const string ManifestName = "openacai-interop-cache.json";
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        };

        internal static string ComputeInputHash(InteropSettings settings)
        {
            // The files are read side by side up front; the hash still takes them in this fixed order.
            var inputs = new List<string> { settings.GameAssemblyPath, settings.MetadataPath };
            if (File.Exists(settings.RenameMapPath))
                inputs.Add(settings.RenameMapPath);
            if (Directory.Exists(settings.BaseLibraryDirectory))
                inputs.AddRange(Directory.EnumerateFiles(settings.BaseLibraryDirectory, "*.dll"));
            var fileHashes = HashFiles(inputs);

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Add("policy", "openacai-interop-v3");
            Add("openacai-conversion-build", typeof(InteropConversion).Assembly.ManifestModule.ModuleVersionId.ToString());
            AddFile("game-assembly", settings.GameAssemblyPath);
            AddFile("metadata", settings.MetadataPath);
            Add("unity-version", settings.UnityVersion);
            Add("base-library-source", settings.BaseLibrarySource);
            Add("scan-method-refs", settings.ScanMethodRefs.ToString());
            Add("dump-dummy-assemblies", settings.DumpDummyAssemblies.ToString());
            Add("obfuscation-regex", settings.ObfuscationRegex);
            Add("managed-unity-math", InteropManagedMath.Enabled ? "on" : "off");
            if (File.Exists(settings.RenameMapPath))
                AddFile("rename-map", settings.RenameMapPath);
            else
                Add("rename-map", "absent");

            if (Directory.Exists(settings.BaseLibraryDirectory))
                foreach (var path in Directory.EnumerateFiles(settings.BaseLibraryDirectory, "*.dll").OrderBy(Path.GetFileName, StringComparer.Ordinal))
                    AddFile("unity-library:" + Path.GetFileName(path), path);
            if (!string.IsNullOrEmpty(settings.BaseLibrarySource))
            {
                var source = settings.BaseLibrarySource;
                var isHttp = Uri.TryCreate(source, UriKind.Absolute, out var uri)
                    && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
                var archive = Path.Combine(settings.BaseLibraryDirectory, Path.GetFileName(isHttp ? uri.AbsolutePath : source));
                if (File.Exists(archive))
                    AddFile("unity-library-archive", archive);
            }

            // Build identities cover patched dependencies that retain their assembly version.
            foreach (var name in new[] { "Cpp2IL.Core", "LibCpp2IL", "Iced", "AssetRipper.Primitives",
                "Il2CppInterop.Common", "Il2CppInterop.Runtime", "AsmResolver.DotNet", "AsmResolver", "AsmResolver.PE", "AsmResolver.PE.File" })
            {
                var assembly = Assembly.Load(name);
                Add(name, assembly.FullName + ":" + assembly.ManifestModule.ModuleVersionId);
            }
            return Convert.ToHexString(hash.GetHashAndReset());

            void AddFile(string label, string path) => Add(label, fileHashes.TryGetValue(path, out var known) ? known : HashFile(path));
            void Add(string label, string value)
            {
                // JSON pairs keep adjacent labels and values unambiguous in the hash input.
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new[] { label, value });
                hash.AppendData(bytes);
            }
        }

        // Exact legacy ordering/format is needed only by the explicitly selected BepInEx path.
        // The owned cache uses the complete SHA256 input and output manifest instead.
        internal static string ComputeCompatibilityHash(InteropSettings settings)
        {
            Version generatorVersion;
            try
            {
                const string generatorName = "Il2CppInterop.Generator";
                var generator = AppDomain.CurrentDomain.GetAssemblies()
                    .Select(assembly => assembly.GetName())
                    .FirstOrDefault(name => string.Equals(name.Name, generatorName, StringComparison.OrdinalIgnoreCase));
                generator ??= AssemblyName.GetAssemblyName(Path.Combine(Paths.BepInExAssemblyDirectory, generatorName + ".dll"));
                if (!string.Equals(generator.Name, generatorName, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The packaged compatibility generator has an unexpected assembly identity.");
                generatorVersion = generator.Version;
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException
                || ex is UnauthorizedAccessException || ex is BadImageFormatException)
            {
                InteropGenerationDiagnostics.Log(LogLevel.Warning,
                    "Skipping the legacy interop cache marker because the compatibility generator identity is unavailable. " +
                    "Owned interop generation does not require that generator.", ex);
                return null;
            }

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            var buffer = new byte[81920];
            AppendFile(settings.GameAssemblyPath);
            if (Directory.Exists(settings.BaseLibraryDirectory))
                foreach (var file in Directory.EnumerateFiles(settings.BaseLibraryDirectory, "*.dll"))
                {
                    hash.AppendData(Encoding.UTF8.GetBytes(Path.GetFileName(file)));
                    AppendFile(file);
                }
            if (File.Exists(settings.RenameMapPath))
                AppendFile(settings.RenameMapPath);
            hash.AppendData(Encoding.UTF8.GetBytes(generatorVersion.ToString()));
            hash.AppendData(Encoding.UTF8.GetBytes(Assembly.Load("Cpp2IL.Core").GetName().Version.ToString()));
            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();

            void AppendFile(string path)
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    buffer.Length, FileOptions.SequentialScan);
                int read;
                while ((read = stream.Read(buffer)) > 0)
                    hash.AppendData(buffer, 0, read);
            }
        }

        internal static InteropCacheManifest ReadAndValidate(string directory)
        {
            var files = InteropOutputValidator.Validate(directory);
            var path = Path.Combine(directory, ManifestName);
            InteropCacheManifest manifest;
            try
            {
                manifest = JsonSerializer.Deserialize<InteropCacheManifest>(File.ReadAllText(path), JsonOptions);
            }
            catch (FileNotFoundException)
            {
                return null; // Only an absent manifest qualifies as a structurally valid legacy cache.
            }
            if (manifest == null || manifest.Schema != 1 || string.IsNullOrEmpty(manifest.InputHash) || manifest.Files == null)
                throw new InvalidDataException("The interop cache manifest is incomplete or unsupported.");
            if (manifest.Files.Any(file => string.IsNullOrEmpty(file?.Name)) || manifest.Files.Length != files.Length
                || !new HashSet<string>(manifest.Files.Select(file => file.Name), StringComparer.Ordinal).SetEquals(files))
                throw new InvalidDataException("The interop DLL/database set differs from its cache manifest.");
            // Every one of these DLLs becomes game code, so each is checked on every start: on several cores, not one
            // file at a time (that took about 0.2 s).
            var hashes = HashFiles(manifest.Files.Select(file => Path.Combine(directory, file.Name)));
            foreach (var file in manifest.Files)
                if (!string.Equals(file.Sha256, hashes[Path.Combine(directory, file.Name)], StringComparison.Ordinal))
                    throw new InvalidDataException("Interop cache content changed: " + file.Name);
            return manifest;
        }

        // A read that fails throws its own exception, as reading the files one by one did.
        private static Dictionary<string, string> HashFiles(IEnumerable<string> paths)
        {
            var list = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var results = new string[list.Length];
            try
            {
                Parallel.For(0, list.Length, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount - 1, 1, 8) },
                    i => results[i] = HashFile(list[i]));
            }
            catch (AggregateException error)
            {
                ExceptionDispatchInfo.Capture(error.Flatten().InnerExceptions[0]).Throw();
            }
            var hashes = new Dictionary<string, string>(list.Length, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < list.Length; i++)
                hashes[list[i]] = results[i];
            return hashes;
        }

        internal static void Write(string directory, string inputHash)
        {
            var manifest = new InteropCacheManifest
            {
                Schema = 1,
                InputHash = inputHash,
                Files = InteropOutputValidator.Validate(directory).Select(name => new InteropCacheFile
                {
                    Name = name,
                    Sha256 = HashFile(Path.Combine(directory, name))
                }).ToArray()
            };
            File.WriteAllText(Path.Combine(directory, ManifestName), JsonSerializer.Serialize(manifest, JsonOptions), Encoding.UTF8);
        }

        private static string HashFile(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                128 * 1024, FileOptions.SequentialScan);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
    }

    internal sealed class InteropCacheManifest
    {
        public InteropCacheManifest() { }
        public int Schema { get; set; }
        public string InputHash { get; set; }
        public InteropCacheFile[] Files { get; set; }
    }

    internal sealed class InteropCacheFile
    {
        public InteropCacheFile() { }
        public string Name { get; set; }
        public string Sha256 { get; set; }
    }
}
