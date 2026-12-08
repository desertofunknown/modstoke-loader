// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Il2CppInterop.Runtime.InteropTypes;

namespace Modstoke.Sons;

/// <summary>Pays the one-time cost of code before the frame that first needs it.</summary>
/// <remarks>
/// The first call of a method compiles it, and the first use of a game wrapper type looks up every one of its members
/// in the game. In a mod that reacts to something rare (a fight starting, a family answering) both land in the frame of
/// that event and show as a hitch of several milliseconds. Call these while the game starts or a world loads. Nothing
/// here runs a method of the mod: code is compiled, and wrapper types are bound, which is all their static set-up does.
/// The runtime's own collections are followed further than other calls: a dictionary keyed by a mod's struct has code
/// of its own that no shipped image holds, down to the comparer it builds on first use, and that is made ready too.
/// </remarks>
public static class Warmup
{
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance
        | BindingFlags.DeclaredOnly;
    // Levels followed below a method, and further levels followed through the runtime's generic code alone.
    private const int Levels = 2, GenericLevels = 4;
    private static readonly Assembly Runtime = typeof(object).Assembly;
    private static readonly HashSet<Type> Set = new();
    private static readonly OpCode[] OneByte = new OpCode[256], TwoByte = new OpCode[256];
    private static readonly HashSet<MethodBase> Done = new();
    // The interop's store of each wrapper type's constructor, which it compiles the first time it wraps an object of the
    // type: 0.2-0.4 ms each, six of them in the first in-world read of the player's vitals.
    private static readonly Type Initializers = typeof(Il2CppObjectBase).GetNestedType("InitializerStore`1", BindingFlags.NonPublic);

    static Warmup()
    {
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.GetValue(null) is not OpCode code) continue;
            var value = (ushort)code.Value;
            if (code.Size == 1) OneByte[value] = code;
            else TwoByte[value & 0xFF] = code;
        }
    }

    /// <summary>
    /// Compiles every method of the types and of the types nested in them (lambdas and iterators included), and the
    /// methods those call, two levels down, binding the game wrapper types among them.
    /// </summary>
    /// <returns>How many methods were made ready.</returns>
    public static int Prepare(params Type[] types)
    {
        var count = 0;
        if (types == null) return 0;
        foreach (var type in types) count += PrepareType(type);
        return count;
    }

    /// <summary>Compiles the classes of everything subscribed to an event, so its first raise runs ready code.</summary>
    /// <returns>How many methods were made ready.</returns>
    public static int Listeners(Delegate handlers)
    {
        if (handlers == null) return 0;
        var count = 0;
        foreach (var handler in handlers.GetInvocationList())
        {
            var type = handler.Method.DeclaringType;
            // A lambda lives in a class the compiler nests in the one that wrote it.
            while (type is { IsNested: true } && type.Name.StartsWith('<')) type = type.DeclaringType;
            count += PrepareType(type);
        }
        return count;
    }

    /// <summary>Runs the static set-up of game wrapper types, which binds their members to the game.</summary>
    /// <returns>How many types were set up.</returns>
    public static int Touch(params Type[] types)
    {
        var count = 0;
        if (types == null) return 0;
        foreach (var type in types)
            if (Bind(type)) count++;
        return count;
    }

    private static int PrepareType(Type type)
    {
        if (type == null || type.ContainsGenericParameters || type.IsInterface) return 0;
        var count = 0;
        foreach (var method in type.GetMethods(Declared)) count += PrepareMethod(method, Levels, GenericLevels);
        foreach (var constructor in type.GetConstructors(Declared)) count += PrepareMethod(constructor, Levels, GenericLevels);
        foreach (var nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)) count += PrepareType(nested);
        return count;
    }

    private static int PrepareMethod(MethodBase method, int deeper, int generic)
    {
        if (method == null || method.IsAbstract || method.ContainsGenericParameters || !Done.Add(method)) return 0;
        var type = method.DeclaringType;
        if (type == null || type.ContainsGenericParameters) return 0;
        byte[] code;
        try
        {
            code = method.GetMethodBody()?.GetILAsByteArray();
            if (code == null) return 0;
            if (type.IsGenericType || method.IsGenericMethod)
            {
                var arguments = new List<RuntimeTypeHandle>();
                if (type.IsGenericType)
                    foreach (var argument in type.GetGenericArguments()) arguments.Add(argument.TypeHandle);
                if (method.IsGenericMethod)
                    foreach (var argument in method.GetGenericArguments()) arguments.Add(argument.TypeHandle);
                RuntimeHelpers.PrepareMethod(method.MethodHandle, arguments.ToArray());
            }
            else RuntimeHelpers.PrepareMethod(method.MethodHandle);
        }
        catch (Exception) { return 0; }
        var count = 1 + SetUp(type, generic);
        if (deeper <= 0 && (generic <= 0 || !Instanced(method))) return count;
        // Two levels down: what this method calls is as cold as it is, most of it the game's wrappers, and what those
        // call binds the wrapper types they hand back. Past that only the runtime's generic code is followed.
        foreach (var called in Calls(method, code))
        {
            if (deeper > 0)
            {
                Bind(called.DeclaringType);
                // A game call's result is wrapped as its declared type, a field read's included.
                if (called is MethodInfo { ReturnType: var returned }) Bind(returned);
                count += PrepareMethod(called, deeper - 1, generic);
            }
            else if (Instanced(called)) count += PrepareMethod(called, 0, generic - 1);
        }
        return count;
    }

    // Code the runtime makes per set of type arguments.
    private static bool Instanced(MethodBase method)
        => method.DeclaringType is { Assembly: var home } type && home == Runtime && (type.IsConstructedGenericType || method.IsConstructedGenericMethod);

    // The static set-up of one of the runtime's own generic types, which has no effect outside it, and the comparer a
    // collection asks for the first time it hashes or compares a key.
    private static int SetUp(Type type, int generic)
    {
        if (!type.IsConstructedGenericType || type.Assembly != Runtime || !Set.Add(type)) return 0;
        var count = 0;
        try
        {
            RuntimeHelpers.RunClassConstructor(type.TypeHandle);
            var definition = type.GetGenericTypeDefinition();
            if (definition != typeof(EqualityComparer<>) && definition != typeof(Comparer<>)) return 0;
            if (type.GetProperty("Default", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) is { } comparer)
                foreach (var method in comparer.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    count += PrepareMethod(method, 0, generic);
            // The key's own equality, which the comparer reaches through an interface the walk cannot see.
            var key = type.GetGenericArguments()[0];
            if (key.IsValueType && !key.IsPrimitive && !key.IsEnum)
                foreach (var method in key.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                    if (method.Name is nameof(Equals) or nameof(GetHashCode) or "CompareTo") count += PrepareMethod(method, 0, generic);
        }
        catch (Exception) { }
        return count;
    }

    // Only wrapper types: their static set-up looks members up and does nothing else, and their constructor's store only
    // compiles it. A mod's own static constructor may do anything, and runs when the mod first uses the type.
    private static bool Bind(Type type)
    {
        if (type == null || type.ContainsGenericParameters || !typeof(Il2CppObjectBase).IsAssignableFrom(type)) return false;
        try
        {
            RuntimeHelpers.RunClassConstructor(type.TypeHandle);
            if (!type.IsAbstract && Set.Add(type)) Initializers?.MakeGenericType(type).GetProperty("Initializer")?.GetValue(null);
            return true;
        }
        catch (Exception) { return false; }
    }

    // The methods a body calls or constructs, read from its instructions.
    private static List<MethodBase> Calls(MethodBase method, byte[] code)
    {
        var found = new List<MethodBase>();
        Type[] typeArguments = null, methodArguments = null;
        try
        {
            if (method.DeclaringType is { IsGenericType: true } generic) typeArguments = generic.GetGenericArguments();
            if (method.IsGenericMethod) methodArguments = method.GetGenericArguments();
        }
        catch (Exception) { return found; }
        var at = 0;
        while (at < code.Length)
        {
            var first = code[at++];
            OpCode op;
            if (first == 0xFE && at < code.Length) op = TwoByte[code[at++]];
            else op = OneByte[first];
            switch (op.OperandType)
            {
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar:
                    at += 1;
                    break;
                case OperandType.InlineVar:
                    at += 2;
                    break;
                case OperandType.InlineI8 or OperandType.InlineR:
                    at += 8;
                    break;
                case OperandType.InlineSwitch:
                    if (at + 4 > code.Length) return found;
                    at += 4 + 4 * BitConverter.ToInt32(code, at);
                    break;
                case OperandType.InlineMethod:
                    if (at + 4 > code.Length) return found;
                    try
                    {
                        if (method.Module.ResolveMethod(BitConverter.ToInt32(code, at), typeArguments, methodArguments) is { } called) found.Add(called);
                    }
                    catch (Exception) { }
                    at += 4;
                    break;
                default:
                    at += 4;
                    break;
            }
        }
        return found;
    }
}
