// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Modstoke.Localization;
using UnityEngine;

namespace Modstoke.Loader
{
    /// <summary>
    /// The rows of photo mode's panel, tab by tab. Sliders that follow the game's own look default to what the game
    /// showed when photo mode opened, so a row at its default changes nothing. The panel is kept between visits, so
    /// rows read the visit open now through <c>current</c>; only what shapes a tab is read as it is built.
    /// </summary>
    internal static class PhotoCatalog
    {
        // Ten minutes a step: an hour for half a second's hold on a key or the stick.
        private const float HourStep = 1f / 6;

        internal static IReadOnlyList<string> TabIds { get; } = new[] { "camera", "lens", "look", "world", "frame", "capture" };

        // Each world has its own settings, and the panel outlives the world it was built in.
        private static PhotoSettings Settings => PhotoSettings.Shared;

        /// <summary>
        /// What the panel is shaped by beyond the settings: online play (its heading), whether the world can be changed and
        /// the weathers a shelter leaves (the World tab), and the game's grain (the Look tab's default).
        /// </summary>
        internal static (bool Online, string World, bool Sheltered, int Grain) Shape(PhotoSession session)
            => (session.Online, session.World.Unavailable, session.World.Sheltered, session.Look.BaseGrainType);

        internal static OptionTab Tab(string id, Func<PhotoSession> current)
        {
            var session = current();
            return id switch
            {
                "camera" => new OptionTab(id, new[]
                {
                    Section("camera",
                        new NumberRow("focal", () => Settings.Focal, value => Settings.Focal = value, PhotoLens.MinFocal, PhotoLens.MaxFocal, 1f / 48,
                            () => current().EntryFocal, value => Unit("mm", value, "0"), log: true),
                        new NumberRow("roll", () => Settings.Roll, value => Settings.Roll = value, -45, 45, 1, () => 0, value => Unit("deg", value, "+0;-0;0")),
                        new NumberRow("speed", () => Settings.Speed, value => Settings.Speed = value, 0.25f, 4, 0.25f, () => 1, Times)),
                    Section("subject",
                        Shown("player", () => Settings.ShowPlayer, value => Settings.ShowPlayer = value),
                        Shown("held", () => Settings.ShowHeld, value => Settings.ShowHeld = value)),
                    Section("position",
                        new OptionAction("return", () => current().ReturnToPlayer(), () => Text["photo.value.return"]))
                }),
                "lens" => new OptionTab(id, new[]
                {
                    Section("focus",
                        new SwitchRow("dof", () => Settings.Dof, value => current().SetDepthOfField(value), false),
                        Only(Choice("focusMode", () => Settings.FollowCentre ? "follow" : "manual", value => Settings.FollowCentre = value == "follow", "manual",
                            ("manual", "photo.value.manual"), ("follow", "photo.value.followCentre")), () => Settings.Dof),
                        new NumberRow("focusDistance", () => float.IsNaN(Settings.FocusDistance) ? 10f : Settings.FocusDistance, value => Settings.FocusDistance = value,
                            0.1f, 300, 1f / 60, () => current().FocusDefault, Metres, log: true) { When = () => Settings.Dof && !Settings.FollowCentre },
                        new ChoiceRow("aperture", () => Settings.Aperture.ToString(CultureInfo.InvariantCulture), value =>
                            {
                                Settings.Aperture = int.Parse(value, CultureInfo.InvariantCulture);
                                return true;
                            }, Array.IndexOf(PhotoLens.Stops, 2.8f).ToString(CultureInfo.InvariantCulture),
                            PhotoLens.Stops.Select((stop, index) => (index.ToString(CultureInfo.InvariantCulture),
                                (Func<string>)(() => Unit("f", stop, "0.#")))).ToArray()) { When = () => Settings.Dof },
                        new NumberRow("bokeh", () => Settings.Bokeh, value => Settings.Bokeh = value, 1, 6, 0.5f, () => 2, Times) { When = () => Settings.Dof }),
                    Section("lens",
                        Kept("vignette", () => Settings.Vignette, value => Settings.Vignette = value, 0, 0.8f, () => current().Look.BaseVignette),
                        Kept("chromatic", () => Settings.Chromatic, value => Settings.Chromatic = value, 0, 1, () => current().Look.BaseChromatic),
                        new NumberRow("distortion", () => Settings.Distortion, value => Settings.Distortion = value, -0.5f, 0.5f, 0.05f, () => 0, SignedPercent),
                        Kept("bloom", () => Settings.Bloom, value => Settings.Bloom = value, 0, 1, () => current().Look.BaseBloom),
                        new NumberRow("panini", () => Settings.Panini, value => Settings.Panini = value, 0, 1, 0.05f, () => 0, Percent))
                }),
                "look" => new OptionTab(id, new[]
                {
                    Section("filter",
                        new ChoiceRow("preset", () => Settings.Preset, value =>
                            {
                                Settings.Choose(PhotoPresets.Find(value));
                                return true;
                            }, "none", PhotoPresets.All.Select(preset => (preset.Id, (Func<string>)(() => Text["photo.preset." + preset.Id]))).ToArray()),
                        new NumberRow("strength", () => Settings.Strength, value => Settings.Strength = value, 0, 1, 0.05f, () => 1, Percent)
                            { When = () => Settings.Preset != "none" }),
                    Section("light",
                        new NumberRow("exposure", () => Settings.Exposure, value => Settings.Exposure = value, -3, 3, 0.1f, () => 0, value => Unit("ev", value, "+0.0;-0.0;0")),
                        Delta("contrast", () => Settings.Contrast, value => Settings.Contrast = value, -50, 50),
                        Delta("saturation", () => Settings.Saturation, value => Settings.Saturation = value, -100, 50),
                        Delta("temperature", () => Settings.Temperature, value => Settings.Temperature = value, -60, 60),
                        Delta("tint", () => Settings.Tint, value => Settings.Tint = value, -60, 60)),
                    Section("texture",
                        Kept("grain", () => Settings.Grain, value => Settings.Grain = value, 0, 1, () => current().Look.BaseGrain),
                        Choice("grainSize", () => GrainSize(Settings.GrainType < 0 ? current().Look.BaseGrainType : Settings.GrainType), value => Settings.GrainType = value switch
                            {
                                "fine" => 0,
                                "medium" => 4,
                                _ => 8
                            }, GrainSize(session.Look.BaseGrainType), ("fine", "photo.value.fine"), ("medium", "photo.value.medium"),
                            ("coarse", "photo.value.coarse"))),
                    Section("effects",
                        Shown("screenEffects", () => Settings.ScreenEffects, value => Settings.ScreenEffects = value, false),
                        new OptionAction("resetLook", () => current().ResetLook(), () => Text["photo.value.reset"]))
                }),
                "world" => World(session.World, current),
                "frame" => new OptionTab(id, new[]
                {
                    Section("guides",
                        Choice("guide", () => Settings.Guide, value => Settings.Guide = value, "none",
                            PhotoSettings.Guides.Select(guide => (guide, "photo.value." + guide)).ToArray()),
                        new ChoiceRow("aspect", () => Settings.Aspect, value =>
                            {
                                Settings.Aspect = value;
                                return true;
                            }, "screen", PhotoSettings.Aspects.Select(aspect => (aspect, (Func<string>)(() => aspect == "screen"
                                ? Text["photo.value.screen"]
                                : aspect.Replace(".", Languages.CultureOf(Languages.Current).NumberFormat.NumberDecimalSeparator)))).ToArray()),
                        Choice("mask", () => Settings.BlackMask ? "black" : "dimmed", value => Settings.BlackMask = value == "black", "dimmed",
                            ("dimmed", "photo.value.dimmed"), ("black", "photo.value.black")))
                }),
                _ => new OptionTab("capture", new[]
                {
                    Section("image",
                        Resolution(session),
                        Choice("detail", () => Settings.Fine ? "fine" : "standard", value => Settings.Fine = value == "fine", "fine",
                            ("standard", "photo.value.standard"), ("fine", "photo.value.detailed"))),
                    Section("save",
                        Choice("folder", () => Settings.Pictures ? "pictures" : "modstoke", value => Settings.Pictures = value == "pictures", "pictures",
                            ("pictures", "photo.value.pictures"), ("modstoke", "photo.value.modstoke")),
                        SteamRunning() ? new SwitchRow("steam", () => Settings.Steam, value => Settings.Steam = value, true) : null,
                        new OptionAction("openFolder", () => PhotoLibrary.OpenFolder(Settings.Pictures), () => Text["photo.value.open"]))
                })
            };
        }

        // Online, or where the game's clocks cannot be held, the tab is empty and says why instead. The rows start at
        // the world as photo mode found it; clouds and fog start at the chosen weather's own until moved.
        private static OptionTab World(PhotoWorld built, Func<PhotoSession> current)
        {
            if (built.Unavailable != null) return new OptionTab("world", Array.Empty<OptionSection>());
            PhotoWorld World() => current().World;
            return new OptionTab("world", new[]
            {
                Section("time",
                    new NumberRow("time", () => float.IsNaN(Settings.Hour) ? World().EntryHour : Settings.Hour,
                        value => Settings.Hour = Mathf.Abs(value - World().EntryHour) < HourStep / 2 ? float.NaN : value,
                        0, 24, HourStep, () => World().EntryHour, Clock) { When = () => World().CanSetTime }),
                Section("weather",
                    Only(Choice("weather", () => Settings.Weather, value => Settings.ChooseWeather(value), "asis",
                        built.Weathers.Select(weather => (weather, "photo.weather." + weather)).ToArray()), () => World().CanSetWeather),
                    new NumberRow("clouds", () => float.IsNaN(Settings.Clouds) ? World().CloudsFor(Settings.Weather) : Settings.Clouds,
                        value => Settings.Clouds = Mathf.Abs(value - World().CloudsFor(Settings.Weather)) < 0.025f ? float.NaN : value,
                        0, 1, 0.05f, () => World().CloudsFor(Settings.Weather), Percent) { When = () => World().CanSetWeather },
                    new NumberRow("fog", () => PhotoWorld.FogAmount(Settings),
                        value => Settings.Fog = Mathf.Abs(value - PhotoWorld.FogFor(Settings.Weather)) < 0.025f ? float.NaN : value,
                        0, 1, 0.05f, () => PhotoWorld.FogFor(Settings.Weather), Percent) { When = () => current().Look.FogShown },
                    new OptionAction("resetWorld", () => current().ResetWorld(), () => Text["photo.value.reset"]))
            });
        }

        // The sizes this machine can take, as the capture offers them; 4K unless the graphics card is short of memory.
        // The row names the size only, as the pixels do not fit beside it; the line over Take photo gives them.
        private static OptionRow Resolution(PhotoSession session)
        {
            var sizes = session.Resolutions;
            if (sizes.Count == 0) return null;
            var fallback = session.DefaultResolution;
            return new ChoiceRow("resolution", () => sizes.Any(size => size.Id == Settings.Resolution) ? Settings.Resolution : fallback, value =>
                {
                    Settings.Resolution = value;
                    return true;
                }, fallback, sizes.Select(size => (size.Id, (Func<string>)(() => SizeName(size.Id, Culture)))).ToArray());
        }

        private static string SizeName(string id, CultureInfo culture)
        {
            if (string.Equals(id, "screen", StringComparison.OrdinalIgnoreCase)) return Text["photo.value.screen"];
            // "2x" reads as a multiple; "4k" and "8k" as the sizes people know them by.
            return id.EndsWith("x", StringComparison.OrdinalIgnoreCase) ? id.Substring(0, id.Length - 1) + "×" : id.ToUpper(culture);
        }

        private static bool SteamRunning()
        {
            try { return Steamworks.SteamAPI.IsSteamRunning(); }
            catch (Exception) { return false; }
        }

        private static string GrainSize(int type) => type <= 1 ? "fine" : type <= 7 ? "medium" : "coarse";

        private static Strings Text => FrontEnd.Text;

        private static OptionSection Section(string id, params OptionRow[] rows) => OptionsCatalog.Section(id, rows);

        // A row that can only change while another setting allows it.
        private static OptionRow Only(OptionRow row, Func<bool> when)
        {
            row.When = when;
            return row;
        }

        private static ChoiceRow Choice(string id, Func<string> read, Action<string> write, string @default, params (string Value, string Key)[] choices)
            => new(id, read, value =>
            {
                write(value);
                return true;
            }, @default, choices.Select(choice => (choice.Value, (Func<string>)(() => Text[choice.Key]))).ToArray());

        private static ChoiceRow Shown(string id, Func<bool> read, Action<bool> write, bool @default = true)
            => Choice(id, () => read() ? "shown" : "hidden", value => write(value == "shown"), @default ? "shown" : "hidden",
                ("shown", "photo.value.shown"), ("hidden", "photo.value.hidden"));

        // A lens value that keeps the game's own until moved; back at the game's value it lets the game's through again.
        private static NumberRow Kept(string id, Func<float> read, Action<float> write, float min, float max, Func<float> game)
            => new(id, () => float.IsNaN(read()) ? game() : read(), value => write(Mathf.Abs(value - game()) < 0.005f ? float.NaN : value),
                min, max, 0.01f, game, Percent);

        private static NumberRow Delta(string id, Func<float> read, Action<float> write, float min, float max)
            => new(id, read, write, min, max, 1, () => 0, value => (value > 0.5f ? "+" : "") + Mathf.RoundToInt(value).ToString(Culture));

        private static CultureInfo Culture => Languages.CultureOf(Languages.Current);

        private static string Unit(string unit, float value, string format)
            => Text.Get("photo.unit." + unit, ("value", value.ToString(format, Culture)));

        private static string Times(float value) => value.ToString("0.##", Culture) + "×";

        private static string Percent(float value) => Mathf.RoundToInt(value * 100f).ToString(Culture) + "%";

        private static string SignedPercent(float value)
        {
            var whole = Mathf.RoundToInt(value * 100f);
            return (whole > 0 ? "+" : "") + whole.ToString(Culture) + "%";
        }

        private static string Metres(float value)
            => Unit("m", value, value < 1 ? "0.00" : value < 10 ? "0.0" : "0");

        // The player's own clock style; the right end of the slider is midnight again.
        private static string Clock(float hours)
            => DateTime.Today.AddMinutes(Mathf.RoundToInt(hours * 60f) % (24 * 60)).ToString("t", Culture);
    }
}
