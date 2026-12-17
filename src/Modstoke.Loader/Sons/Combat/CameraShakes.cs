// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using Modstoke.Loader;
using TheForest.Utils;

namespace Modstoke.Sons.Combat;

/// <summary>The sizes of the game's own camera shakes.</summary>
public enum CameraShakeSize
{
    Small,
    Medium,
    Large,
    VeryLarge
}

/// <summary>
/// The game's own camera shakes on the local player's view: baked animations on the camera, the ones its falls, blasts
/// and heavy blows play. Whatever softens or stops the game's shakes (its own checks, the Accessibility mod's camera
/// shake setting) softens or stops these the same way. Game thread only; nothing on a dedicated server.
/// </summary>
public static class CameraShakes
{
    private static bool _failed;

    /// <summary>Plays a shake on the local player's camera. False with no player in the world.</summary>
    public static bool Play(CameraShakeSize size)
    {
        if (_failed || GameBuild.IsDedicatedServer) return false;
        try
        {
            var follow = LocalPlayer.CamFollowHead;
            var shake = follow is not null && !follow.WasCollected ? follow._cameraShakeController : null;
            if (shake is null || shake.WasCollected || !shake) return false;
            switch (size)
            {
                case CameraShakeSize.Small: shake.TriggerShakeSmall(); break;
                case CameraShakeSize.Medium: shake.TriggerShakeMedium(); break;
                case CameraShakeSize.Large: shake.TriggerShakeLarge(); break;
                default: shake.TriggerShakeVeryLarge(); break;
            }
            return true;
        }
        catch (Exception error)
        {
            // A game update that moved the controller ends shakes for the session, not each caller's frame.
            _failed = true;
            RuntimeEntryPoint.LogSource?.LogWarning("Camera shakes are off: " + error.Message);
            return false;
        }
    }
}
