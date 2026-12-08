// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime;
using UnityEngine;

namespace Modstoke.Sons
{
    /// <summary>
    /// Rewrites an integer wherever a game object's own data carries it, found through the game's field metadata.
    /// A copied weapon prefab holds its item id in several components, and which ones differs per weapon.
    /// </summary>
    internal static unsafe class NativeFields
    {
        // IL2CPP type codes of the fields that are followed or compared.
        private const int Int32 = 0x08, UInt32 = 0x09, ValueType = 0x11, Class = 0x12, Array = 0x14,
            GenericInstance = 0x15, Object = 0x1c, Vector = 0x1d;
        private const int StaticField = 0x10;
        private const int MaxDepth = 6;
        // One component's data is a few hundred fields; the cap only stops a runaway graph.
        private const int MaxFields = 100000;

        private struct Field
        {
            internal int Offset, Kind;
            internal IntPtr Type;
        }

        private enum Shape : byte { Data, List, Skipped }

        private static readonly Dictionary<IntPtr, Field[]> Layouts = new();
        private static readonly Dictionary<IntPtr, Shape> Shapes = new();

        /// <summary>Every component under the root, inactive ones included. Returns how many values were rewritten.</summary>
        internal static int ReplaceInComponents(GameObject root, int from, int to)
        {
            var replaced = 0;
            foreach (var component in root.GetComponentsInChildren<Component>(true))
                if (component != null) replaced += Replace(component.Pointer, from, to);
            return replaced;
        }

        /// <summary>
        /// The object's fields and the plain data they hold: serializable classes, structs, lists and arrays.
        /// Other Unity objects, strings and delegates it refers to are left alone.
        /// </summary>
        internal static int Replace(IntPtr target, int from, int to)
        {
            if (target == IntPtr.Zero || from == to) return 0;
            int replaced = 0, budget = MaxFields;
            var seen = new HashSet<IntPtr> { target };
            Fields(target, IL2CPP.il2cpp_object_get_class(target), 0, from, to, seen, ref replaced, ref budget);
            return replaced;
        }

        // A struct stored inline has no object header, so its fields are read from its address less the header size.
        private static void Fields(IntPtr origin, IntPtr type, int depth, int from, int to, HashSet<IntPtr> seen,
            ref int replaced, ref int budget)
        {
            foreach (var field in Layout(type))
            {
                if (--budget <= 0) return;
                var address = origin + field.Offset;
                switch (field.Kind)
                {
                    case Int32:
                    case UInt32:
                        Compare((int*)address, from, to, ref replaced);
                        break;
                    case ValueType:
                    case GenericInstance when IL2CPP.il2cpp_class_is_valuetype(field.Type):
                        if (depth < MaxDepth && !IL2CPP.il2cpp_class_is_enum(field.Type))
                            Fields(address - 2 * IntPtr.Size, field.Type, depth + 1, from, to, seen, ref replaced, ref budget);
                        break;
                    case Class:
                    case Array:
                    case GenericInstance:
                    case Object:
                    case Vector:
                        Reference(*(IntPtr*)address, depth + 1, from, to, seen, ref replaced, ref budget);
                        break;
                }
            }
        }

        private static void Reference(IntPtr target, int depth, int from, int to, HashSet<IntPtr> seen,
            ref int replaced, ref int budget)
        {
            if (target == IntPtr.Zero || depth > MaxDepth || budget <= 0) return;
            var type = IL2CPP.il2cpp_object_get_class(target);
            if (type == IntPtr.Zero) return;
            var shape = ShapeOf(type);
            if (shape == Shape.Skipped || !seen.Add(target)) return;
            if (IL2CPP.il2cpp_class_get_rank(type) > 0)
            {
                Elements(target, type, int.MaxValue, depth, from, to, seen, ref replaced, ref budget);
                return;
            }
            if (shape == Shape.Data)
            {
                Fields(target, type, depth, from, to, seen, ref replaced, ref budget);
                return;
            }
            // Only a list's live range: its backing array keeps stale entries past the count.
            var items = IL2CPP.il2cpp_class_get_field_from_name(type, "_items");
            var size = IL2CPP.il2cpp_class_get_field_from_name(type, "_size");
            if (items == IntPtr.Zero || size == IntPtr.Zero) return;
            var array = *(IntPtr*)(target + (int)IL2CPP.il2cpp_field_get_offset(items));
            if (array != IntPtr.Zero)
                Elements(array, IL2CPP.il2cpp_object_get_class(array), *(int*)(target + (int)IL2CPP.il2cpp_field_get_offset(size)),
                    depth, from, to, seen, ref replaced, ref budget);
        }

        private static void Elements(IntPtr array, IntPtr arrayType, int count, int depth, int from, int to,
            HashSet<IntPtr> seen, ref int replaced, ref int budget)
        {
            var element = IL2CPP.il2cpp_class_get_element_class(arrayType);
            if (element == IntPtr.Zero) return;
            count = Math.Min(count, (int)IL2CPP.il2cpp_array_length(array));
            // Array data follows the object header, the bounds pointer and the length.
            var data = array + 4 * IntPtr.Size;
            if (!IL2CPP.il2cpp_class_is_valuetype(element))
            {
                for (var index = 0; index < count && budget > 0; index++)
                    Reference(*(IntPtr*)(data + index * IntPtr.Size), depth + 1, from, to, seen, ref replaced, ref budget);
                return;
            }
            var kind = IL2CPP.il2cpp_type_get_type(IL2CPP.il2cpp_class_get_type(element));
            if (kind is Int32 or UInt32)
            {
                for (var index = 0; index < count && --budget > 0; index++)
                    Compare((int*)(data + index * sizeof(int)), from, to, ref replaced);
            }
            else if (kind is ValueType or GenericInstance && depth < MaxDepth && !IL2CPP.il2cpp_class_is_enum(element))
            {
                var size = IL2CPP.il2cpp_array_element_size(arrayType);
                for (var index = 0; index < count && budget > 0; index++)
                    Fields(data + index * size - 2 * IntPtr.Size, element, depth + 1, from, to, seen, ref replaced, ref budget);
            }
        }

        private static void Compare(int* value, int from, int to, ref int replaced)
        {
            if (*value != from) return;
            *value = to;
            replaced++;
        }

        // Instance fields of the type and its parents.
        private static Field[] Layout(IntPtr type)
        {
            if (Layouts.TryGetValue(type, out var known)) return known;
            var fields = new List<Field>();
            for (var current = type; current != IntPtr.Zero; current = IL2CPP.il2cpp_class_get_parent(current))
            {
                var iterator = IntPtr.Zero;
                IntPtr field;
                while ((field = IL2CPP.il2cpp_class_get_fields(current, ref iterator)) != IntPtr.Zero)
                {
                    if ((IL2CPP.il2cpp_field_get_flags(field) & StaticField) != 0) continue;
                    var fieldType = IL2CPP.il2cpp_field_get_type(field);
                    fields.Add(new Field
                    {
                        Offset = (int)IL2CPP.il2cpp_field_get_offset(field),
                        Kind = IL2CPP.il2cpp_type_get_type(fieldType),
                        Type = IL2CPP.il2cpp_class_from_il2cpp_type(fieldType)
                    });
                }
            }
            return Layouts[type] = fields.ToArray();
        }

        private static Shape ShapeOf(IntPtr type)
        {
            if (Shapes.TryGetValue(type, out var known)) return known;
            var space = IL2CPP.il2cpp_class_get_namespace_(type);
            var name = IL2CPP.il2cpp_class_get_name_(type);
            // A string's length is an integer field too, and must never be taken for an id.
            var shape = space == "System" && name == "String"
                || Derives(type, Il2CppClassPointerStore<UnityEngine.Object>.NativeClassPtr)
                || Derives(type, Il2CppClassPointerStore<Il2CppSystem.Delegate>.NativeClassPtr) ? Shape.Skipped
                : space == "System.Collections.Generic" && name == "List`1" ? Shape.List : Shape.Data;
            return Shapes[type] = shape;
        }

        private static bool Derives(IntPtr type, IntPtr parent)
            => type == parent || IL2CPP.il2cpp_class_is_subclass_of(type, parent, false);
    }
}
