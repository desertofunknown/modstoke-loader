// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;

namespace Modstoke.Sons.Gameplay;

/// <summary>
/// What finishes a step or opens an objective: events counted, story values, GPS places, codex entries, being near a
/// place, and any, all or none of those. Each leaf has a slot in its step's counters; a state leaf, once seen true,
/// stays counted.
/// </summary>
internal abstract class Condition
{
    /// <summary>The lowest trust of evidence this leaf takes.</summary>
    internal Trust Lowest;

    internal abstract bool Met(int[] counts);

    internal abstract class Leaf : Condition
    {
        internal int Slot;
        internal virtual int Need => 1;
        internal override bool Met(int[] counts) => counts != null && Slot < counts.Length && counts[Slot] >= Need;
    }

    internal sealed class EventLeaf : Leaf
    {
        internal GameplayEventKind Kind;
        internal string Key;
        internal int Item, Actor, Count = 1;
        internal override int Need => Count;

        internal bool Matches(in GameplayEvent e) => (Key == null || e.Key == Key) && (Item == 0 || e.ItemId == Item)
            && (Actor == 0 || e.ActorTypeId == Actor) && e.Trust >= Lowest;
    }

    internal sealed class FlagLeaf : Leaf
    {
        internal string Name;
    }

    internal sealed class PlaceLeaf : Leaf
    {
        internal string Name;
    }

    internal sealed class CodexLeaf : Leaf
    {
        internal DefId Entry;
    }

    /// <summary>Another objective finished, named within the defining mod or as "mod:id"; resolved as objectives load.</summary>
    internal sealed class ObjectiveLeaf : Leaf
    {
        internal string Name;
        internal int Index = -1;
    }

    internal sealed class NearLeaf : Leaf
    {
        internal Vector2 Centre;
        internal float Radius;
    }

    internal sealed class All : Condition
    {
        internal Condition[] Children;

        internal override bool Met(int[] counts)
        {
            foreach (var child in Children)
                if (!child.Met(counts)) return false;
            return true;
        }
    }

    internal sealed class Any : Condition
    {
        internal Condition[] Children;

        internal override bool Met(int[] counts)
        {
            foreach (var child in Children)
                if (child.Met(counts)) return true;
            return false;
        }
    }

    internal sealed class Not : Condition
    {
        internal Condition Child;
        internal override bool Met(int[] counts) => !Child.Met(counts);
    }

    internal static IEnumerable<Leaf> Leaves(Condition condition)
    {
        switch (condition)
        {
            case Leaf leaf:
                yield return leaf;
                break;
            case All all:
                foreach (var child in all.Children)
                foreach (var leaf in Leaves(child)) yield return leaf;
                break;
            case Any any:
                foreach (var child in any.Children)
                foreach (var leaf in Leaves(child)) yield return leaf;
                break;
            case Not not:
                foreach (var leaf in Leaves(not.Child)) yield return leaf;
                break;
        }
    }
}

// Reading definitions, and compiling their conditions into subscriptions keyed by event kind and then key, item or
// actor, so an event looks only at the steps it can count for.
public static partial class Objectives
{
    private const int MaxSteps = 16, MaxLeaves = 16, MaxDepth = 4, MaxCount = 10000;
    private static readonly Dictionary<GameplayEventKind, KindIndex> ByKind = new();
    private static int[] _variantDefs = Array.Empty<int>(), _flagPhases = Array.Empty<int>(), _placePhases = Array.Empty<int>(), _codexPhases = Array.Empty<int>(),
        _nearPhases = Array.Empty<int>();

    /// <summary>One leaf an event can count for: the objective, its phase (-1 opening, otherwise the step) and the leaf.</summary>
    private readonly record struct Sub(int Def, int Phase, Condition.EventLeaf Leaf);

    private sealed class KindIndex
    {
        internal Sub[] Any = Array.Empty<Sub>();
        internal readonly Dictionary<string, Sub[]> ByKey = new(StringComparer.Ordinal);
        internal readonly Dictionary<int, Sub[]> ByItem = new(), ByActor = new();
    }

    private static bool ParseDefinition(DefId id, JsonElement json, out ObjectiveDefinition definition, out string error)
    {
        definition = null;
        var kindText = Text(json, "kind");
        var kind = kindText switch { "story" => ObjectiveKind.Story, "orientation" => ObjectiveKind.Orientation, _ => (ObjectiveKind?)null };
        if (kind == null)
        {
            error = kindText is "contract" or "personal" ? "\"" + kindText + "\" objectives aren't defined in data yet"
                : "\"kind\" is \"story\" or \"orientation\"";
            return false;
        }
        var scopeText = Text(json, "scope");
        var scope = scopeText switch
        {
            null => kind == ObjectiveKind.Story ? ObjectiveScope.World : ObjectiveScope.Player,
            "world" => ObjectiveScope.World,
            "player" => ObjectiveScope.Player,
            _ => (ObjectiveScope?)null
        };
        if (scope == null)
        {
            error = "\"scope\" is \"world\" or \"player\"";
            return false;
        }
        var title = Text(json, "title");
        if (title == null)
        {
            error = "it needs a \"title\" key";
            return false;
        }
        var order = json.TryGetProperty("order", out var o) && o.TryGetInt32(out var number) ? number : 0;
        var enabled = !json.TryGetProperty("enabled", out var on) || on.ValueKind != JsonValueKind.False;
        Condition opens = null;
        var opensSlots = 0;
        if (json.TryGetProperty("opens", out var opening))
        {
            var slot = 0;
            opens = ParseCondition(opening, Trust.ClientClaim, 0, ref slot, out error);
            if (opens == null) return false;
            opensSlots = slot;
        }
        if (!json.TryGetProperty("steps", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() is 0 or > MaxSteps)
        {
            error = "it needs 1 to " + MaxSteps + " \"steps\"";
            return false;
        }
        var steps = new List<ObjectiveStep>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in list.EnumerateArray())
        {
            var stepId = Text(item, "id");
            var text = Text(item, "text");
            if (stepId == null || text == null || !ids.Add(stepId))
            {
                error = "each step needs its own \"id\" and a \"text\" key";
                return false;
            }
            if (!item.TryGetProperty("done", out var doneJson))
            {
                error = "step " + stepId + " needs a \"done\" condition";
                return false;
            }
            var slot = 0;
            var done = ParseCondition(doneJson, Trust.ClientClaim, 0, ref slot, out error);
            if (done == null)
            {
                error = "step " + stepId + ": " + error;
                return false;
            }
            Vector2? area = null;
            var useMark = false;
            if (item.TryGetProperty("area", out var at))
            {
                if (at.ValueKind == JsonValueKind.String && at.GetString() == "mark") useMark = true;
                else if (Floats(at, 2) is { } point) area = new Vector2(point[0], point[1]);
                else
                {
                    error = "step " + stepId + ": \"area\" is [x, z] or \"mark\"";
                    return false;
                }
            }
            // A step that finishes on being near a place points there, unless it names its area itself.
            if (area == null && !useMark && done is Condition.NearLeaf near) area = near.Centre;
            var mark = item.TryGetProperty("mark", out var marks) && marks.ValueKind == JsonValueKind.True;
            var variants = new List<(string, string)>();
            if (item.TryGetProperty("variants", out var variantList))
            {
                if (variantList.ValueKind != JsonValueKind.Array || variantList.GetArrayLength() > 8)
                {
                    error = "step " + stepId + ": \"variants\" is a list of at most 8 { \"flag\", \"text\" }";
                    return false;
                }
                foreach (var variant in variantList.EnumerateArray())
                {
                    if (Text(variant, "flag") is not { } flag || Text(variant, "text") is not { } variantText)
                    {
                        error = "step " + stepId + ": each variant needs a \"flag\" and a \"text\" key";
                        return false;
                    }
                    variants.Add((flag, variantText));
                }
            }
            steps.Add(new ObjectiveStep(stepId, text, Text(item, "lead"), done, slot, area, mark, useMark, variants.ToArray()));
        }
        definition = new ObjectiveDefinition(id, kind.Value, scope.Value, order, title, Text(json, "about"), Text(json, "requires"), enabled,
            opens, opensSlots, Text(json, "after"), steps.ToArray());
        error = null;
        return true;
    }

    // A condition object names one test, plus "trust" for the lowest evidence it takes; children inherit that trust.
    private static Condition ParseCondition(JsonElement json, Trust lowest, int depth, ref int slots, out string error)
    {
        error = null;
        if (json.ValueKind != JsonValueKind.Object || depth > MaxDepth)
        {
            error = "a condition is an object, nested at most " + MaxDepth + " deep";
            return null;
        }
        if (json.TryGetProperty("trust", out var trustJson))
        {
            var trust = trustJson.GetString() switch
            {
                "claim" => Trust.ClientClaim, "local" => Trust.LocalAuthority, "observed" => Trust.ServerObserved,
                "authored" => Trust.ServerAuthored, _ => (Trust?)null
            };
            if (trust == null)
            {
                error = "\"trust\" is claim, local, observed or authored";
                return null;
            }
            lowest = (Trust)Math.Max((byte)lowest, (byte)trust.Value);
        }
        Condition result;
        if (json.TryGetProperty("all", out var all) || json.TryGetProperty("any", out all))
        {
            if (all.ValueKind != JsonValueKind.Array || all.GetArrayLength() == 0)
            {
                error = "\"all\" and \"any\" are lists of conditions";
                return null;
            }
            var children = new List<Condition>();
            foreach (var child in all.EnumerateArray())
            {
                var parsed = ParseCondition(child, lowest, depth + 1, ref slots, out error);
                if (parsed == null) return null;
                children.Add(parsed);
            }
            result = json.TryGetProperty("all", out _) ? new Condition.All { Children = children.ToArray() }
                : new Condition.Any { Children = children.ToArray() };
        }
        else if (json.TryGetProperty("not", out var not))
        {
            var child = ParseCondition(not, lowest, depth + 1, ref slots, out error);
            if (child == null) return null;
            result = new Condition.Not { Child = child };
        }
        else if (json.TryGetProperty("event", out _) || json.TryGetProperty("custom", out _))
        {
            var custom = Text(json, "custom");
            var name = custom != null ? nameof(GameplayEventKind.Custom) : Text(json, "event");
            if (name == null || !Enum.TryParse(name, false, out GameplayEventKind kind) || !Enum.IsDefined(kind))
            {
                error = "\"event\" names a gameplay event kind, such as StructureCompleted or Custom";
                return null;
            }
            var count = json.TryGetProperty("count", out var c) && c.TryGetInt32(out var n) ? n : 1;
            if (count < 1 || count > MaxCount)
            {
                error = "\"count\" is from 1 to " + MaxCount;
                return null;
            }
            result = new Condition.EventLeaf
            {
                Kind = kind, Key = custom ?? Text(json, "key"), Count = count,
                Item = json.TryGetProperty("item", out var item) && item.TryGetInt32(out var itemId) ? itemId : 0,
                Actor = json.TryGetProperty("actor", out var actor) && actor.TryGetInt32(out var actorId) ? actorId : 0
            };
        }
        else if (Text(json, "flag") is { } flag) result = new Condition.FlagLeaf { Name = flag };
        else if (Text(json, "objective") is { } objective) result = new Condition.ObjectiveLeaf { Name = objective };
        else if (Text(json, "place") is { } place) result = new Condition.PlaceLeaf { Name = place };
        else if (Text(json, "codex") is { } codex)
        {
            if (!DefId.TryParse(codex, out var entry))
            {
                error = "\"codex\" is \"mod:entry\"";
                return null;
            }
            result = new Condition.CodexLeaf { Entry = entry };
        }
        else if (json.TryGetProperty("near", out var nearJson))
        {
            if (Floats(nearJson, 3) is not { } near || near[2] <= 0)
            {
                error = "\"near\" is [x, z, radius]";
                return null;
            }
            result = new Condition.NearLeaf { Centre = new Vector2(near[0], near[1]), Radius = near[2] };
        }
        else
        {
            error = "a condition needs event, custom, flag, objective, place, codex, near, all, any or not";
            return null;
        }
        if (result is Condition.Leaf leaf)
        {
            if (slots >= MaxLeaves)
            {
                error = "a step tests at most " + MaxLeaves + " things";
                return null;
            }
            leaf.Slot = slots++;
        }
        result.Lowest = lowest;
        return result;
    }

    private static string Text(JsonElement json, string name)
        => json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString() : null;

    private static float[] Floats(JsonElement json, int count)
    {
        if (json.ValueKind != JsonValueKind.Array || json.GetArrayLength() != count) return null;
        var values = new float[count];
        var i = 0;
        foreach (var item in json.EnumerateArray())
        {
            if (!item.TryGetSingle(out var value) || !float.IsFinite(value)) return null;
            values[i++] = value;
        }
        return values;
    }

    // A phase is an objective's index times 32 plus its step, or 31 for its opening: what the state passes look at.
    private const int PhaseBits = 32, OpeningPhase = PhaseBits - 1;

    private static void Compile()
    {
        foreach (var def in _defs)
            for (var phase = -1; phase < def.Steps.Count; phase++)
                foreach (var leaf in Condition.Leaves(phase < 0 ? def.Opens : def.Steps[phase].Done))
                    if (leaf is Condition.ObjectiveLeaf other)
                        other.Index = ById.TryGetValue(other.Name.Contains(':') && DefId.TryParse(other.Name, out var full) ? full
                            : new DefId(def.Id.Mod, other.Name), out var named) ? named.Index : -1;
        var subs = new Dictionary<GameplayEventKind, List<Sub>>();
        var flags = new List<int>();
        var places = new List<int>();
        var codex = new List<int>();
        var near = new List<int>();
        foreach (var def in _defs)
        {
            for (var phase = -1; phase < def.Steps.Count; phase++)
            {
                var condition = phase < 0 ? def.Opens : def.Steps[phase].Done;
                if (condition == null) continue;
                var code = def.Index * PhaseBits + (phase < 0 ? OpeningPhase : phase);
                bool hasFlag = false, hasPlace = false, hasCodex = false, hasNear = false;
                foreach (var leaf in Condition.Leaves(condition))
                    switch (leaf)
                    {
                        case Condition.EventLeaf e:
                            if (!subs.TryGetValue(e.Kind, out var bucket)) subs[e.Kind] = bucket = new List<Sub>();
                            bucket.Add(new Sub(def.Index, phase, e));
                            break;
                        // Another objective finishing is read with the story values, and soon after anything finishes.
                        case Condition.FlagLeaf or Condition.ObjectiveLeaf: hasFlag = true; break;
                        case Condition.PlaceLeaf: hasPlace = true; break;
                        case Condition.CodexLeaf: hasCodex = true; break;
                        case Condition.NearLeaf: hasNear = true; break;
                    }
                if (hasFlag) flags.Add(code);
                if (hasPlace) places.Add(code);
                if (hasCodex) codex.Add(code);
                if (hasNear) near.Add(code);
            }
        }
        ByKind.Clear();
        foreach (var (kind, list) in subs)
        {
            var index = new KindIndex();
            var any = new List<Sub>();
            var byKey = new Dictionary<string, List<Sub>>(StringComparer.Ordinal);
            var byItem = new Dictionary<int, List<Sub>>();
            var byActor = new Dictionary<int, List<Sub>>();
            // Filed under its most particular filter; the others are checked when the event arrives.
            foreach (var sub in list)
            {
                if (sub.Leaf.Key != null) Add(byKey, sub.Leaf.Key, sub);
                else if (sub.Leaf.Item != 0) Add(byItem, sub.Leaf.Item, sub);
                else if (sub.Leaf.Actor != 0) Add(byActor, sub.Leaf.Actor, sub);
                else any.Add(sub);
            }
            index.Any = any.ToArray();
            foreach (var (key, value) in byKey) index.ByKey[key] = value.ToArray();
            foreach (var (key, value) in byItem) index.ByItem[key] = value.ToArray();
            foreach (var (key, value) in byActor) index.ByActor[key] = value.ToArray();
            ByKind[kind] = index;
        }
        _variantDefs = _defs.Where(def => def.Steps[^1].Variants.Length > 0).Select(def => def.Index).ToArray();
        _flagPhases = flags.ToArray();
        _placePhases = places.ToArray();
        _codexPhases = codex.ToArray();
        _nearPhases = near.ToArray();
    }

    private static void Add<TKey>(Dictionary<TKey, List<Sub>> index, TKey key, Sub sub)
    {
        if (!index.TryGetValue(key, out var list)) index[key] = list = new List<Sub>();
        list.Add(sub);
    }
}
