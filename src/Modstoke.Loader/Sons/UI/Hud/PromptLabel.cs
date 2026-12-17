// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using global::Sons.Gameplay;
using global::Sons.Gui.Input;
using global::Sons.Inventory;
using global::Sons.Items.Core;
using Modstoke.Localization;
using Modstoke.Sons;
using TheForest.Utils;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace Modstoke.Loader
{
    /// <summary>
    /// Words for the game's interaction prompts. The game draws each prompt as an icon over a key: it says what to press,
    /// not what the press does. A take prompt gets the thing's name and how many the player carries of how many they can
    /// ("Rope 2 / 10", and Full before the press finds out); any other prompt gets its action ("Open", "Sleep"). A store
    /// (a rack of sticks, a log holder) has a key to take and a key to store: each gets its word, and the store's count
    /// goes on the plate in place of the game's own bare one ("Take 5 / 30"). The words sit on a plate as tall as the
    /// game's key and against its right, clear of the game's arrows, so key and words read as one prompt. Where the game
    /// shows prompts side by side (save and sleep at a tent), each one's words go under its own key.
    /// </summary>
    internal static class PromptLabel
    {
        // Under the toasts and the break-free plate.
        private const int SortingOrder = 110;
        // Design units on the front end's 860-unit screen height. The plate takes the game's key's height (Under of it
        // below a key); Height is for a prompt whose key can't be found.
        private const float NameSize = 17f, CountSize = 15f, Gap = 4f, Pad = 11f, Between = 10f, Spill = 10f, Height = 38f, Under = 0.75f;
        private const float PollSeconds = 0.1f, InSeconds = 0.14f, OutSeconds = 0.1f;
        // More than the game shows at once anywhere seen (two at a tent, three at Kelvin).
        private const int Most = 6;
        // Which keys of a prompt a label is for: the whole prompt, or a store's take or store.
        private const int Whole = 0, Taking = 1, Placing = 2;
        private static readonly List<Label> Labels = new();
        private static readonly List<LinkUiElement> Showing = new();
        private static readonly List<(LinkUiElement Mark, int Part)> Shown = new();
        private static readonly List<TMP_Text> Muted = new(), Quiet = new();
        private static readonly List<(Vector2 Low, Vector2 High)> Boxes = new();
        private static readonly List<Label> Row = new();
        private static readonly HashSet<string> Wordless = new(StringComparer.Ordinal);
        private static GameObject _canvas;
        private static bool _failed, _contrast;
        private static float _unit, _last, _nextPoll;
        private static bool _pad;
        private static int _rebinds;
        private static int _screenHeight;

        // One prompt's words: the prompt they belong to, what they say, and the plate they are drawn on.
        private sealed class Label
        {
            internal LinkUiElement Mark;
            internal IntPtr MarkPointer;
            internal int Part;
            internal PickUp Pickup;
            internal InWorldLayoutItemGroup Store;
            internal int ItemId;
            internal string Title, CountText = "";
            internal bool Full, Blocked;
            // The game's pooled prompt it follows, its parts and the cap behind the key's letter.
            internal GameObject Ui;
            internal Graphic[] Parts = Array.Empty<Graphic>(), Letters = Array.Empty<Graphic>(), Glyphs = Array.Empty<Graphic>();
            internal Graphic Key;
            internal bool Overlay;
            internal Camera Camera;
            internal RectTransform Root;
            internal CanvasGroup Group;
            internal TextMeshProUGUI Name, Count;
            internal float Alpha, DrawnAlpha = -1f, ShownHeight = -1f, ShownLeast = -1f, Width, PlateHeight;
            internal string ShownName, ShownCount;
            internal bool ShownFull, ShownBlocked, Drawn = true;
            // This frame: whether its prompt shows, the key's corners in screen pixels, and where the plate goes.
            internal bool Wanted, Below;
            internal Vector2 KeyLow, KeyHigh, At, Wished;
            internal float Clear, Floor, Shift;
        }

        internal static void Tick()
        {
            if (_failed || GameBuild.IsDedicatedServer) return;
            var now = Time.unscaledTime;
            var dt = Math.Min(now - _last, 0.1f);
            _last = now;
            try
            {
                if (now >= _nextPoll)
                {
                    _nextPoll = now + PollSeconds;
                    Poll();
                }
                var any = false;
                foreach (var label in Labels)
                {
                    label.Wanted = label.Mark != null && !string.IsNullOrEmpty(label.Title) && Anchor(label);
                    any |= label.Wanted || label.Alpha > 0f;
                }
                if (!any) return;
                Measure();
                Lay();
                foreach (var label in Labels)
                {
                    if (!label.Wanted && label.Alpha <= 0f) continue;
                    label.Alpha = VoiceBars.Step(label.Alpha, label.Wanted ? 1f : 0f, dt / (label.Wanted ? InSeconds : OutSeconds));
                    Show(label, label.Alpha > 0f);
                    if (!label.Drawn) continue;
                    // Fading out it stays where it was, rather than following a prompt that has gone.
                    if (label.Wanted) label.Root.anchoredPosition = label.At;
                    if (label.Alpha != label.DrawnAlpha) label.Group.alpha = label.DrawnAlpha = label.Alpha;
                }
            }
            catch (Exception error)
            {
                _failed = true;
                RuntimeEntryPoint.LogSource?.LogWarning("The prompt labels stopped: " + error);
                if (_canvas != null && _canvas) Object.Destroy(_canvas);
                foreach (var text in Muted)
                    if (Toast.Alive(text)) text.enabled = true;
                Muted.Clear();
            }
        }

        /// <summary>Whether the player carries all they can of an item; false when the game sets no limit.</summary>
        internal static bool IsFull(int itemId)
        {
            var inventory = LocalPlayer._Inventory_k__BackingField;
            if (!Toast.Alive(inventory)) return false;
            var most = inventory.GetMaxAmountOf(itemId);
            return most > 0 && inventory.AmountOf(itemId, true, false) >= most;
        }

        /// <summary>The game's prompts on screen now: all of them, or only those on one thing when a root is given.</summary>
        internal static void Prompts(Transform root, List<LinkUiElement> into)
        {
            var marks = LinkUiElement.LinkUiElements;
            if (marks == null) return;
            for (var i = 0; i < marks.Count; i++)
            {
                var mark = marks[i];
                if (mark == null || !mark || !mark.IsActive) continue;
                if (root != null && mark.transform.root.Pointer != root.Pointer) continue;
                var ui = mark._uiGameObject;
                if (Toast.Alive(ui) && ui.activeInHierarchy && (mark._uiElementId ?? "").StartsWith("screen.", StringComparison.Ordinal))
                    into.Add(mark);
            }
        }

        /// <summary>
        /// What a prompt that is not a take does, in the player's language, and whether the game holds it back now (sleep
        /// before the player can). Null for a kind of prompt with no words yet; each such kind is logged once.
        /// </summary>
        internal static string Word(LinkUiElement mark, out bool blocked)
        {
            var id = mark._uiElementId ?? "";
            var icon = Icon(mark);
            var place = Place(mark);
            var action = Action(id, icon, place);
            blocked = action == "noSleep";
            if (action != null) return LocalizationStartup.Text["hud.prompt." + action];
            if (Wordless.Add(id + " " + icon + " " + place))
                RuntimeEntryPoint.LogSource?.LogInfo("No words yet for the game's prompt " + id + " (" + (icon.Length > 0 ? icon : "no icon") + ") on " + place + ".");
            return null;
        }

        // What the prompt is on: the object above it, or above the game's holder of prompt parts.
        private static string Place(LinkUiElement mark)
        {
            var place = mark.transform.parent;
            if (place != null && place.name is "_PickupGui_" or "ItemTemplatePickupGui" && place.parent != null) place = place.parent;
            return place != null ? place.name : mark.name;
        }

        // Each kind of prompt the game has, by its id and, where one id serves several actions, its icon and what it is on.
        private static string Action(string id, string icon, string place) => (id, icon) switch
        {
            ("screen.open", "ClimbIcon") or ("screen.climbRaft", _) or ("screen.openHatch", "LadderIcon") => "climb",
            ("screen.open", "UnlockIcon") => "unlock",
            ("screen.open", "PaddleIcon") => "row",
            ("screen.open", "3DPrintedResinIcon") => "refill",
            // Waking up tied after a fall in the cannibals' hands, and a body to carry.
            ("screen.open", "BodyIcon") => place == "BreakoutTrigger" ? "breakFree" : "carry",
            // The end's "get to the chopper" says nothing until seen in play.
            ("screen.open", "BackpackIcon") => null,
            ("screen.open", _) or ("screen.openHatch", _) => "open",
            // Another player, to hand items to, and the bag a player drops at death.
            ("screen.use", "BackpackIcon") => place == "ReceiveItemsInteractionTrigger" ? "giveItem" : "take",
            ("screen.sleep", _) => "sleep",
            ("screen.sleepDisabled", _) => "noSleep",
            ("screen.save", _) => "save",
            ("screen.storageInteract", "LeafIcon") => "feed",
            ("screen.storageInteract", "CraftedSpearIcon") => "reload",
            ("screen.storageInteract", _) => "store",
            ("screen.take", "CraftedSpearIcon") => "trigger",
            ("screen.take" or "screen.takeAndUse" or "screen.takeAndConsume" or "screen.takeAndConsumeKnownGood", _) => "take",
            ("screen.interact", "PushHandIcon") => "push",
            ("screen.interact", "RopeGunIcon") => "ride",
            ("screen.kickWindow", _) => "kick",
            ("screen.logSled", "GolfCartIcon") => "drive",
            ("screen.logSled", "ComfortIcon") => "getIn",
            ("screen.logSled", _) => "grab",
            ("screen.revivePlayer", "HealIcon") => "revive",
            ("screen.revivePlayer", _) => "helpUp",
            ("screen.shoulderTap", _) => "tapShoulder",
            ("screen.shoulderTapOption", "BackpackIcon") => "giveItem",
            ("screen.shoulderTapOption", _) => "orders",
            ("screen.igniteFire", _) => "light",
            ("screen.openCookingBag", _) => "cook",
            ("screen.resetTrap", _) => "reset",
            ("screen.escape", _) => "breakFree",
            // Water and the pots and flasks it fills, whose prompts get their id from the script that shows them.
            (_, "EatIcon" or "WaterDropIcon") => "drink",
            (_, "CookingPotIcon" or "3DPrintedFlaskIcon") => "fill",
            _ => null,
        };

        // Ten times a second: the prompts the game shows, a label for each of their keys, and the counts beside them.
        private static void Poll()
        {
            Showing.Clear();
            Shown.Clear();
            // The game swaps a key's cap for a pad's button when the device changes, and builds the button a moment
            // later: each label finds its prompt's parts again, on this poll and the next.
            var pad = FrontInput.PadActive;
            if (pad != _pad) (_pad, _rebinds) = (pad, 2);
            if (_rebinds > 0)
            {
                _rebinds--;
                foreach (var label in Labels) label.Ui = null;
            }
            if (GameRuntime.IsWorldLoaded && HudComposer.Context is (HudContext.InWorld or HudContext.Aiming)) Prompts(null, Showing);
            // A store's prompt is two in one, take on one key and store on another, each shown while it can be done.
            foreach (var mark in Showing)
            {
                var toggler = Store(mark);
                if (toggler == null)
                {
                    Shown.Add((mark, Whole));
                    continue;
                }
                if (Active(toggler._takeUiElement)) Shown.Add((mark, Taking));
                if (Active(toggler._placeUiElement)) Shown.Add((mark, Placing));
            }
            // A prompt that has gone lets its label go; the label fades where it was.
            foreach (var label in Labels)
                if (label.Mark != null && !Shown.Exists(shown => shown.Mark.Pointer == label.MarkPointer && shown.Part == label.Part)) label.Mark = null;
            foreach (var (mark, part) in Shown)
            {
                if (Labels.Exists(label => label.Mark != null && label.MarkPointer == mark.Pointer && label.Part == part)) continue;
                // The same prompt back while its label still fades takes it up again; a new one comes in from nothing.
                var free = Labels.FirstOrDefault(label => label.Mark == null && label.MarkPointer == mark.Pointer && label.Part == part)
                    ?? Labels.FirstOrDefault(label => label.Mark == null && label.Alpha <= 0f);
                if (free == null && Labels.Count < Most) Labels.Add(free = new Label());
                if (free != null) Take(free, mark, part);
            }
            var inventory = LocalPlayer._Inventory_k__BackingField;
            foreach (var label in Labels)
            {
                if (label.Mark == null) continue;
                if (label.Part != Whole)
                {
                    Stored(label);
                    continue;
                }
                if (label.Pickup == null) continue;
                int carried = 0, most = 0;
                if (Toast.Alive(inventory))
                {
                    carried = inventory.AmountOf(label.ItemId, true, false);
                    most = inventory.GetMaxAmountOf(label.ItemId);
                }
                label.Full = most > 0 && carried >= most;
                // One of a kind (most 1) says nothing until it is full; a stack says how far it has to go.
                label.CountText = label.Full ? LocalizationStartup.Text["hud.pickupFull"] : most > 1 ? Count(carried) + " / " + Count(most) : "";
            }
            Silence();
        }

        private static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);

        // A store's count, on its take while that shows and else on its store: one count, as the game shows one. Amber
        // when the store is full.
        private static void Stored(Label label)
        {
            label.CountText = "";
            label.Full = false;
            if (!Toast.Alive(label.Store)) return;
            var bearer = Shown.Exists(shown => shown.Mark.Pointer == label.MarkPointer && shown.Part == Taking) ? Taking : Placing;
            var most = label.Store.MaxAmount;
            if (label.Part != bearer || most <= 0) return;
            var held = label.Store.GetCurrentCount();
            label.Full = held >= most;
            label.CountText = Count(held) + " / " + Count(most);
        }

        // The game's own count on a store's prompt ("5/30", bare white left of the key, lost on bright ground) is hidden
        // while a label carries the count, and shown again when the label lets go.
        private static void Silence()
        {
            Quiet.Clear();
            foreach (var label in Labels)
            {
                if (label.Mark == null || label.CountText.Length == 0 || label.Part == Whole) continue;
                var toggler = Store(label.Mark);
                var readout = toggler != null ? toggler._countReadoutUiElement : null;
                if (Toast.Alive(readout)) Quiet.Add(readout);
            }
            for (var i = Muted.Count - 1; i >= 0; i--)
            {
                var text = Muted[i];
                if (Quiet.Exists(quiet => quiet.Pointer == text.Pointer)) continue;
                if (Toast.Alive(text)) text.enabled = true;
                Muted.RemoveAt(i);
            }
            foreach (var text in Quiet)
            {
                if (text.enabled) text.enabled = false;
                if (!Muted.Exists(muted => muted.Pointer == text.Pointer)) Muted.Add(text);
            }
        }

        // The take and store keys of a store's prompt; null for any other prompt, a feeder or a trap's reload included.
        private static InWorldLayoutItemInteractionUiToggler Store(LinkUiElement mark)
        {
            var ui = mark._uiGameObject;
            if (!Toast.Alive(ui) || Action(mark._uiElementId ?? "", Icon(mark), Place(mark)) != "store") return null;
            var toggler = ui.GetComponent<InWorldLayoutItemInteractionUiToggler>();
            return Toast.Alive(toggler) ? toggler : null;
        }

        private static string Icon(LinkUiElement mark) => mark._texture != null && mark._texture ? mark._texture.name : "";

        private static bool Active(GameObject part) => Toast.Alive(part) && part.activeInHierarchy;

        // The store a storage prompt belongs to: the layout group on the same thing that links this prompt.
        private static InWorldLayoutItemGroup StoreOf(LinkUiElement mark)
        {
            foreach (var group in mark.transform.root.GetComponentsInChildren<InWorldLayoutItemGroup>(true))
                if (Toast.Alive(group) && group._linkUiElement != null && group._linkUiElement.Pointer == mark.Pointer) return group;
            return null;
        }

        /// <summary>What narration says for one of the game's prompts: its action, or a store's take and store, and Full when it is.</summary>
        internal static string Said(LinkUiElement mark)
        {
            if (!string.IsNullOrWhiteSpace(mark._text)) return mark._text;
            var toggler = Store(mark);
            if (toggler == null) return Word(mark, out _);
            var words = new List<string>();
            if (Active(toggler._takeUiElement)) words.Add(LocalizationStartup.Text["hud.prompt.take"]);
            if (Active(toggler._placeUiElement)) words.Add(LocalizationStartup.Text["hud.prompt.store"]);
            var store = StoreOf(mark);
            if (Toast.Alive(store) && store.MaxAmount > 0 && store.GetCurrentCount() >= store.MaxAmount) words.Add(LocalizationStartup.Text["hud.pickupFull"]);
            return string.Join(", ", words);
        }

        private static void Take(Label label, LinkUiElement mark, int part)
        {
            if (label.MarkPointer != mark.Pointer || label.Part != part) label.Alpha = 0f;
            label.Mark = mark;
            label.MarkPointer = mark.Pointer;
            label.Part = part;
            label.Ui = null;
            label.Parts = label.Letters = Array.Empty<Graphic>();
            label.Key = null;
            label.CountText = "";
            label.Full = label.Blocked = false;
            label.Store = null;
            if (part != Whole)
            {
                label.Pickup = null;
                label.Store = StoreOf(mark);
                label.Title = LocalizationStartup.Text[part == Taking ? "hud.prompt.take" : "hud.prompt.store"];
                return;
            }
            var pickup = mark.GetComponentInParent<PickUp>();
            label.Pickup = Toast.Alive(pickup) ? pickup : null;
            label.Title = null;
            if (label.Pickup != null)
            {
                // A game item lying in the world gives its replacement when taken, so the prompt names that.
                label.ItemId = WeaponItems.TryGetStanding(pickup._itemId, out var standing) ? standing : pickup._itemId;
                var item = ItemDatabaseManager._instance ? ItemDatabaseManager.ItemById(label.ItemId) : null;
                label.Title = item != null && item && item._uiData != null ? item._uiData.GetTitleLocalized() : null;
            }
            if (!string.IsNullOrWhiteSpace(label.Title)) return;
            label.Pickup = null;
            label.Title = Word(mark, out label.Blocked);
        }

        // Where the game's key is this frame, in screen pixels (the icon sits above it). False while the game draws no
        // prompt (the thing is out of reach, the world UI is off, a menu is up).
        private static bool Anchor(Label label)
        {
            var mark = label.Mark;
            if (!Toast.Alive(mark) || !mark.IsActive) return false;
            var ui = mark._uiGameObject;
            if (!Toast.Alive(ui) || !ui.activeInHierarchy) return false;
            if (label.Ui == null || !Toast.Alive(label.Ui) || label.Ui.Pointer != ui.Pointer) Bind(label, ui);
            // The key's letter showing now: the game keeps two and shows one, by the device in hand.
            var letter = Vector2.zero;
            var lettered = false;
            foreach (var part in label.Letters)
            {
                if (!Visible(part)) continue;
                var (a, b) = Corners(label, part);
                (letter, lettered) = ((a + b) / 2, true);
                break;
            }
            // The whole prompt, and the key: the smallest image showing under the letter, or on a pad (no letter) the
            // largest button the game's input icon shows.
            float left = float.MaxValue, right = float.MinValue, low = float.MaxValue, high = float.MinValue, area = float.MaxValue, button = 0f;
            Vector2 capLow = default, capHigh = default;
            label.Key = null;
            Boxes.Clear();
            foreach (var part in label.Parts)
            {
                if (!Visible(part)) continue;
                var (a, b) = Corners(label, part);
                Boxes.Add((a, b));
                left = Math.Min(left, a.x);
                right = Math.Max(right, b.x);
                low = Math.Min(low, a.y);
                high = Math.Max(high, b.y);
                var size = (b.x - a.x) * (b.y - a.y);
                if (!lettered)
                {
                    if (size > button && Array.IndexOf(label.Glyphs, part) >= 0) (button, capLow, capHigh, label.Key) = (size, a, b, part);
                    continue;
                }
                if (part.TryCast<Image>() == null || letter.x < a.x || letter.x > b.x || letter.y < a.y || letter.y > b.y) continue;
                if (size >= area) continue;
                (area, capLow, capHigh, label.Key) = (size, a, b, part);
            }
            if (right < left) return false;
            if (label.Key != null)
            {
                (label.KeyLow, label.KeyHigh) = (capLow, capHigh);
                // Clear of what the game draws around the key: a store's arrow on its right, a pad's hold ring round it.
                (label.Clear, label.Floor) = (capHigh.x, capLow.y);
                foreach (var (a, b) in Boxes)
                {
                    var across = (a.x + b.x) / 2;
                    var middle = (a.y + b.y) / 2;
                    if (middle >= capLow.y && middle <= capHigh.y && b.x > capHigh.x && a.x >= 2 * capLow.x - capHigh.x)
                        label.Clear = Math.Max(label.Clear, b.x);
                    if (across >= capLow.x && across <= capHigh.x && a.y < capLow.y && b.y > capLow.y && a.y >= 2 * capLow.y - capHigh.y)
                        label.Floor = Math.Min(label.Floor, a.y);
                }
            }
            else
            {
                // No key to find: a key-sized box at the prompt's right, level with its middle.
                var half = Height * Math.Max(0.25f, Screen.height / FrontEnd.DesignHeight) / 2;
                var middle = (low + high) / 2;
                (label.KeyLow, label.KeyHigh) = (new Vector2(right - 2 * half, middle - half), new Vector2(right, middle + half));
                (label.Clear, label.Floor) = (right, label.KeyLow.y);
            }
            return float.IsFinite(label.KeyLow.x) && float.IsFinite(label.KeyHigh.y) && label.KeyHigh.y - label.KeyLow.y > 1f;
        }

        // The prompt's parts (a store's take or store only, for those), once per pooled prompt the game hands this mark,
        // the short texts among them that can be its key's letter, and the buttons the game's input icon puts up.
        private static void Bind(Label label, GameObject ui)
        {
            label.Ui = ui;
            var toggler = label.Part == Whole ? null : Store(label.Mark);
            var root = toggler == null ? ui : label.Part == Taking ? toggler._takeUiElement : toggler._placeUiElement;
            label.Parts = (Toast.Alive(root) ? root : ui).GetComponentsInChildren<Graphic>(true).ToArray();
            label.Letters = label.Parts.Where(part =>
            {
                var text = part.TryCast<TMP_Text>();
                return text != null && !string.IsNullOrWhiteSpace(text.text) && text.text.Trim().Length <= 3;
            }).ToArray();
            label.Glyphs = label.Parts.Where(part =>
            {
                var holder = part.transform.parent;
                return holder != null && Toast.Alive(holder.GetComponent<DynamicInputIcon>());
            }).ToArray();
            var canvas = label.Parts.Length > 0 && Toast.Alive(label.Parts[0].canvas) ? label.Parts[0].canvas.rootCanvas : null;
            label.Overlay = canvas == null || canvas.renderMode == RenderMode.ScreenSpaceOverlay;
            label.Camera = canvas != null ? canvas.worldCamera : null;
        }

        private static bool Visible(Graphic part) =>
            Toast.Alive(part) && part.isActiveAndEnabled && part.color.a > 0.01f;

        // Lower left and upper right of a part, in screen pixels.
        private static (Vector2 Low, Vector2 High) Corners(Label label, Graphic part)
        {
            var rect = part.rectTransform;
            var box = rect.rect;
            var a = ToScreen(label, rect.TransformPoint(new Vector3(box.xMin, box.yMin, 0f)));
            var b = ToScreen(label, rect.TransformPoint(new Vector3(box.xMax, box.yMax, 0f)));
            return (Vector2.Min(a, b), Vector2.Max(a, b));
        }

        private static Vector2 ToScreen(Label label, Vector3 world) =>
            label.Overlay ? world : RectTransformUtility.WorldToScreenPoint(label.Camera, world);

        // Where each shown plate goes: against the right of its key when the key is alone on its row, under it when
        // other prompts share the row (beside it the words would cover the next key).
        private static void Lay()
        {
            var u = _unit;
            foreach (var label in Labels)
            {
                if (!label.Wanted) continue;
                label.Below = Labels.Exists(other => other != label && other.Wanted && SameRow(label, other));
                var keyHeight = label.KeyHigh.y - label.KeyLow.y;
                if (label.Below)
                {
                    Paint(label, keyHeight * Under, label.KeyHigh.x - label.KeyLow.x);
                    label.At = label.Wished = new Vector2((label.KeyLow.x + label.KeyHigh.x - label.Width) / 2, label.Floor - Gap * u - label.PlateHeight / 2);
                }
                else
                {
                    Paint(label, keyHeight, 0f);
                    label.At = new Vector2(label.Clear + Gap * u, (label.KeyLow.y + label.KeyHigh.y) / 2);
                }
            }
            Spread();
        }

        // Keys whose middles are within half a key's height of each other; a store's take and store keys, stacked and
        // offset, are not.
        private static bool SameRow(Label a, Label b) =>
            Math.Abs(a.KeyLow.y + a.KeyHigh.y - b.KeyLow.y - b.KeyHigh.y) / 2 < (a.KeyHigh.y - a.KeyLow.y + b.KeyHigh.y - b.KeyLow.y) / 4;

        // Words under keys side by side can be wider than the keys are apart ("Speichern", "Schlafen"): each plate is
        // pushed right of the one before it on its row, then the row moves back so it stays centred on its keys.
        private static void Spread()
        {
            Row.Clear();
            foreach (var label in Labels)
                if (label.Wanted && label.Below) Row.Add(label);
            if (Row.Count < 2) return;
            Row.Sort((a, b) => a.At.x.CompareTo(b.At.x));
            var space = 2 * Gap * _unit;
            for (var i = 1; i < Row.Count; i++)
                for (var j = i - 1; j >= 0; j--)
                {
                    if (!SameRow(Row[i], Row[j])) continue;
                    Row[i].At.x = Math.Max(Row[i].At.x, Row[j].At.x + Row[j].Width + space);
                    break;
                }
            foreach (var label in Row)
            {
                float moved = 0f, count = 0f;
                foreach (var other in Row)
                    if (SameRow(label, other)) (moved, count) = (moved + other.At.x - other.Wished.x, count + 1f);
                label.Shift = moved / count;
            }
            foreach (var label in Row) label.At.x = MathF.Round(label.At.x - label.Shift);
        }

        private static void Paint(Label label, float height, float least)
        {
            // The game eases its prompt's size in as it appears; whole pixels keep the plate from shimmering after it.
            height = MathF.Round(height);
            least = MathF.Round(least);
            if (label.Title == label.ShownName && label.CountText == label.ShownCount && label.Full == label.ShownFull
                && label.Blocked == label.ShownBlocked && height == label.ShownHeight && least == label.ShownLeast) return;
            (label.ShownName, label.ShownCount, label.ShownFull, label.ShownBlocked, label.ShownHeight, label.ShownLeast)
                = (label.Title, label.CountText, label.Full, label.Blocked, height, least);
            var u = _unit;
            var nameWidth = label.Name.GetPreferredValues(label.Title).x + 2 * u;
            var countWidth = label.CountText.Length != 0 ? label.Count.GetPreferredValues(label.CountText).x + 2 * u : 0f;
            var words = nameWidth + (countWidth > 0f ? Between * u + countWidth : 0f);
            // At least as wide as the key above it, the words in the middle.
            var width = MathF.Round(Math.Max(words + 2 * Pad * u, least));
            var x = (width - words) / 2;
            label.Name.text = label.Title;
            label.Name.color = label.Blocked ? MenuKit.Amber : MenuKit.Ink;
            label.Name.rectTransform.At(x, 0, nameWidth, height);
            label.Count.gameObject.SetActive(countWidth > 0f);
            if (countWidth > 0f)
            {
                label.Count.text = label.CountText;
                label.Count.color = label.Full ? MenuKit.Amber : MenuKit.Muted;
                label.Count.rectTransform.At(x + nameWidth + Between * u, 0, countWidth, height);
            }
            label.Root.sizeDelta = new Vector2(width, height);
            (label.Width, label.PlateHeight) = (width, height);
        }

        // Sized from the screen's height as the HUD's other plates are, and built again when that or the contrast changes.
        private static void Measure()
        {
            var height = Screen.height;
            var again = height != _screenHeight || MenuKit.Contrast != _contrast;
            if (_canvas == null || !_canvas)
            {
                _canvas = new GameObject("Modstoke Prompt Labels");
                Object.DontDestroyOnLoad(_canvas);
                var canvas = _canvas.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = SortingOrder;
                again = true;
            }
            if (again)
            {
                (_screenHeight, _contrast) = (height, MenuKit.Contrast);
                _unit = Math.Max(0.25f, height / FrontEnd.DesignHeight);
                foreach (var label in Labels)
                {
                    if (label.Root is not null && label.Root) Object.Destroy(label.Root.gameObject);
                    label.Root = null;
                }
            }
            foreach (var label in Labels)
                if (label.Root is null || !label.Root) Build(label);
        }

        private static void Build(Label label)
        {
            var u = _unit;
            var root = label.Root = MenuKit.Box(_canvas.transform, "Label");
            root.anchorMin = root.anchorMax = Vector2.zero;
            root.pivot = new Vector2(0f, 0.5f);
            label.Group = root.gameObject.AddComponent<CanvasGroup>();
            label.Group.interactable = false;
            label.Group.blocksRaycasts = false;
            MenuKit.GlowBehind(root, Spill * u, 0.45f);
            MenuKit.Fill(MenuKit.Box(root, "Plate").Place(0, 0, 1, 1), Glyphs.Keycap, MenuKit.HudPlate);
            label.Name = MenuKit.Text(root, "Name", "", NameSize * u, true, MenuKit.Ink);
            label.Count = MenuKit.Text(root, "Count", "", CountSize * u, true, MenuKit.Muted);
            label.DrawnAlpha = label.ShownHeight = label.ShownLeast = -1f;
            label.ShownName = label.ShownCount = null;
            label.Drawn = true;
        }

        private static void Show(Label label, bool shown)
        {
            if (shown == label.Drawn) return;
            label.Drawn = shown;
            label.Root.gameObject.SetActive(shown);
        }

        /// <summary>
        /// The console's "gameplay.hud prompts": each prompt with words, what they say and where they are drawn; "all" adds
        /// the hidden parts and where each part sits in the game's prompt.
        /// </summary>
        internal static string Describe(bool all = false)
        {
            var lines = new List<string>();
            foreach (var label in Labels)
            {
                if (label.Mark == null && label.Alpha <= 0f) continue;
                var mark = label.Mark;
                lines.Add((label.Pickup != null ? "item " + label.ItemId + " " : "") + "\"" + label.Title + "\""
                    + (label.CountText.Length > 0 ? " count \"" + label.CountText + "\"" : "") + (label.Full ? " (full)" : "") + (label.Blocked ? " (held back)" : "")
                    + ", alpha " + label.Alpha.ToString("0.00", CultureInfo.InvariantCulture)
                    + (label.Part == Taking ? ", its take" : label.Part == Placing ? ", its store" : "")
                    + (mark == null ? ", prompt gone" : ", prompt " + mark._uiElementId + " " + (mark._texture != null && mark._texture ? mark._texture.name : "-")
                        + ", " + (label.Overlay ? "overlay" : "camera") + " canvas"));
                foreach (var part in label.Parts)
                {
                    if (!Toast.Alive(part) || !all && !Visible(part)) continue;
                    var (a, b) = Corners(label, part);
                    var text = part.TryCast<TMP_Text>();
                    lines.Add("  " + (part.Pointer == (label.Key?.Pointer ?? IntPtr.Zero) ? "KEY " : "    ") + (all ? Within(part.transform, label.Ui) : part.name) + " "
                        + part.GetIl2CppType().Name + (text != null ? " \"" + text.text + "\"" : "") + (Visible(part) ? "" : " hidden") + " at " + Pixels(a) + " to " + Pixels(b));
                }
                if (all && Toast.Alive(label.Ui))
                    foreach (var behaviour in label.Ui.GetComponentsInChildren<MonoBehaviour>(true))
                        if (behaviour.TryCast<Graphic>() == null)
                            lines.Add("    component " + behaviour.GetIl2CppType().Name + " on " + Within(behaviour.transform, label.Ui)
                                + (behaviour.isActiveAndEnabled ? "" : " (off)"));
                if (label.Wanted)
                    lines.Add("  key " + Pixels(label.KeyLow) + " to " + Pixels(label.KeyHigh) + ", plate " + (label.Below ? "under" : "beside")
                        + " at " + Pixels(label.At) + " size " + Pixels(new Vector2(label.Width, label.PlateHeight)));
            }
            if (Muted.Count > 0) lines.Add("the game's own count hidden on " + Muted.Count + " prompt(s)");
            if (_failed) lines.Add("stopped after an error");
            return lines.Count > 0 ? string.Join("\n", lines)
                : "No prompts shown (context " + HudComposer.Context + ", " + Labels.Count + " labels built).";
        }

        // A part's place under the game's prompt object, as a path.
        private static string Within(Transform part, GameObject ui)
        {
            var path = part.name;
            for (var at = part.parent; at != null && Toast.Alive(ui) && at.Pointer != ui.transform.Pointer; at = at.parent) path = at.name + "/" + path;
            return path;
        }

        private static string Pixels(Vector2 value) =>
            "(" + value.x.ToString("0", CultureInfo.InvariantCulture) + ", " + value.y.ToString("0", CultureInfo.InvariantCulture) + ")";
    }
}
