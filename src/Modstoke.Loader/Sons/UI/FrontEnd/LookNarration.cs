// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using global::Sons.Gameplay;
using global::Sons.Gameplay.Grabber;
using global::Sons.Gui.Input;
using global::Sons.Items.Core;
using Modstoke.Localization;
using Modstoke.Sons;
using Modstoke.Sons.Gameplay;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Modstoke.Loader
{
    /// <summary>
    /// Reads what the player looks at in play while narration is on: the thing the game would take, by the name the game
    /// gives it in the player's language ("Rope", "Yarrow"), or what its prompts do ("Open"; "Save, Sleep" at a tent),
    /// in the words the HUD puts beside them. The view has to rest on it for a moment first, so sweeping across a forest
    /// floor of sticks and stones reads only where it stops. Looking away says nothing; looking back reads it again.
    /// "narration look" lists what the marks near the view carry, "narration marks" every kind of mark the game keeps.
    /// </summary>
    internal static class LookNarration
    {
        private const int Listed = 24;
        private const float SettleSeconds = 0.3f, PollSeconds = 0.1f;
        private static GameObject _candidate, _read;
        private static float _candidateSince, _nextPoll;
        private static readonly List<LinkUiElement> Shown = new();

        /// <summary>Once a frame in play: reads the game's interaction target once the view has settled on a new one.</summary>
        internal static void Tick()
        {
            if (!Narration.On || !Access.NarrateLook || Covered())
            {
                _candidate = _read = null;
                return;
            }
            // Ten times a second is quick enough for a 0.3 s settle, and asks the game for its focus less.
            var now = Time.unscaledTime;
            if (now < _nextPoll) return;
            _nextPoll = now + PollSeconds;
            var target = Grabber.IsFocused ? Grabber.FocusedItemGO : null;
            if (target != null && !target) target = null;
            if (!Same(target, _candidate))
            {
                _candidate = target;
                _candidateSince = now;
                return;
            }
            if (Same(target, _read) || now - _candidateSince < SettleSeconds) return;
            _read = target;
            if (target == null) return;
            var words = Describe(target);
            if (words.Length > 0) Narration.Look(words);
        }

        // Photo mode, the menus and dialogs over the world and cutscenes, as for the HUD's messages.
        private static bool Covered() =>
            PhotoMode.Active || GameRuntime.State.PauseMenuOpen || MenuController.IsVisible || ScreenHost.IsOpen
            || SystemDialogs.Open || (GameplayGate.Local & GateReason.Cutscene) != 0;

        private static bool Same(GameObject a, GameObject b) =>
            a == null ? b == null : b != null && a.Pointer == b.Pointer;

        // A pickup is read by its item's name; anything else by the words its prompt shows, when it shows any.
        private static string Describe(GameObject target)
        {
            var pickup = target.GetComponentInParent<PickUp>();
            if (pickup != null && pickup)
            {
                var item = ItemDatabaseManager._instance ? ItemDatabaseManager.ItemById(pickup._itemId) : null;
                var title = item != null && item && item._uiData != null ? item._uiData.GetTitleLocalized() : null;
                // As the label beside the prompt says it: a thing there is no room for is read as full.
                if (!string.IsNullOrWhiteSpace(title))
                    return PromptLabel.IsFull(pickup._itemId) ? title + ", " + LocalizationStartup.Text["hud.pickupFull"] : title;
            }
            // Every prompt the game shows on it, left to right as drawn.
            Shown.Clear();
            PromptLabel.Prompts(target.transform.root, Shown);
            var words = new List<(float X, string Words)>();
            foreach (var mark in Shown)
            {
                var said = PromptLabel.Said(mark);
                if (string.IsNullOrWhiteSpace(said) || words.Exists(entry => entry.Words == said)) continue;
                var ui = mark._uiGameObject;
                words.Add((ui.transform.position.x, said));
            }
            return string.Join(", ", words.OrderBy(entry => entry.X).Select(entry => entry.Words));
        }

        /// <summary>The console's "narration look": the game's marks nearest the middle of the view, with what they sit on.</summary>
        internal static string Dump()
        {
            var camera = Camera.main;
            if (camera == null || !camera) return "No camera.";
            var marks = LinkUiElement.LinkUiElements;
            if (marks == null) return "The game keeps no marks now.";
            var view = camera.transform;
            var found = new List<(float Angle, string Line)>();
            for (var i = 0; i < marks.Count; i++)
            {
                var mark = marks[i];
                if (mark == null || !mark) continue;
                var at = mark.transform.position + mark._worldSpaceOffset;
                var offset = at - view.position;
                var distance = offset.magnitude;
                if (distance > 30f) continue;
                var angle = Vector3.Angle(view.forward, offset);
                // Right and up of the view, for turning to it.
                var local = view.InverseTransformDirection(offset);
                var across = Mathf.Atan2(local.x, local.z) * Mathf.Rad2Deg;
                var up = Mathf.Atan2(local.y, new Vector2(local.x, local.z).magnitude) * Mathf.Rad2Deg;
                var line = new StringBuilder()
                    .Append(mark.IsActive ? "ACTIVE " : "       ")
                    .Append(Number(angle)).Append(" deg (right ").Append(Number(across)).Append(", up ").Append(Number(up)).Append(") ").Append(Number(distance)).Append(" m of ").Append(Number(mark._maxDistance))
                    .Append("  id=").Append(mark._uiElementId)
                    .Append("  text=").Append(mark._text)
                    .Append("  texture=").Append(mark._texture != null && mark._texture ? mark._texture.name : "-")
                    .Append("  enabled=").Append(mark.isActiveAndEnabled)
                    .Append("  on ").Append(PathOf(mark.transform, 4))
                    .Append("  [").Append(Components(mark.transform, 3)).Append(']');
                found.Add((angle, line.ToString()));
            }
            var text = new StringBuilder(Focus()).Append('\n');
            text.Append(found.Count == 0 ? "No marks within 30 m." : found.Count + " marks within 30 m, nearest the middle first:\n"
                + string.Join("\n", found.OrderBy(entry => entry.Angle).Take(Listed).Select(entry => entry.Line)));
            return text.ToString();
        }

        /// <summary>
        /// The console's "narration marks": every kind of mark the game keeps now, by its prompt and icon, with how many
        /// there are, the nearest one and what it sits on. The words a kind of prompt needs come from this list. "all"
        /// takes in every mark loaded, the ones out of reach too (a slow search, for the console only); with a word after it,
        /// each mark of the kinds that contain it, nearest first.
        /// </summary>
        internal static string Kinds(bool all, string only = null)
        {
            var marks = all ? Resources.FindObjectsOfTypeAll<LinkUiElement>().ToList() : LinkUiElement.LinkUiElements?.ToArray().ToList();
            if (marks == null) return "The game keeps no marks now.";
            var camera = Camera.main;
            var from = camera != null && camera ? camera.transform.position : Vector3.zero;
            var kinds = new Dictionary<string, (int Count, float Nearest, Vector3 At, string Words, string On)>(StringComparer.Ordinal);
            var each = new List<(float Distance, string Line)>();
            for (var i = 0; i < marks.Count; i++)
            {
                var mark = marks[i];
                if (mark == null || !mark) continue;
                var key = (mark._uiElementId ?? "-") + "  " + (mark._texture != null && mark._texture ? mark._texture.name : "-");
                var at = mark.transform.position + mark._worldSpaceOffset;
                var distance = (at - from).magnitude;
                if (only != null)
                {
                    if (key.Contains(only, StringComparison.OrdinalIgnoreCase))
                        each.Add((distance, key + "  " + Number(distance) + " m at (" + Number(at.x) + ", " + Number(at.y) + ", " + Number(at.z) + ")  on "
                            + PathOf(mark.transform, 5) + "  [" + Components(mark.transform, 3) + "]"));
                    continue;
                }
                kinds.TryGetValue(key, out var kind);
                kind.Count++;
                if (kind.Count == 1 || distance < kind.Nearest)
                    (kind.Nearest, kind.At, kind.Words, kind.On) = (distance, at, mark._text, PathOf(mark.transform, 4) + "  [" + Components(mark.transform, 3) + "]");
                kinds[key] = kind;
            }
            if (only != null)
                return each.Count + " marks of kinds with \"" + only + "\":\n" + string.Join("\n", each.OrderBy(entry => entry.Distance).Take(Listed).Select(entry => entry.Line));
            var text = new StringBuilder(marks.Count + " marks of " + kinds.Count + " kinds:\n");
            foreach (var (key, kind) in kinds.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                text.Append(key).Append("  x").Append(kind.Count).Append("  nearest ").Append(Number(kind.Nearest)).Append(" m at (")
                    .Append(Number(kind.At.x)).Append(", ").Append(Number(kind.At.y)).Append(", ").Append(Number(kind.At.z)).Append(")")
                    .Append(string.IsNullOrWhiteSpace(kind.Words) ? "" : "  text=" + kind.Words).Append("  on ").Append(kind.On).Append('\n');
            return text.ToString();
        }

        // What the game would act on now: its grabber's focus, the object, what it carries and its pickup's item.
        private static string Focus()
        {
            if (!Grabber.IsFocused) return "Grabber: no focus.";
            var target = Grabber.FocusedItemGO;
            if (target == null || !target) return "Grabber: focused, no object.";
            var line = new StringBuilder("Grabber: focus " + PathOf(target.transform, 4) + "  score "
                + Number(Grabber.FocusedTargetScore) + "  [" + Components(target.transform, 3) + "]");
            var pickup = target.GetComponentInParent<PickUp>();
            if (pickup != null && pickup) line.Append("  pickup item ").Append(pickup._itemId);
            var words = Describe(target);
            line.Append(words.Length > 0 ? "  reads \"" + words + "\"" : "  reads nothing");
            return line.ToString();
        }

        private static string Number(float value) => value.ToString("0.0", CultureInfo.InvariantCulture);

        private static string PathOf(Transform at, int depth)
        {
            var names = new List<string>();
            for (var i = 0; i < depth && at != null; i++, at = at.parent) names.Add(at.name);
            names.Reverse();
            return string.Join("/", names);
        }

        // The component types on the mark's object and the parents above it, which say what the mark belongs to.
        private static string Components(Transform at, int depth)
        {
            var names = new List<string>();
            for (var i = 0; i < depth && at != null; i++, at = at.parent)
            {
                var parts = new List<string>();
                foreach (var component in at.GetComponents<Component>())
                {
                    if (component == null || !component) continue;
                    var name = component.GetIl2CppType().Name;
                    if (name is "Transform" or "LinkUiElement") continue;
                    parts.Add(name);
                }
                names.Add(parts.Count == 0 ? "-" : string.Join(",", parts));
            }
            return string.Join(" | ", names);
        }
    }
}
