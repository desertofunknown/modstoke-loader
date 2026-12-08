// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Globalization;
using System.Text;
using Construction.Utils;
using Modstoke.Loader;
using global::Sons.TerrainDetail;
using TheForest.Utils;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace Modstoke.Sons
{
    /// <summary>
    /// What held items reflect. The game lights every surface with one time-of-day cubemap of a generic forest, dim and
    /// warm, so steel and polish in the hand read bronze even on an open beach. Two probes ride on the eye, small enough
    /// to take only what is in the hands: the inner one gives the sky's own reflection by how much of the sky reaches
    /// the player, the outer one the game's cubemap for the rest, darkened in caves and under a roof.
    /// </summary>
    public static class HeldReflection
    {
        private const string SectionId = "modstoke.heldReflection", Key = "heldReflection";
        private static readonly string[] Choices = { "surroundings", "original" };

        // Both spheres take a long gun at arm's length and stay clear of the ground under a standing player. HDRP lays
        // the smallest probe on first, so the sky goes on before the place.
        private const float SkyRadius = 1.3f, PlaceRadius = 1.5f, BlendDistance = 0.25f;
        private const float RayLength = 40f, SettleSeconds = 0.5f, RefreshSeconds = 0.25f, FindSeconds = 5f;
        // Canopy has no colliders: the crowns overhead are those of the standing trees within CanopyRadius, and
        // DenseTrees of them leave CanopyLight of the sky. The place's light under a roof and in a cave is a share of
        // the game's cubemap.
        private const float CanopyRadius = 8f, DenseTrees = 6f, CanopyLight = 0.3f, ShelterLight = 0.4f, CaveLight = 0.05f;

        // Straight up and two rings of six, at 60 and 30 degrees: one a frame.
        private static readonly Vector3[] Rays = UpwardRays();
        private static readonly bool[] Open = new bool[Rays.Length];
        private static int _ray, _open, _mask, _trees;
        private static bool _initialized, _surroundings, _settled;
        private static GameObject _rig;
        private static HDAdditionalReflectionData _sky, _place, _game;
        private static Texture _skyTexture;
        private static Il2CppSystem.Collections.Generic.List<WorldObjectLocator> _found;
        private static int _skyHash;
        private static float _placeLight = 1, _refreshAt, _findAt;

        /// <summary>
        /// The share of the sky that reaches the player while a world is loaded, whichever look is chosen: 0 in a cave, 1
        /// in the open. Read whole as the world fades in, then follows the place over about a second. 1 outside a world.
        /// </summary>
        public static float SkyView { get; private set; } = 1;

        /// <summary>True while held items reflect their surroundings: in a world with that look chosen.</summary>
        public static bool Active { get; private set; }

        internal static void Initialize()
        {
            if (_initialized || GameBuild.IsDedicatedServer) return;
            _initialized = true;
            _surroundings = RuntimePreferences.ReadText(Key, Choices[0]) != "original";
            Leave();
            var text = LocalizationStartup.Text;
            ModOptions.TryAddSection(SectionId, OptionsPage.Graphics, () => text["heldReflection.section"], new OptionsSetting[]
            {
                new OptionsChoice("look", () => text["heldReflection.name"], () => text["heldReflection.about"],
                    Array.ConvertAll(Choices, choice => (choice, (Func<string>)(() => text["heldReflection." + choice]))),
                    () => _surroundings ? Choices[0] : Choices[1], Write, Choices[0])
            });
            ServerHosting.RegisterCommand("held.reflection", "held.reflection [surroundings | original]: what held items reflect and how "
                + "open the place reads; a look chosen here lasts until the game closes, the Graphics tab keeps it.", Command);
        }

        internal static void Tick()
        {
            if (!_initialized) return;
            var eye = LocalPlayer.MainCamTr;
            var seen = eye != null && eye;
            // Set up while the world fades in: the scene-wide search for the game's probe takes 40 ms or more. The place
            // is read whole there once the camera is up, so the first frame shows where the player is, not the place
            // the last world was left in.
            if (GameRuntime.IsWorldStarting)
            {
                if (_rig == null || !_rig) Build();
                if ((_game == null || !_game) && Time.unscaledTime >= _findAt) FindGameProbe();
                if (seen) Settle(eye.position);
                return;
            }
            if (!seen || !GameRuntime.IsWorldLoaded)
            {
                if (Active) SetActive(false, default);
                if (_settled) Leave();
                return;
            }
            var position = eye.position;
            if (!_settled) Settle(position);
            Sample(position);
            Follow(Time.unscaledDeltaTime);
            var refresh = Time.unscaledTime >= _refreshAt;
            if (refresh)
            {
                _refreshAt = Time.unscaledTime + RefreshSeconds;
                _trees = StandingTrees(position);
            }
            if (_surroundings != Active) SetActive(_surroundings, position);
            else if (Active) Show(position, refresh);
        }

        private static void Write(string value)
        {
            if (!RuntimePreferences.WriteText(Key, value == "original" ? "original" : Choices[0], out var error))
                RuntimeEntryPoint.LogSource?.LogWarning("Held reflection: the look could not be saved: " + error);
            Choose(value != "original");
        }

        // Takes effect at once in a world, so what is said about the look next is already true.
        private static void Choose(bool surroundings)
        {
            _surroundings = surroundings;
            var eye = LocalPlayer.MainCamTr;
            if (_settled && surroundings != Active && eye != null && eye) SetActive(surroundings, eye.position);
        }

        private static void SetActive(bool active, Vector3 eye)
        {
            Active = active;
            if (active && (_rig == null || !_rig)) Build();
            if (_rig != null && _rig) _rig.SetActive(active);
            if (active) Show(eye, true);
        }

        // The probes on the eye with the place's sky view; their cubemaps and light again when refresh.
        private static void Show(Vector3 eye, bool refresh)
        {
            _rig.transform.position = eye;
            _sky.weight = SkyView;
            if (refresh) Refresh();
        }

        private static void Build()
        {
            _rig = new GameObject("Modstoke held reflection");
            UnityEngine.Object.DontDestroyOnLoad(_rig);
            _sky = Probe("Sky", SkyRadius);
            _place = Probe("Place", PlaceRadius);
            _rig.SetActive(Active);
            _skyTexture = null;
        }

        // Set up once the probe is awake: on a probe made at run time, HDRP's migration runs in Awake from the first
        // version and copies the legacy probe's values over the influence volume.
        private static HDAdditionalReflectionData Probe(string name, float radius)
        {
            var go = new GameObject(name);
            go.transform.SetParent(_rig.transform, false);
            var legacy = go.AddComponent<ReflectionProbe>();
            legacy.mode = ReflectionProbeMode.Custom;
            var probe = go.AddComponent<HDAdditionalReflectionData>();
            probe.mode = ProbeSettings.Mode.Custom;
            var influence = probe.influenceVolume;
            influence.shape = InfluenceShape.Sphere;
            influence.sphereRadius = radius;
            influence.sphereBlendDistance = BlendDistance;
            // HDRP culls and orders probes by the legacy probe's bounds, which it took from the influence volume in
            // OnEnable, before this sphere was set.
            legacy.size = Vector3.one * (2 * radius);
            // Seen from infinitely far: the sphere only says what the probe covers.
            var settings = probe.m_ProbeSettings;
            var proxy = settings.proxySettings;
            proxy.useInfluenceVolumeAsProxyVolume = false;
            settings.proxySettings = proxy;
            probe.m_ProbeSettings = settings;
            return probe;
        }

        private static Vector3[] UpwardRays()
        {
            var rays = new Vector3[13];
            rays[0] = Vector3.up;
            for (var i = 0; i < 12; i++)
            {
                var elevation = (i < 6 ? 60f : 30f) * Mathf.Deg2Rad;
                var azimuth = (i * 60f + (i < 6 ? 0f : 30f)) * Mathf.Deg2Rad;
                rays[i + 1] = new Vector3(Mathf.Cos(elevation) * Mathf.Sin(azimuth), Mathf.Sin(elevation), Mathf.Cos(elevation) * Mathf.Cos(azimuth));
            }
            return rays;
        }

        // Roofs, rock and cave ceilings from colliders, one ray a frame.
        private static void Sample(Vector3 eye)
        {
            var open = !Physics.Raycast(eye, Rays[_ray], RayLength, _mask, QueryTriggerInteraction.Ignore);
            if (open != Open[_ray])
            {
                Open[_ray] = open;
                _open += open ? 1 : -1;
            }
            _ray = (_ray + 1) % Rays.Length;
        }

        private static void Follow(float dt)
        {
            Targets(out var skyView, out var placeLight);
            var step = 1 - Mathf.Exp(-dt / SettleSeconds);
            SkyView += (skyView - SkyView) * step;
            _placeLight += (placeLight - _placeLight) * step;
        }

        // What the rays and trees say of the place now.
        private static void Targets(out float skyView, out float placeLight)
        {
            var caves = LocalPlayer.IsInCaves;
            var rays = (float)_open / Rays.Length;
            skyView = caves ? 0 : rays * Mathf.Lerp(1, CanopyLight, Mathf.Clamp01(_trees / DenseTrees));
            placeLight = caves ? CaveLight : Mathf.Lerp(ShelterLight, 1, rays);
        }

        // Every ray and the trees at once, and the place taken as it is.
        private static void Settle(Vector3 eye)
        {
            _mask = Layers.TerrainMask | Layers.ObjectsAndSceneryMask | Layers.FreeFormAndScrewStructuresMask;
            for (var i = 0; i < Rays.Length; i++) Sample(eye);
            _trees = StandingTrees(eye);
            Targets(out var skyView, out _placeLight);
            SkyView = skyView;
            _settled = true;
        }

        // Out of a world the place reads as open sky.
        private static void Leave()
        {
            Array.Fill(Open, true);
            _open = Rays.Length;
            _trees = 0;
            SkyView = _placeLight = 1;
            _settled = false;
        }

        private static void Refresh()
        {
            var camera = LocalPlayer.MainCam;
            var pipeline = HDRenderPipeline.currentPipeline;
            if (camera != null && camera && pipeline != null)
            {
                var context = HDCamera.GetOrCreate(camera, 0).lightingSky;
                var sky = context != null ? pipeline.m_SkyManager.GetSkyCubemap(context) : null;
                if (sky != null && (_skyTexture == null || sky.Pointer != _skyTexture.Pointer))
                {
                    _skyTexture = sky;
                    _sky.customTexture = sky;
                }
                // HDRP convolves a custom probe's cubemap again only when its update count moves, and the sky is drawn
                // into the same target each time it changes.
                if (sky != null && context.skyParametersHash != _skyHash)
                {
                    _skyHash = context.skyParametersHash;
                    sky.IncrementUpdateCount();
                }
            }
            // The game dims its cubemap under cloud and thins it under trees; the sky takes the cloud, the place both.
            float multiplier = 1, weight = 1;
            if (_game != null && _game)
            {
                var texture = _game.texture;
                if (texture != null && (_place.customTexture == null || texture.Pointer != _place.customTexture.Pointer)) _place.customTexture = texture;
                multiplier = _game.multiplier;
                weight = _game.weight;
            }
            _sky.multiplier = multiplier;
            _place.multiplier = multiplier * weight * _placeLight;
        }

        private static int StandingTrees(Vector3 eye)
        {
            var manager = TreeManager._instance;
            if (manager == null || !manager) return 0;
            _found ??= new Il2CppSystem.Collections.Generic.List<WorldObjectLocator>();
            manager.GetTreesInSphere(_found, eye, CanopyRadius);
            var count = 0;
            for (var i = 0; i < _found.Count; i++)
                if (_found[i] is { } tree && tree.IsTree && tree.GetState() == WorldObjectState.Default) count++;
            _found.Clear();
            return count;
        }

        // The game's own probe over the whole island: the largest there is.
        private static void FindGameProbe()
        {
            _findAt = Time.unscaledTime + FindSeconds;
            var largest = 0f;
            foreach (var probe in UnityEngine.Object.FindObjectsOfType<HDAdditionalReflectionData>())
            {
                if (probe.Pointer == _sky.Pointer || probe.Pointer == _place.Pointer || !probe.isActiveAndEnabled) continue;
                var size = probe.bounds.size;
                if (size.x * size.y * size.z <= largest) continue;
                largest = size.x * size.y * size.z;
                _game = probe;
            }
        }

        private static ServerHostReply Command(ServerHostRequest request)
        {
            var look = request.Arguments.Trim();
            if (look.Length > 0)
            {
                if (Array.IndexOf(Choices, look) < 0) return ServerHostReply.Fail("invalid-arguments", "held.reflection [surroundings | original]");
                Choose(look != "original");
            }
            return ServerHostReply.Ok(message: Status());
        }

        private static string Status()
        {
            var c = CultureInfo.InvariantCulture;
            var text = new StringBuilder();
            text.Append("held reflection: ").Append(_surroundings ? "surroundings" : "original").Append(Active ? ", active" : ", not active").Append('\n');
            text.Append(c, $"place: sky view {SkyView:0.00} (rays {_open} of {Rays.Length} open, {_trees} standing tree(s) within {CanopyRadius} m, ")
                .Append("in caves ").Append(LocalPlayer.IsInCaves ? "yes" : "no").Append(c, $"), place light {_placeLight:0.00}\n");
            if (!Active) return text.ToString();
            var hd = HDCamera.GetOrCreate(LocalPlayer.MainCam, 0);
            var settings = hd.lightingSky?.skySettings;
            text.Append("sky: ").Append(settings != null ? settings.GetIl2CppType().Name : "none");
            if (_skyTexture != null) text.Append(c, $", cubemap {_skyTexture.name}, update {_skyTexture.updateCount}");
            text.Append('\n');
            if (_game != null && _game)
            {
                var texture = _game.texture;
                text.Append("game probe: ").Append(_game.name).Append(c, $" multiplier {_game.multiplier:0.###} weight {_game.weight:0.###}, texture ")
                    .Append(texture != null ? texture.name : "none").Append('\n');
            }
            else text.Append("game probe: none found\n");
            text.Append(c, $"held probes: sky weight {_sky.weight:0.###} x{_sky.multiplier:0.###}, place x{_place.multiplier:0.###}");
            return text.ToString();
        }
    }
}
