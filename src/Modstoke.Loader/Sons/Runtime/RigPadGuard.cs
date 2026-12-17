// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Modstoke.Loader;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Modstoke.Sons
{
    /// <summary>
    /// A controller left on beside the test PC drove scripted runs: it turned the camera, opened menus and pressed
    /// Continue on the title. When the test rig's launch asks for it, every gamepad and joystick the game finds is turned
    /// off except the rig's ViGEm pad, a real Xbox 360 pad read through XInput. A DualSense or DualShock reaches the game
    /// twice: as HID over USB or Bluetooth, and as an Xbox pad that Steam Input emulates inside the game's own XInput
    /// calls, where it looks the same as a real one. Steam's API names none of its slots in a game started this way, so
    /// the guard counts the Xbox 360 pads the XInput driver has, which Steam doesn't touch. At start Steam's pads hold
    /// the game's lowest slots, also in place of an XInput pad Steam takes over and hides (one with a Logitech F310's
    /// ids was), so the highest slots are the real pads. A pad Steam passes through keeps the driver's order above
    /// them, so an Xbox One or Series pad in a higher driver slot than the rig pad would stay on in its place. Later,
    /// an XInput pad that arrives without the driver gaining an Xbox 360 pad is Steam's or another kind. Keyboard and
    /// mouse are left alone. The rig sets MODSTOKE_RIG_PADGUARD=1, or passes --modstoke-rig-padguard through Steam,
    /// which starts the game from its own environment; a normal launch has neither.
    /// </summary>
    internal static class RigPadGuard
    {
        private const ushort MicrosoftVendor = 0x045E, Xbox360Product = 0x028E;

        private static readonly HashSet<int> Reported = new();
        private static readonly Regex SlotPattern = new("\"userIndex\"\\s*:\\s*(\\d+)", RegexOptions.CultureInvariant);
        private static Il2CppSystem.Action<InputDevice, InputDeviceChange> _deviceChange;
        private static bool _requested, _running;
        private static int _driverPads;

        /// <summary>Whether the test rig launched this game and asked for the guard.</summary>
        internal static bool Requested { get; } = Environment.GetEnvironmentVariable("MODSTOKE_RIG_PADGUARD") == "1"
            || Array.Exists(Environment.GetCommandLineArgs(),
                argument => string.Equals(argument, "--modstoke-rig-padguard", StringComparison.OrdinalIgnoreCase));

        internal static void Initialize()
        {
            ServerHosting.RegisterCommand("input.devices", "input.devices: the game's input devices, each on or off, whether the "
                + "test rig's pad guard runs, and the XInput driver's own slots.",
                _ => ServerHostReply.Ok(null, string.Join("\n", DeviceLines())));
            _requested = Requested;
            // After the first Start messages, once the Input System has its devices.
            if (_requested)
                RedLoader.GlobalEvents.OnApplicationLateStart.Subscribe(Start);
        }

        private static void Start()
        {
            try
            {
                _driverPads = DriverPads();
                var xinput = new List<(int Slot, InputDevice Device)>();
                var devices = InputSystem.devices;
                for (var i = 0; i < devices.Count; i++)
                {
                    var slot = Slot(devices[i]);
                    if (slot >= 0) xinput.Add((slot, devices[i]));
                    else TurnOff(devices[i]);
                }
                xinput.Sort((a, b) => b.Slot.CompareTo(a.Slot));
                for (var i = _driverPads; i < xinput.Count; i++)
                    TurnOff(xinput[i].Device);
                // Device changes arrive in the Input System's update on this thread, so none slips in before this.
                _deviceChange = (Action<InputDevice, InputDeviceChange>)OnDeviceChange;
                InputSystem.add_onDeviceChange(_deviceChange);
                _running = true;
                RuntimeEntryPoint.LogSource?.LogInfo("Pad guard on for this test session: controllers other than the rig's "
                    + "Xbox 360 pad are turned off as the game finds them.");
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Pad guard could not start, controllers stay on: " + error.Message);
            }
        }

        private static void OnDeviceChange(InputDevice device, InputDeviceChange change)
        {
            try
            {
                if (change == InputDeviceChange.Removed || change == InputDeviceChange.Disconnected)
                {
                    _driverPads = DriverPads();
                    return;
                }
                if (change != InputDeviceChange.Added && change != InputDeviceChange.Reconnected) return;
                var driverPads = DriverPads();
                // A real pad shows in the driver by the time the game's XInput polling finds it.
                if (Slot(device) < 0 || driverPads <= _driverPads) TurnOff(device);
                _driverPads = driverPads;
            }
            catch (Exception error)
            {
                RuntimeEntryPoint.LogSource?.LogWarning("Pad guard could not turn off a new device: " + error.Message);
            }
        }

        private static void TurnOff(InputDevice device)
        {
            if (!device.enabled || device.TryCast<Gamepad>() == null && device.TryCast<Joystick>() == null) return;
            InputSystem.DisableDevice(device, false);
            if (Reported.Add(device.deviceId))
                RuntimeEntryPoint.LogSource?.LogInfo("Pad guard turned off " + Describe(device) + ".");
        }

        private static int DriverPads()
        {
            var count = 0;
            for (uint slot = 0; slot < 4; slot++)
                if (XInputGetCapabilitiesEx(1, slot, 0, out var capabilities) == 0
                    && capabilities.VendorId == MicrosoftVendor && capabilities.ProductId == Xbox360Product)
                    count++;
            return count;
        }

        private static int Slot(InputDevice device)
        {
            if (device.description.interfaceName != "XInput") return -1;
            var match = SlotPattern.Match(device.description.capabilities ?? "");
            return match.Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : -1;
        }

        private static string Describe(InputDevice device)
        {
            var slot = Slot(device);
            return device.displayName + " (" + device.layout + " over " + device.description.interfaceName + ", device "
                + device.deviceId + (slot < 0 ? "" : ", XInput slot " + slot) + ")";
        }

        private static IEnumerable<string> DeviceLines()
        {
            var lines = new List<string> { "pad guard " + (_running ? "on" : _requested ? "requested but not running" : "off") };
            var devices = InputSystem.devices;
            for (var i = 0; i < devices.Count; i++)
                lines.Add("  " + Describe(devices[i]) + ": " + (devices[i].enabled ? "on" : "off"));
            for (uint slot = 0; slot < 4; slot++)
                if (XInputGetCapabilitiesEx(1, slot, 0, out var capabilities) == 0)
                    lines.Add($"  driver slot {slot}: {capabilities.VendorId:X4}:{capabilities.ProductId:X4}");
            return lines;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct XInputCapabilitiesEx
        {
            public byte Type, SubType;
            public ushort Flags, Buttons;
            public byte LeftTrigger, RightTrigger;
            public short LeftStickX, LeftStickY, RightStickX, RightStickY;
            public ushort LeftMotor, RightMotor;
            public ushort VendorId, ProductId, ProductVersion, Reserved;
            public uint Reserved2;
        }

        // XInputGetCapabilitiesEx: exported by ordinal only, first argument always 1. Steam Input's in-process emulation
        // doesn't answer it, so it shows the driver's own slots.
        [DllImport("xinput1_4.dll", EntryPoint = "#108")]
        private static extern uint XInputGetCapabilitiesEx(uint reserved, uint userIndex, uint flags, out XInputCapabilitiesEx capabilities);
    }
}
