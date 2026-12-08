// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using BepInEx.Logging;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Startup;

namespace Modstoke.Preloader
{
    internal static class InteropClassInitResolver
    {
        private const string GameAssemblyHash = "9BEED2673A205A07F9CB00A6911CA7B3372F74F98F8AA05D90A021423980AA9B";
        private const int InstanceSizeRva = 0x538740;
        private const int ClassInitRva = 0x508B80;
        private const int ClassInitLockedRva = 0x5087A0;
        private static int _attempted;

        // Called during native bootstrap when supported, otherwise at live-domain preload. Only the game's code is pinned:
        // all this takes of Il2CppInterop is its ClassInit field, checked by shape, so a rebuilt runtime needs no entry here.
        internal static void TryInstall(string gameAssemblyPath)
        {
            if (Interlocked.Exchange(ref _attempted, 1) != 0)
                return;

            try
            {
                if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64
                    || Il2CppInteropRuntime.Instance.UnityVersion != new Version(2022, 2, 16))
                    throw new NotSupportedException("Class::Init resolution requires the matched Windows x64 Unity 2022.2.16 runtime.");

                var field = FindClassInitField(typeof(IL2CPP).Assembly);
                var expectedPath = Path.GetFullPath(gameAssemblyPath);
                using var process = Process.GetCurrentProcess();
                using var module = process.Modules.Cast<ProcessModule>().SingleOrDefault(candidate =>
                    string.Equals(candidate.ModuleName, "GameAssembly.dll", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(Path.GetFullPath(candidate.FileName), expectedPath, StringComparison.OrdinalIgnoreCase));
                if (module == null || module.ModuleMemorySize != 0x6281000
                    || HashFile(module.FileName) != GameAssemblyHash)
                    throw new NotSupportedException("The loaded GameAssembly does not match the Class::Init adapter.");

                if (!NativeLibrary.TryGetExport(module.BaseAddress, "mono_class_instance_size", out var export)
                    || export != IntPtr.Add(module.BaseAddress, InstanceSizeRva))
                    throw new NotSupportedException("The native class-size export does not match the inspected entry.");

                // This export calls Class::Init, then reads instance_size. Bind its verified callee,
                // not the size-reading substitute or the class-init API that executes static constructors.
                var exportCode = ReadValidatedCode(module, InstanceSizeRva, 26,
                    "9178EFA9CF034BBA21FB6DCB428B76AEF14344E1D60557DC46C959675D436818");
                var target = IntPtr.Add(export, checked(14 + BitConverter.ToInt32(exportCode, 10)));
                if (target != IntPtr.Add(module.BaseAddress, ClassInitRva))
                    throw new NotSupportedException("The native class-size call no longer targets the inspected Class::Init.");
                ReadValidatedCode(module, ClassInitRva, 94,
                    "68BDE539DA40047FC485AF4A4CA3D16E4207F043E6C063433604797AF370E9DF");
                ReadValidatedCode(module, ClassInitLockedRva, 986,
                    "FFBF54C8CC7A8073A2B13515AACA9FAB5181F5359BA23CB2712AFAA31BF1F99D");

                if (field.GetValue(null) != null)
                {
                    InteropGenerationDiagnostics.Log(LogLevel.Debug, "Class::Init already has an interop initializer; preserving it.");
                    return;
                }

                // Use the dependency's checked Cdecl void(Il2CppClass*) type, rooted by its static field.
                var initializer = Marshal.GetDelegateForFunctionPointer(target, field.FieldType);
                field.SetValue(null, initializer);
                InteropGenerationDiagnostics.Log(LogLevel.Info,
                    "Resolved Class::Init at GameAssembly+0x508B80 using the matched native export call and code hashes.");
            }
            catch (NotSupportedException error)
            {
                // An expected mismatch, for example on the dedicated server's player build; the fallback is safe.
                InteropGenerationDiagnostics.Log(LogLevel.Info,
                    "Direct Class::Init resolution is not available for this build (" + error.Message
                    + "); using Il2CppInterop's original resolver.");
            }
            catch (Exception error)
            {
                InteropGenerationDiagnostics.Log(LogLevel.Warning,
                    "Direct Class::Init resolution was not applied; retaining Il2CppInterop's original resolver and fallback.", error);
            }
        }

        private static FieldInfo FindClassInitField(Assembly runtime)
        {
            var helpers = runtime.GetType("Il2CppInterop.Runtime.Injection.InjectorHelpers", throwOnError: true);
            var field = helpers.GetField("ClassInit", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            var delegateType = helpers.GetNestedType("d_ClassInit", BindingFlags.NonPublic);
            if (!helpers.IsAbstract || !helpers.IsSealed || field == null || !field.IsStatic || !field.IsAssembly
                || field.DeclaringType != helpers
                || field.IsInitOnly || field.IsLiteral || delegateType == null || field.FieldType != delegateType
                || !delegateType.IsNestedAssembly || !delegateType.IsSealed
                || delegateType.BaseType != typeof(MulticastDelegate) || delegateType.ContainsGenericParameters
                || delegateType.GetCustomAttribute<UnmanagedFunctionPointerAttribute>()?.CallingConvention != CallingConvention.Cdecl)
                throw new NotSupportedException("The loaded Il2CppInterop.Runtime has no InjectorHelpers.ClassInit field holding a Cdecl d_ClassInit delegate.");

            var invoke = delegateType.GetMethod("Invoke", BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
            var parameters = invoke?.GetParameters();
            var nativeClass = runtime.GetType("Il2CppInterop.Runtime.Runtime.Il2CppClass", throwOnError: true);
            if (invoke == null || invoke.ReturnType != typeof(void) || parameters.Length != 1
                || parameters[0].ParameterType != nativeClass.MakePointerType())
                throw new NotSupportedException("Class::Init must take exactly one Il2CppClass pointer and return void.");
            return field;
        }

        private static byte[] ReadValidatedCode(ProcessModule module, int rva, int length, string expectedHash)
        {
            if (rva < 0 || length <= 0 || rva > module.ModuleMemorySize - length)
                throw new NotSupportedException("Class::Init code is outside the loaded GameAssembly image.");
            var bytes = new byte[length];
            Marshal.Copy(IntPtr.Add(module.BaseAddress, rva), bytes, 0, bytes.Length);
            if (Convert.ToHexString(SHA256.HashData(bytes)) != expectedHash)
                throw new NotSupportedException($"Loaded GameAssembly code at RVA 0x{rva:X} does not match Class::Init evidence.");
            return bytes;
        }

        private static string HashFile(string path)
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
    }
}
