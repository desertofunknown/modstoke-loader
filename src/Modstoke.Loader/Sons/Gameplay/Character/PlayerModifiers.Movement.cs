// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using UnityEngine;

namespace Modstoke.Sons.Gameplay;

/// <summary>Things a mod can keep this machine's player from doing, with <see cref="PlayerModifiers.Refuse"/>.</summary>
public enum PlayerAct : byte
{
    /// <summary>Running: the run input is let go every frame, so the player walks and spends no running stamina.</summary>
    Sprint,
    /// <summary>Jumping on land; swimming up is not a jump.</summary>
    Jump
}

public static partial class PlayerModifiers
{
    // The speed channels scale the velocity the player's controller asks for each physics step, after the game chose walk,
    // run, crouch or swim speed and after its own slows (a melee swing, snow, sand), so nothing of the game's is written
    // and its slows compose with ours. Walking covers crouching; swimming takes SwimSpeed on every axis, land only the
    // ground plane, so a fall is never slowed.
    private static readonly List<Hold>[] Refusals = { new(), new() };
    private static readonly float[] RefusedAt = { float.NegativeInfinity, float.NegativeInfinity };
    private static bool _speedHooked, _runHooked, _jumpHooked, _speedAhead, _actsAhead;
    private static ModChannel _speedLast;
    private static float _speedScale = float.NaN;
    private static int _runsRefused, _jumpsRefused;

    private sealed class Hold(PlayerAct act, string source) : IDisposable
    {
        internal readonly string Source = source;

        public void Dispose()
        {
            if (!Refusals[(int)act].Remove(this)) return;
            Activate();
        }
    }

    /// <summary>Raised on the game thread when this machine's player tried an act a mod refuses, with the source of the
    /// newest refusal; at most once a second for each act.</summary>
    public static event Action<PlayerAct, string> Refused;

    /// <summary>Keeps this machine's player from an act until the handle is disposed.</summary>
    /// <param name="sourceId">Who refuses it, as the console names it ("modstoke.survival:fracture").</param>
    public static IDisposable Refuse(PlayerAct act, string sourceId)
    {
        if ((uint)act >= (uint)Refusals.Length) throw new ArgumentOutOfRangeException(nameof(act));
        var hold = new Hold(act, sourceId ?? "unknown");
        Refusals[(int)act].Add(hold);
        Activate();
        return hold;
    }

    /// <summary>Whether some mod refuses the act now.</summary>
    public static bool IsRefused(PlayerAct act) => (uint)act < (uint)Refusals.Length && Refusals[(int)act].Count > 0;

    /// <summary>Puts the speed hooks (and with <paramref name="acts"/> the run and jump ones) in now, for modifiers known
    /// to come, such as worn gear's: patching costs a few milliseconds, which the first modifier would otherwise pay in
    /// a frame of play. Idle hooks cost one comparison a call.</summary>
    internal static void HookMovementAhead(bool acts)
    {
        _speedAhead = true;
        _actsAhead |= acts;
        EnsureMovementHooks();
    }

    private static void EnsureMovementHooks()
    {
        if (_scalarHarmony == null) return;
        if (!_speedHooked && (_speedAhead || IsActive(ModChannel.WalkSpeed) || IsActive(ModChannel.RunSpeed) || IsActive(ModChannel.SwimSpeed)))
        {
            _speedHooked = true;
            PatchPostfix(AccessTools.DeclaredMethod(typeof(FirstPersonCharacter), nameof(FirstPersonCharacter.GetTargetVelocity), Type.EmptyTypes),
                nameof(AfterTargetVelocity));
        }
        if (!_runHooked && (_actsAhead || IsRefused(PlayerAct.Sprint)))
        {
            _runHooked = true;
            PatchPostfix(AccessTools.DeclaredMethod(typeof(FirstPersonCharacter), nameof(FirstPersonCharacter.UpdateRun), Type.EmptyTypes),
                nameof(AfterRunInput));
        }
        if (!_jumpHooked && (_actsAhead || IsRefused(PlayerAct.Jump)))
        {
            _jumpHooked = true;
            Patch(AccessTools.DeclaredMethod(typeof(FirstPersonCharacter), nameof(FirstPersonCharacter.OnJumpInput), new[] { typeof(bool) }),
                nameof(BeforeJump), priority: HarmonyLib.Priority.First);
        }
    }

    private static void PatchPostfix(System.Reflection.MethodInfo target, string postfix)
    {
        try
        {
            if (target == null) throw new MissingMethodException("target not found");
            // Ahead of the retained movement sampler, so the server is told the velocity the player really asks for.
            _scalarHarmony.Patch(target, postfix: new HarmonyMethod(typeof(PlayerModifiers), postfix) { priority = HarmonyLib.Priority.High });
        }
        catch (Exception error)
        {
            _scalarWarning?.Invoke("Modifier hook " + target?.DeclaringType?.Name + "." + target?.Name + " was not installed: " + error.Message);
        }
    }

    private static void AfterTargetVelocity(FirstPersonCharacter __instance, ref Vector3 __result)
    {
        if (!IsActive(ModChannel.WalkSpeed) && !IsActive(ModChannel.RunSpeed) && !IsActive(ModChannel.SwimSpeed)) return;
        var swimming = __instance._isAnimControllerSwimming;
        var channel = swimming ? ModChannel.SwimSpeed : __instance._isRunSpeedActive ? ModChannel.RunSpeed : ModChannel.WalkSpeed;
        if (!IsActive(channel)) return;
        var scale = Compose(channel, 1f);
        if (!float.IsFinite(scale)) return;
        scale = Math.Max(0f, scale);
        _speedLast = channel;
        _speedScale = scale;
        if (swimming) __result *= scale;
        else
        {
            __result.x *= scale;
            __result.z *= scale;
        }
    }

    // UpdateRun turns the run input on from the button (held or toggled); letting it go here keeps the frame at walking
    // speed with no running stamina spent, and the game's own run animation never starts.
    private static void AfterRunInput(FirstPersonCharacter __instance)
    {
        if (!IsRefused(PlayerAct.Sprint) || !__instance._runInputActive) return;
        __instance._runInputActive = false;
        _runsRefused++;
        Tell(PlayerAct.Sprint);
    }

    private static bool BeforeJump()
    {
        if (!IsRefused(PlayerAct.Jump)) return true;
        _jumpsRefused++;
        Tell(PlayerAct.Jump);
        return false;
    }

    private static void Tell(PlayerAct act)
    {
        var now = Time.unscaledTime;
        if (now - RefusedAt[(int)act] < 1f) return;
        RefusedAt[(int)act] = now;
        var holds = Refusals[(int)act];
        var source = holds.Count > 0 ? holds[holds.Count - 1].Source : "unknown";
        var handlers = Refused;
        if (handlers == null) return;
        foreach (Action<PlayerAct, string> handler in handlers.GetInvocationList())
        {
            try { handler(act, source); }
            catch (Exception error) { GameplayRuntime.ReportHandler("modifiers refused " + act, error); }
        }
    }

    private static bool TryDescribeMovement(ModChannel channel, out string text)
    {
        text = null;
        if (channel is not (ModChannel.WalkSpeed or ModChannel.RunSpeed or ModChannel.SwimSpeed)) return false;
        var what = channel switch
        {
            ModChannel.WalkSpeed => "scales walking and crouching",
            ModChannel.RunSpeed => "scales running",
            _ => "scales swimming"
        } + " (FirstPersonCharacter.GetTargetVelocity)";
        text = !_speedHooked || _scalarHarmony == null ? what + "; not hooked (Harmony isn't available in this game build)"
            : float.IsNaN(_speedScale) ? what + "; nothing scaled yet"
            : what + "; last x" + _speedScale.ToString("0.###", CultureInfo.InvariantCulture) + " on " + _speedLast;
        return true;
    }

    private static IEnumerable<string> RefusalLines()
    {
        for (var i = 0; i < Refusals.Length; i++)
        {
            var act = (PlayerAct)i;
            if (Refusals[i].Count == 0) continue;
            var hooked = act == PlayerAct.Sprint ? _runHooked : _jumpHooked;
            var stopped = act == PlayerAct.Sprint ? _runsRefused + " frames of running held off" : _jumpsRefused + " jumps stopped";
            yield return act + " refused by " + string.Join(", ", Refusals[i].ConvertAll(hold => hold.Source))
                + (hooked && _scalarHarmony != null ? "; " + stopped + " so far" : "; not hooked (Harmony isn't available in this game build)");
        }
    }
}
