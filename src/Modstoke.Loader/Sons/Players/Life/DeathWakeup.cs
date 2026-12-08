// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using HarmonyLib;
using Modstoke.Loader;
using global::Sons.Areas;
using global::Sons.Cutscenes;
using TheForest.Utils;
using UnityEngine;
using UnityEngine.InputSystem;
using GameInput = global::Sons.Input.InputSystem;

namespace Modstoke.Sons
{
    // A first death wakes the player at a death marker: by default the closest one in an enabled
    // cave or bunker group, or one a trigger or the killer picked. The wake-up then waits for the
    // game's Open action, held, before the player breaks free. Its own prompt for that sits in the
    // dark wake-up scene and can't be seen, so the HUD shows one (BreakFreePrompt) from what this
    // class reads. When the game finds no marker it only logs an error, which a release build
    // drops, and the player stays in the death view for good; the nearest marker of any kind is
    // used instead.
    internal static class DeathWakeup
    {
        private static readonly DeathCutsceneType[] Kinds =
        {
            DeathCutsceneType.InCoffin, DeathCutsceneType.OnEffigy, DeathCutsceneType.InSpittle,
            DeathCutsceneType.UnderBodies, DeathCutsceneType.UnderWater
        };
        private const AreaMask AnyArea = AreaMask.All | AreaMask.Raft;
        private static bool _attempted, _promptSeen;
        private static DeathCutsceneType? _watching;
        private static PlayerDeathCutsceneBase _cutscene;
        private static InputAction _breakOut;
        private static float _watchUntil, _nextScan, _holdStart = -1f, _holdSeconds = 1f;

        /// <summary>Whether a local wake-up is waiting for the player to hold its break-out input.</summary>
        internal static bool BreakOutWaiting { get; private set; }

        /// <summary>How far through the hold the player is, 0 to 1.</summary>
        internal static float HoldProgress => _holdStart < 0 ? 0f : Mathf.Clamp01((Time.unscaledTime - _holdStart) / _holdSeconds);

        internal static void Install(HarmonySupportSnapshot support, Action<string> warning)
        {
            if (_attempted) return;
            _attempted = true;
            if (support?.SafeForHarmonyPatches != true) return;
            try
            {
                var start = AccessTools.Method(typeof(PlayerDeathCutsceneBase), nameof(PlayerDeathCutsceneBase.SelectAndStartDeathCutscene),
                    new[] { typeof(Animator), typeof(camFollowHead), typeof(PlayerDeathCutsceneMarker) })
                    ?? throw new MissingMethodException("The death cutscene start was not found.");
                new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-death-wakeup").Patch(start,
                    prefix: new HarmonyMethod(typeof(DeathWakeup), nameof(BeforeStart)) { priority = Priority.Low },
                    finalizer: new HarmonyMethod(typeof(DeathWakeup), nameof(AfterStart)));
            }
            catch (Exception error) { warning?.Invoke("Death wake-up guard unavailable: " + error.Message); }
        }

        // A joining player's marker comes from the server by hash; only a local pick is replaced.
        private static void BeforeStart(bool __runOriginal, ref PlayerDeathCutsceneMarker __2)
        {
            if (!__runOriginal) return;
            if (Live(__2))
            {
                RuntimeEntryPoint.LogSource?.LogInfo("Death wake-up: " + __2._deathCutsceneType + " at " + __2._markerId + ".");
                Watch(__2._deathCutsceneType);
                return;
            }
            if (BoltNetwork.isConnected && BoltNetwork.isClient && !BoltNetwork.isServer) return;
            try
            {
                var player = LocalPlayer.Transform;
                if (!Live(player)) return;
                var position = player.position;
                if (TryNearest(position, out var marker, out var distance))
                {
                    __2 = marker;
                    RuntimeEntryPoint.LogSource?.LogWarning("Death wake-up: the game found no wake-up spot, so the player wakes at the nearest one ("
                        + marker._deathCutsceneType + ", " + Mathf.RoundToInt(distance) + " m away).");
                    Watch(marker._deathCutsceneType);
                }
                else RuntimeEntryPoint.LogSource?.LogWarning("Death wake-up: no wake-up spot is loaded anywhere, so the game cannot wake the player. "
                    + Describe(position));
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Death wake-up could not look for a spot: " + error.Message);
            }
        }

        private static Exception AfterStart(Exception __exception)
        {
            if (__exception != null)
                RuntimeEntryPoint.LogSource?.LogWarning("Death wake-up: the game's wake-up failed: " + __exception.Message);
            return __exception;
        }

        private static void Watch(DeathCutsceneType kind)
        {
            _watching = kind;
            _cutscene = null;
            _breakOut = null;
            _promptSeen = false;
            _holdStart = -1f;
            _nextScan = 0f;
            _watchUntil = Time.unscaledTime + 300f;
        }

        /// <summary>Follows a wake-up from its start until the player has broken free.</summary>
        internal static void Tick()
        {
            if (_watching == null) return;
            try
            {
                var now = Time.unscaledTime;
                if (!Live(_cutscene) && now >= _nextScan)
                {
                    _nextScan = now + 0.25f;
                    _cutscene = FindRunning(_watching.Value);
                }
                // The game shows its prompt for exactly as long as it waits for the hold.
                var waiting = Live(_cutscene) && _cutscene.isActiveAndEnabled
                    && Live(_cutscene._breakoutPrompt) && _cutscene._breakoutPrompt.activeInHierarchy;
                if (waiting && _breakOut == null)
                {
                    _breakOut = GameInput.GetInputActionFromName(GameInput.Actions.Open);
                    if (_breakOut != null) _holdSeconds = HoldSeconds(_breakOut);
                }
                BreakOutWaiting = waiting && _breakOut != null;
                if (BreakOutWaiting)
                {
                    _promptSeen = true;
                    var phase = _breakOut.phase;
                    if (phase is InputActionPhase.Started or InputActionPhase.Performed) { if (_holdStart < 0) _holdStart = now; }
                    else _holdStart = -1f;
                }
                else if (_promptSeen || now > _watchUntil) Stop();
            }
            catch (Exception error)
            {
                Stop();
                RuntimeEntryPoint.LogSource?.LogWarning("Death wake-up stopped following its break-out: " + error.Message);
            }
        }

        private static void Stop()
        {
            _watching = null;
            _cutscene = null;
            _breakOut = null;
            BreakOutWaiting = false;
            _holdStart = -1f;
        }

        /// <summary>The break-out's binding for a pad or for keyboard and mouse, or an empty path.</summary>
        internal static string BreakOutPath(bool pad)
        {
            if (_breakOut == null) return "";
            var bindings = _breakOut.bindings;
            for (var i = 0; i < bindings.Count; i++)
            {
                var path = bindings[i].effectivePath;
                if (string.IsNullOrEmpty(path)) continue;
                var desktop = path.StartsWith("<Keyboard>", StringComparison.OrdinalIgnoreCase) || path.StartsWith("<Mouse>", StringComparison.OrdinalIgnoreCase);
                if (desktop != pad) return path;
            }
            return "";
        }

        // The hold's length comes from the action's interactions; a hold without one takes the input system's default.
        private static float HoldSeconds(InputAction action)
        {
            var text = new StringBuilder(action.interactions ?? "");
            var bindings = action.bindings;
            for (var i = 0; i < bindings.Count; i++) text.Append(';').Append(bindings[i].effectiveInteractions);
            var hold = Regex.Match(text.ToString(), @"hold\(([^)]*)\)", RegexOptions.IgnoreCase);
            if (hold.Success)
            {
                var duration = Regex.Match(hold.Groups[1].Value, @"duration\s*=\s*([0-9.]+)", RegexOptions.IgnoreCase);
                if (duration.Success && float.TryParse(duration.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                    && seconds > 0) return seconds;
            }
            try { return Math.Max(0.1f, UnityEngine.InputSystem.InputSystem.settings.defaultHoldTime); }
            catch (Exception) { return 0.4f; }
        }

        private static PlayerDeathCutsceneBase FindRunning(DeathCutsceneType kind)
        {
            foreach (var found in Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<PlayerDeathCutsceneBase>()))
            {
                var cutscene = found?.TryCast<PlayerDeathCutsceneBase>();
                if (Live(cutscene) && cutscene.gameObject.scene.IsValid() && !cutscene._isCoopPlayerProxy
                    && cutscene.isActiveAndEnabled && cutscene.GetCutsceneType() == kind) return cutscene;
            }
            return null;
        }

        private static bool TryNearest(Vector3 position, out PlayerDeathCutsceneMarker best, out float distance)
        {
            best = null;
            distance = float.MaxValue;
            foreach (var kind in Kinds)
                Consider(PlayerDeathCutsceneBase.FindClosestMarker(kind, position), position, ref best, ref distance);
            if (best != null) return true;
            // With every group switched off, a cave entrance still lets the player walk out.
            var entrances = PlayerDeathCutsceneBase.FindValidGroups(AnyArea, DeathMarkerGroupMask.Entrance, false);
            if (entrances != null && entrances.Count != 0
                && PlayerDeathCutsceneBase.FindClosestMarkerFrom(position, DeathCutsceneType.Closest,
                    entrances.Cast<Il2CppSystem.Collections.Generic.IEnumerable<DeathMarkerGroup>>(), false, out var entrance))
                Consider(entrance, position, ref best, ref distance);
            return best != null;
        }

        private static void Consider(PlayerDeathCutsceneMarker marker, Vector3 position,
            ref PlayerDeathCutsceneMarker best, ref float distance)
        {
            if (!Live(marker)) return;
            var away = Vector3.Distance(position, marker.transform.position);
            if (away >= distance) return;
            best = marker;
            distance = away;
        }

        /// <summary>The <c>wakeup</c> console report: what a first death here would wake at, and any wake-up under way.</summary>
        internal static string Report()
        {
            var player = LocalPlayer.Transform;
            if (!Live(player)) return "Wake-up spots can be read in a world.";
            return Describe(player.position) + " " + Running(player.position);
        }

        private static string Describe(Vector3 position)
        {
            var text = new StringBuilder();
            var any = PlayerDeathCutsceneBase.FindValidGroups(AnyArea, DeathMarkerGroupMask.All, false);
            int groups = any?.Count ?? 0, enabled = 0;
            var areas = new List<string>();
            for (var i = 0; i < groups; i++)
            {
                var group = any[i];
                if (!Live(group)) continue;
                if (group._groupEnabled) enabled++;
                areas.Add(group._area + " " + group._groupMask + (group._groupEnabled ? " on" : " off") + " (" + (group._markers?.Count ?? 0) + ")");
            }
            text.Append("Wake-up spots: ").Append(groups).Append(groups == 1 ? " group loaded, " : " groups loaded, ")
                .Append(enabled).Append(" enabled. Next death kind ").Append(PlayerDeathCutsceneBase._deathCutsceneType)
                .Append(" (default ").Append(PlayerDeathCutsceneBase._defaultDeathCutsceneType).Append("), set spot ")
                .Append(Live(PlayerDeathCutsceneBase._overrideDeathCutsceneMarker) ? PlayerDeathCutsceneBase._overrideDeathCutsceneMarker._markerId : "none")
                .Append('.');
            // The game's own default pick: the closest marker in a cave or bunker group.
            var caves = PlayerDeathCutsceneBase.FindValidGroups(AreaMask.All, DeathMarkerGroupMask.All, true);
            PlayerDeathCutsceneMarker own = null;
            if (caves != null && caves.Count != 0)
                PlayerDeathCutsceneBase.FindClosestMarkerFrom(position, DeathCutsceneType.Closest,
                    caves.Cast<Il2CppSystem.Collections.Generic.IEnumerable<DeathMarkerGroup>>(), true, out own);
            text.Append(" The game's pick: ").Append(Live(own)
                ? own._deathCutsceneType + " " + Mathf.RoundToInt(Vector3.Distance(position, own.transform.position)) + " m"
                : "none").Append('.');
            text.Append(" Nearest by kind:");
            foreach (var kind in Kinds)
            {
                var marker = PlayerDeathCutsceneBase.FindClosestMarker(kind, position);
                text.Append(' ').Append(kind).Append(' ').Append(Live(marker)
                    ? Mathf.RoundToInt(Vector3.Distance(position, marker.transform.position)) + " m" : "none").Append(',');
            }
            text.Length--;
            text.Append('.');
            if (areas.Count != 0) text.Append(" Groups: ").Append(string.Join("; ", areas)).Append('.');
            return text.ToString();
        }

        private static string Running(Vector3 position)
        {
            var stats = LocalPlayer.Stats;
            var text = new StringBuilder("Player: ");
            if (Live(stats))
                text.Append(stats._dyingState).Append(", deaths ").Append(stats._playerDeathCount).Append(" of ").Append(stats._maxDeathCount)
                    .Append(", view ").Append(LocalPlayer.Inventory?._currentView).Append(LocalPlayer.IsUnderwater ? ", under water" : "");
            text.Append(", at ").Append(position.ToString("F0")).Append('.');
            var listed = 0;
            foreach (var found in Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<PlayerDeathCutsceneBase>()))
            {
                var cutscene = found?.TryCast<PlayerDeathCutsceneBase>();
                if (!Live(cutscene) || !cutscene.gameObject.scene.IsValid() || cutscene._isCoopPlayerProxy || cutscene._routine == null) continue;
                text.Append(listed++ == 0 ? " Wake-up under way: " : "; ").Append(cutscene.GetIl2CppType().Name)
                    .Append(cutscene._failed ? ", failed" : "")
                    .Append(Live(cutscene._breakoutPrompt) && cutscene._breakoutPrompt.activeInHierarchy ? ", waiting for the break-out" : "");
                // The game's own prompt: an icon its trigger shows while the camera is in range.
                var trigger = Live(cutscene._breakoutPrompt) ? cutscene._breakoutPrompt.GetComponentInChildren<CutsceneTrigger>(true) : null;
                if (Live(trigger))
                    text.Append(", game prompt ").Append(Live(trigger._myPickUp) && trigger._myPickUp.activeInHierarchy ? "shown" : "hidden")
                        .Append(" (range ").Append(trigger._range.ToString("0.#", CultureInfo.InvariantCulture)).Append(" m, camera ")
                        .Append(Live(trigger._observerTransform)
                            ? Vector3.Distance(trigger._observerTransform.position, trigger.transform.position).ToString("0.#", CultureInfo.InvariantCulture) + " m"
                            : "none").Append(')');
            }
            if (listed != 0) text.Append('.');
            var action = GameInput.GetInputActionFromName(GameInput.Actions.Open);
            if (action != null)
                text.Append(" Break-out: hold ").Append(action.actionMap?.name).Append('/').Append(action.name)
                    .Append(action.enabled ? " (on, " : " (off, ").Append(HoldSeconds(action).ToString("0.##", CultureInfo.InvariantCulture))
                    .Append(" s; ").Append(string.Join(", ", Paths(action))).Append(").");
            return text.ToString();
        }

        private static IEnumerable<string> Paths(InputAction action)
        {
            var bindings = action.bindings;
            for (var i = 0; i < bindings.Count; i++)
                if (!string.IsNullOrEmpty(bindings[i].effectivePath)) yield return bindings[i].effectivePath;
        }

        private static bool Live(UnityEngine.Object value) => value != null && !value.WasCollected && value;
    }
}
