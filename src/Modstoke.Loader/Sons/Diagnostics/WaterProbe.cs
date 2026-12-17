// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Crest;
using global::Sons.Physics;
using Il2CppInterop.Runtime;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using TheForest.Utils;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;
using Object = UnityEngine.Object;

namespace Modstoke.Sons
{
    /// <summary>
    /// The underwater work's ground truth, for developers: what the render pipeline, the Crest ocean, FMOD, the terrain
    /// and the world bounds offer, whether the GPU calls later phases need work in this build, what the game's water
    /// sensor says at a point, and lung and stamina rates measured over time. Each answer is written to the log too.
    /// </summary>
    internal static class WaterProbe
    {
        private const float SampleSeconds = 0.25f;
        // Crest's ocean shader properties the underwater look is made from.
        private static readonly string[] OceanColours = { "_DepthFogDensity", "_Diffuse", "_DiffuseGrazing", "_SubSurfaceColour", "_SubSurfaceShallowCol" };
        private static readonly string[] OceanFloats = { "_SubSurfaceBase", "_SubSurfaceSun", "_SubSurfaceDepthMax", "_SubSurfaceDepthPower" };
        private static readonly List<Sample> Samples = new();
        private static float _sampleUntil, _nextSample;
        private static string _sampling, _lastResult;

        private readonly record struct Sample(float At, bool InWater, bool Under, float Lungs, float Tank, float Stamina, float Health);

        internal static void Register()
        {
            ServerHosting.RegisterCommand("water.probe", "water.probe | at <x> <y> <z> | breath [seconds] | swim [seconds] | result: developer "
                + "probe of the pipeline, Crest, FMOD, terrain, bounds and GPU calls; at reads the game's water and ours at a point; breath and "
                + "swim sample lungs, tank and stamina every 0.25 s (default 60 s) and print the rates.", Run);
        }

        internal static void Tick(float now)
        {
            if (_sampling == null || now < _nextSample) return;
            _nextSample = now + SampleSeconds;
            var vitals = LocalPlayer._Vitals_k__BackingField;
            if (!Live(vitals)) return;
            var breathing = vitals.LungBreathing;
            PlayerWater.TryReadLocal(out var water);
            Samples.Add(new Sample(now, water.InWater, water.HeadUnder, breathing?.CurrentLungAir ?? float.NaN, breathing?.CurrentRebreatherAir ?? float.NaN,
                vitals._stamina is { WasCollected: false } stamina ? stamina._currentValue : float.NaN,
                vitals._health is { WasCollected: false } health ? health._currentValue : float.NaN));
            if (now < _sampleUntil) return;
            _lastResult = Rates();
            RuntimeEntryPoint.LogSource?.LogInfo("Water probe " + _sampling + ":\n" + _lastResult);
            _sampling = null;
        }

        private static ServerHostReply Run(ServerHostRequest request)
        {
            var args = request.Arguments.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            string text;
            try
            {
                if (args.Length == 0) text = Report();
                else if (args[0] == "at" && args.Length == 4 && TryFloat(args[1], out var x) && TryFloat(args[2], out var y) && TryFloat(args[3], out var z))
                    text = At(new Vector3(x, y, z));
                else if (args[0] is "breath" or "swim")
                {
                    var seconds = args.Length > 1 && TryFloat(args[1], out var s) ? Math.Clamp(s, 5f, 600f) : 60f;
                    if (!GameRuntime.IsWorldLoaded) return ServerHostReply.Fail("not-in-world", "No world is loaded.");
                    Samples.Clear();
                    _sampling = args[0];
                    _sampleUntil = Time.unscaledTime + seconds;
                    _nextSample = 0f;
                    return ServerHostReply.Ok(null, "Sampling " + args[0] + " for " + seconds.ToString("0", CultureInfo.InvariantCulture)
                        + " s; water.probe result prints the rates (also logged).");
                }
                else if (args[0] == "result")
                    text = _sampling != null ? "Still sampling " + _sampling + " (" + Samples.Count + " samples so far)." : _lastResult ?? "Nothing sampled yet.";
                else return ServerHostReply.Fail("invalid-arguments", "water.probe | at <x> <y> <z> | breath [seconds] | swim [seconds] | result");
            }
            catch (Exception error)
            {
                return ServerHostReply.Fail("probe-failed", error.GetType().Name + ": " + error.Message);
            }
            RuntimeEntryPoint.LogSource?.LogInfo("Water probe " + (args.Length == 0 ? "" : string.Join(" ", args)) + ":\n" + text);
            return ServerHostReply.Ok(null, text);
        }

        private static string Report()
        {
            var text = new StringBuilder();
            Section(text, "pipeline", Pipeline);
            Section(text, "fog", VolumeFog);
            Section(text, "crest", Ocean);
            Section(text, "fmod", Fmod);
            Section(text, "terrain", TerrainDepths);
            Section(text, "bounds", WorldBounds);
            Section(text, "gpu calls", GpuCalls);
            Section(text, "player", sb => sb.AppendLine("  " + string.Join("\n  ", WaterRuntime.Status())));
            return text.ToString().TrimEnd();
        }

        private static void Section(StringBuilder text, string name, Action<StringBuilder> write)
        {
            text.AppendLine(name + ":");
            try { write(text); }
            catch (Exception error) { text.AppendLine("  failed: " + error.GetType().Name + ": " + error.Message); }
        }

        private static void Pipeline(StringBuilder text)
        {
            var asset = HDRenderPipeline.currentAsset;
            if (asset == null)
            {
                text.AppendLine("  HDRP asset unavailable");
                return;
            }
            var s = asset.currentPlatformRenderPipelineSettings;
            var loop = s.lightLoopSettings;
            text.AppendLine("  asset " + asset.name + ": supportWater " + s.supportWater + ", supportCustomPass " + s.supportCustomPass + ", supportVolumetrics "
                + s.supportVolumetrics + ", supportVolumetricClouds " + s.supportVolumetricClouds);
            text.AppendLine("  local volumetric fog: max on screen " + loop.maxLocalVolumetricFogOnScreen + ", max size " + loop.maxLocalVolumetricFogSize
                + "; in the scene " + Object.FindObjectsOfType<LocalVolumetricFog>().Length);
            text.AppendLine("  cookie atlas " + loop.cookieAtlasSize + " " + loop.cookieFormat + ", last valid mip " + loop.cookieAtlasLastValidMip
                + ", cookie array " + loop.cookieTexArraySize);
        }

        private static void VolumeFog(StringBuilder text)
        {
            var camera = LocalPlayer.MainCam;
            if (!Live(camera)) camera = Camera.main;
            if (!Live(camera))
            {
                text.AppendLine("  no main camera");
                return;
            }
            var stack = HDCamera.GetOrCreate(camera, 0).volumeStack;
            var fog = stack?.GetComponent(Il2CppType.Of<UnityEngine.Rendering.HighDefinition.Fog>())?.TryCast<UnityEngine.Rendering.HighDefinition.Fog>();
            if (fog == null)
            {
                text.AppendLine("  no Fog in the main camera's volume stack");
                return;
            }
            var under = PlayerWater.TryReadLocal(out var water) && water.HeadUnder;
            text.AppendLine("  " + (under ? "head under water" : "head above water (dive and probe again for the underwater values)") + ", camera " + camera.name);
            text.AppendLine("  enabled " + fog.enabled.value + ", meanFreePath " + F(fog.meanFreePath.value) + ", baseHeight " + F(fog.baseHeight.value)
                + ", maximumHeight " + F(fog.maximumHeight.value) + ", maxFogDistance " + F(fog.maxFogDistance.value));
            text.AppendLine("  albedo " + fog.albedo.value + ", color " + fog.color.value + ", tint " + fog.tint.value + ", colorMode " + fog.colorMode.value);
            text.AppendLine("  volumetric " + fog.enableVolumetricFog.value + ", depthExtent " + F(fog.depthExtent.value) + ", anisotropy " + F(fog.anisotropy.value)
                + ", budget " + F(fog.volumetricFogBudget));
        }

        private static void Ocean(StringBuilder text)
        {
            var ocean = OceanRenderer._Instance_k__BackingField;
            if (!Live(ocean))
            {
                text.AppendLine("  no OceanRenderer");
                return;
            }
            text.AppendLine("  OceanRenderer " + ocean.name + ", enabled " + ocean.isActiveAndEnabled + ", sea level " + F(ocean.GetSeaLevel()) + " (root "
                + F(ocean.Root.position.y) + ", WaterUtilities " + F(WaterUtilities.GetSeaLevel()) + "), ViewerHeightAboveWater " + F(ocean.ViewerHeightAboveWater)
                + ", time " + F(ocean.CurrentTime));
            var waves = ocean._simSettingsAnimatedWaves;
            var provider = ocean._CollisionProvider_k__BackingField;
            text.AppendLine("  waves: collision source " + (Live(waves) ? waves._collisionSource.ToString() : "none") + ", max queries "
                + (Live(waves) ? waves._maxQueryCount.ToString(CultureInfo.InvariantCulture) : "-") + ", provider "
                + ClassName(provider) + ", LOD count " + ocean._lodCount + ", LOD resolution " + ocean._lodDataResolution
                + ", scale " + F(ocean._minScale) + "-" + F(ocean._maxScale) + ", wind " + F(ocean._globalWindSpeed) + ", fallback sea level " + F(ocean._fallbackSeaLevel));
            text.AppendLine("  UnderwaterDepthFogDensity " + ocean._UnderwaterDepthFogDensity_k__BackingField + ", underwater cull limit " + F(ocean._underwaterCullLimit)
                + ", custom pass volume " + (Live(ocean._underwaterCustomPassVolumeObject) ? ocean._underwaterCustomPassVolumeObject.name : "none"));
            var material = ocean._material;
            if (Live(material))
                text.AppendLine("  ocean material " + material.name + ": " + string.Join(", ", OceanColours.Where(material.HasProperty)
                    .Select(p => p + " " + material.GetVector(p)).Concat(OceanFloats.Where(material.HasProperty).Select(p => p + " " + F(material.GetFloat(p))))));
            var post = UnderwaterPostProcessHDRP._Instance_k__BackingField;
            text.AppendLine("  underwater post: " + (Live(post) ? "enable " + post._enable.value + ", active " + post.IsActive() + ", skipped " + UnderwaterPostProcessHDRP._skipUnderwaterPost
                + ", copy ocean params each frame " + post._copyOceanMaterialParamsEachFrame.value + ", filter ocean data " + post._filterOceanData.value : "none"));
            text.AppendLine("  sea floor depth: create " + ocean._createSeaFloorDepthData + ", inputs registered "
                + Registered(Il2CppType.Of<LodDataMgrSeaFloorDepth>()) + ", RegisterSeaFloorDepthInput components "
                + string.Join(", ", Object.FindObjectsOfType<RegisterSeaFloorDepthInput>(true).Select(i => i.name + (i.isActiveAndEnabled ? "" : " (off)")).DefaultIfEmpty("none")));
            foreach (var cache in Object.FindObjectsOfType<OceanDepthCache>(true))
                text.AppendLine("  depth cache " + cache.name + ": " + cache._type + ", refresh " + cache._refreshMode + ", resolution " + cache._resolution
                    + ", max terrain height " + F(cache._cameraMaxTerrainHeight) + ", saved " + (Live(cache._savedCache) ? cache._savedCache.name : "none")
                    + ", at " + cache.transform.position + " scale " + cache.transform.lossyScale);
            foreach (var trigger in Object.FindObjectsOfType<IsOcean>(true))
                if (trigger.GetComponent<Collider>() is { } collider && Live(collider))
                    text.AppendLine("  ocean trigger " + trigger.name + ": y " + F(collider.bounds.min.y) + " to " + F(collider.bounds.max.y) + ", x "
                        + F(collider.bounds.min.x) + " to " + F(collider.bounds.max.x));
        }

        private static string ClassName(Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase value)
            => value is null || value.WasCollected ? "none"
                : System.Runtime.InteropServices.Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_name(IL2CPP.il2cpp_object_get_class(value.Pointer)));

        private static string Registered(Il2CppSystem.Type type)
        {
            var registrar = RegisterLodDataInputBase.GetRegistrar(type);
            return registrar == null ? "no registrar" : registrar.Count.ToString(CultureInfo.InvariantCulture);
        }

        private static void Fmod(StringBuilder text)
        {
            if (!FMOD_StudioSystem.TryGetInstance(out var host, false) || host == null || !host.isInitialized)
            {
                text.AppendLine("  FMOD Studio not initialized");
                return;
            }
            var studio = host.System;
            var result = studio.getCoreSystem(out var core);
            uint version = 0;
            var read = result == FMOD.RESULT.OK ? core.getVersion(out version) : result;
            text.AppendLine(read == FMOD.RESULT.OK
                ? "  FMOD runtime " + (version >> 16).ToString("X") + "." + ((version >> 8) & 0xFF).ToString("X2") + "." + (version & 0xFF).ToString("X2")
                : "  FMOD version unreadable: " + read);
        }

        // The terrain is sampled on a 257 x 257 grid over its extent for its depth under the sea.
        private static void TerrainDepths(StringBuilder text)
        {
            var terrains = UnityEngine.Terrain.activeTerrains;
            if (terrains == null || terrains.Length == 0)
            {
                text.AppendLine("  no active terrain");
                return;
            }
            foreach (var terrain in terrains)
            {
                if (!Live(terrain) || !Live(terrain.terrainData)) continue;
                var origin = terrain.transform.position;
                var size = terrain.terrainData.size;
                const int grid = 257;
                int below = 0, belowTrigger = 0;
                float low = float.MaxValue, high = float.MinValue;
                for (var i = 0; i < grid; i++)
                for (var j = 0; j < grid; j++)
                {
                    var point = new Vector3(origin.x + size.x * i / (grid - 1), 0f, origin.z + size.z * j / (grid - 1));
                    var y = terrain.SampleHeight(point) + origin.y;
                    low = Math.Min(low, y);
                    high = Math.Max(high, y);
                    if (y < PlayerWater.SeaLevel) below++;
                    if (y < -26.1f) belowTrigger++;
                }
                text.AppendLine("  " + terrain.name + ": x " + F(origin.x) + " to " + F(origin.x + size.x) + ", z " + F(origin.z) + " to " + F(origin.z + size.z)
                    + ", height " + F(low) + " to " + F(high) + "; under sea level " + (100f * below / (grid * grid)).ToString("0.0", CultureInfo.InvariantCulture)
                    + "%, under the ocean trigger's floor (-26.1) " + (100f * belowTrigger / (grid * grid)).ToString("0.0", CultureInfo.InvariantCulture) + "%");
            }
        }

        private static void WorldBounds(StringBuilder text)
        {
            var fixers = Object.FindObjectsOfType<PlayerWorldPositionFixer>(true);
            if (fixers.Length == 0) text.AppendLine("  no PlayerWorldPositionFixer");
            foreach (var fixer in fixers)
            {
                var definition = fixer._boundsDefinition;
                text.AppendLine("  " + fixer.name + ": definition " + (Live(definition) ? definition.name + " " + definition.Bounds : "none") + ", size offset "
                    + fixer._boundsSizeOffset + ", bounds " + fixer.Bounds);
            }
        }

        private static void GpuCalls(StringBuilder text)
        {
            text.AppendLine("  VisualEffect.SetGraphicsBuffer: " + Try(SetGraphicsBuffer));
            text.AppendLine("  Physics.BakeMesh: " + Try(BakeMesh));
            text.AppendLine("  GraphicsBuffer.LockBufferForWrite/UnlockBufferAfterWrite: " + Try(LockBuffer));
        }

        private static string Try(Action call)
        {
            try
            {
                call();
                return "works";
            }
            catch (Exception error)
            {
                var inner = error is System.Reflection.TargetInvocationException { InnerException: { } wrapped } ? wrapped : error;
                return "throws: " + inner.GetType().Name + ": " + inner.Message;
            }
        }

        // VFXModule isn't one of the Loader's references, so the component is reached by name.
        private static void SetGraphicsBuffer()
        {
            var type = Type.GetType("UnityEngine.VFX.VisualEffect, UnityEngine.VFXModule", true);
            var host = new GameObject("Modstoke water probe VFX");
            host.SetActive(false);
            var buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 16, 16);
            try
            {
                var component = host.AddComponent(Il2CppType.From(type));
                var effect = Activator.CreateInstance(type, component.Pointer);
                var set = type.GetMethod("SetGraphicsBuffer", new[] { typeof(string), typeof(GraphicsBuffer) })
                    ?? throw new MissingMethodException("VisualEffect.SetGraphicsBuffer(string, GraphicsBuffer)");
                set.Invoke(effect, new object[] { "Probe", buffer });
            }
            finally
            {
                buffer.Release();
                Object.Destroy(host);
            }
        }

        private static void BakeMesh()
        {
            var mesh = new Mesh();
            try
            {
                mesh.vertices = new[] { new Vector3(0, 0, 0), new Vector3(1, 0, 0), new Vector3(0, 0, 1), new Vector3(0, 1, 0) };
                mesh.triangles = new[] { 0, 2, 1, 0, 1, 3, 0, 3, 2, 1, 2, 3 };
                Physics.BakeMesh(mesh.GetInstanceID(), false);
            }
            finally { Object.Destroy(mesh); }
        }

        // The interop has no constructor taking usage flags, so the buffer is a plain one: Unity may refuse the lock for it.
        private static void LockBuffer()
        {
            var buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 16, 4);
            try
            {
                buffer.LockBufferForWrite<float>(0, 16);
                buffer.UnlockBufferAfterWrite<float>(0);
            }
            finally { buffer.Release(); }
        }

        private static string At(Vector3 point)
        {
            var text = new StringBuilder();
            text.AppendLine("point " + point + ":");
            text.AppendLine("  game: depth in water " + F(WaterUtilities.WorldPositionDepthInWater(point, false)) + ", without the sea "
                + F(WaterUtilities.WorldPositionDepthInWater(point, true)) + ", in a water zone " + WaterUtilities.IsPointInWaterZone(point, 0f, false)
                + ", cast for water height from 100 m up " + F(WaterUtilities.CastForWaterHeight(point, 100f)) + ", sea level " + F(WaterUtilities.GetSeaLevel()));
            var sensor = LocalPlayer._WaterLevelSensor_k__BackingField;
            if (Live(sensor))
                text.AppendLine("  player sensor (for comparison, at the player): in water " + sensor._isInWater + ", ocean " + sensor._isInOcean + ", height "
                    + F(sensor._cachedWaterHeight) + ", depth " + F(sensor._cachedWaterDepth));
            text.AppendLine("  ours: " + PlayerWater.Describe(PlayerWater.At(new System.Numerics.Vector3(point.x, point.y, point.z))));
            var terrain = UnityEngine.Terrain.activeTerrain;
            if (Live(terrain)) text.AppendLine("  terrain height " + F(terrain.SampleHeight(point) + terrain.transform.position.y));
            return text.ToString().TrimEnd();
        }

        private static string Rates()
        {
            if (Samples.Count < 2) return "Too few samples.";
            var text = new StringBuilder();
            text.AppendLine(Samples.Count + " samples over " + F(Samples[^1].At - Samples[0].At) + " s");
            Rate(text, "lungs, head under", s => s.Under, s => s.Lungs);
            Rate(text, "lungs, head out", s => !s.Under, s => s.Lungs);
            Rate(text, "tank, head under", s => s.Under, s => s.Tank);
            Rate(text, "stamina, in water", s => s.InWater, s => s.Stamina);
            Rate(text, "stamina, dry", s => !s.InWater, s => s.Stamina);
            Rate(text, "health, head under", s => s.Under, s => s.Health);
            // Every change of lung air after surfacing, for the refill's shape.
            for (var i = 1; i < Samples.Count; i++)
                if (Samples[i - 1].Under && !Samples[i].Under)
                {
                    var surfaced = Samples[i - 1].At;
                    var curve = Samples.Skip(i).TakeWhile(s => s.At - surfaced < 10f && !s.Under).Take(12)
                        .Select(s => "+" + F(s.At - surfaced) + "s " + F(s.Lungs));
                    text.AppendLine("  surfaced at " + F(surfaced - Samples[0].At) + " s with lungs " + F(Samples[i - 1].Lungs) + ": " + string.Join(", ", curve));
                }
            text.AppendLine("  each second (u head under, w in water, - dry): lungs / tank / stamina / health");
            for (var i = 0; i < Samples.Count; i += 4)
            {
                var s = Samples[i];
                text.AppendLine("  " + (s.At - Samples[0].At).ToString("00.0", CultureInfo.InvariantCulture) + (s.Under ? " u " : s.InWater ? " w " : " - ")
                    + F(s.Lungs) + " / " + F(s.Tank) + " / " + F(s.Stamina) + " / " + F(s.Health));
            }
            return text.ToString().TrimEnd();
        }

        // The mean rate a second over consecutive sample pairs that both match; a step of more than 2 units in a quarter
        // second (a refill, a death, a wake-up) is counted apart.
        private static void Rate(StringBuilder text, string name, Func<Sample, bool> match, Func<Sample, float> value)
        {
            double change = 0, seconds = 0;
            var steps = 0;
            for (var i = 1; i < Samples.Count; i++)
            {
                var a = Samples[i - 1];
                var b = Samples[i];
                if (!match(a) || !match(b) || !float.IsFinite(value(a)) || !float.IsFinite(value(b))) continue;
                if (Math.Abs(value(b) - value(a)) > 2f)
                {
                    steps++;
                    continue;
                }
                change += value(b) - value(a);
                seconds += b.At - a.At;
            }
            text.AppendLine("  " + name + ": " + (seconds > 0 ? (change / seconds).ToString("+0.000;-0.000", CultureInfo.InvariantCulture) + "/s over "
                + seconds.ToString("0.0", CultureInfo.InvariantCulture) + " s" : "no time") + (steps > 0 ? ", " + steps + " steps left out" : ""));
        }

        private static bool TryFloat(string text, out float value)
            => float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);

        private static string F(float value) => float.IsNaN(value) ? "NaN" : value.ToString("0.###", CultureInfo.InvariantCulture);

        private static bool Live(Object value) => value is not null && !value.WasCollected && value;
    }
}
