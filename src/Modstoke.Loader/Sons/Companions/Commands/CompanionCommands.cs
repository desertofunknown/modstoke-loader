// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Modstoke.Sons.Gameplay;
using UnityEngine;

namespace Modstoke.Sons
{
    /// <summary>Kelvin's orders, numbered as the game's own <c>Robby.OrderType</c>.</summary>
    public enum CompanionOrder : byte { Follow, Get, Build, StayHere, TakeBreak, Equip, ClearArea, MaintainBase }

    /// <summary>Now replaces what he is doing; Queue waits for him to finish (Get orders only).</summary>
    public enum CompanionLane : byte { Now, Queue }

    /// <summary>What the player pointed at when giving the order.</summary>
    public enum CompanionTarget : byte { None, Holder, Sled, Structure, Ground }

    /// <summary>Where an order came from.</summary>
    public enum CompanionSource : byte { Wheel, Notepad, Console }

    /// <summary>One order for a companion. Sub1 and Sub2 are the game's sub-order indices (for Get: item and drop mode).</summary>
    /// <param name="Companion">The companion's network id; 0 for the nearest Kelvin.</param>
    public readonly record struct CompanionCommand(CompanionOrder Order, int Sub1, int Sub2, CompanionLane Lane,
        CompanionTarget Target, Vector3 TargetPosition, ulong Companion = 0);

    /// <summary>What a policy is asked about. <paramref name="Modstoke"/> is false for a vanilla player's notepad.</summary>
    public readonly record struct CompanionCheck(PlayerKey Player, bool Modstoke, CompanionSource Source,
        CompanionCommand Command, ulong Companion);

    /// <summary>A policy's answer. A refusal names a text key as "mod:key"; an allowed Get may earn extra queue slots.</summary>
    public readonly record struct CompanionVerdict(bool Allowed, string ReasonKey, int QueueBonus)
    {
        public static CompanionVerdict Allow(int queueBonus = 0) => new(true, null, Math.Max(0, queueBonus));
        public static CompanionVerdict Refuse(string reasonKey) => new(false, reasonKey, 0);
    }

    /// <summary>Decides on companion orders on the authority. Keep it bounded and free of native calls.</summary>
    public interface ICompanionPolicy
    {
        CompanionVerdict Check(in CompanionCheck check);
    }

    /// <summary>The authority's answer to one of this machine's player's orders; the reason is a "mod:key" text key.</summary>
    public readonly record struct CompanionAnswer(Guid Id, bool Accepted, string ReasonKey);

    /// <summary>An order ended on the authority, attributed to the player who gave it.</summary>
    /// <param name="Completed">False when the order ended too soon to count as done.</param>
    public readonly record struct CompanionOrderDone(PlayerKey Player, ulong Companion, CompanionOrder Order, bool Completed);

    /// <summary>A companion as last read: hurt and waiting for help, busy with another player, and the order he runs.</summary>
    public readonly record struct CompanionState(bool Injured, bool Busy, CompanionOrder? Order, Vector3 Position);

    /// <summary>One enabled native sub-order: its index, the game's text key, that text in the game's language, and for
    /// Get orders the item type holders take.</summary>
    public readonly record struct CompanionMenuItem(int Index, string Name, string Text, string ItemType);

    /// <summary>The sub-orders a companion's own order data enables, by the game's indices. No eligibility is checked.</summary>
    public sealed class CompanionMenu
    {
        internal CompanionMenu(ulong companion, CompanionMenuItem[] get, CompanionMenuItem[] build, CompanionMenuItem[] stay,
            CompanionMenuItem[] clear, bool maintain)
        {
            Companion = companion;
            Get = get;
            Build = build;
            Stay = stay;
            Clear = clear;
            Maintain = maintain;
        }

        public ulong Companion { get; }
        public IReadOnlyList<CompanionMenuItem> Get { get; }
        public IReadOnlyList<CompanionMenuItem> Build { get; }
        public IReadOnlyList<CompanionMenuItem> Stay { get; }
        public IReadOnlyList<CompanionMenuItem> Clear { get; }
        /// <summary>The game always runs its first maintain entry, whatever sub-order is sent.</summary>
        public bool Maintain { get; }

        /// <summary>The sub-orders of one order; empty for orders that take none.</summary>
        public IReadOnlyList<CompanionMenuItem> For(CompanionOrder order) => order switch
        {
            CompanionOrder.Get => Get,
            CompanionOrder.Build => Build,
            CompanionOrder.StayHere => Stay,
            CompanionOrder.ClearArea => Clear,
            _ => Array.Empty<CompanionMenuItem>()
        };
    }

    /// <summary>Orders for Kelvin from any side, checked by one policy chain on the authority.</summary>
    /// <remarks>
    /// Game thread only. A client sends an intent and hears back through <see cref="Answered"/>; on the authority
    /// (single player, a listen host, a dedicated server) <see cref="TrySend"/> runs the order at once. The same chain
    /// also sees the game's own notepad orders, local and remote.
    /// </remarks>
    public static partial class CompanionCommands
    {
        private static readonly List<(ICompanionPolicy Policy, int Order, PolicyHandle Handle)> Policies = new();

        /// <summary>This machine's player's verdicts.</summary>
        public static event Action<CompanionAnswer> Answered;

        /// <summary>On the authority: an order ended, attributed to its giver.</summary>
        /// <remarks>Single player and host orders also publish <c>CompanionOrderCompleted</c>.</remarks>
        public static event Action<CompanionOrderDone> Finished;

        /// <summary>Adds a policy to the chain, lowest order first; the first refusal wins. Dispose to remove it.</summary>
        public static IDisposable AddPolicy(ICompanionPolicy policy, int order)
        {
            ArgumentNullException.ThrowIfNull(policy);
            var handle = new PolicyHandle(policy);
            var index = Policies.FindIndex(entry => entry.Order > order);
            Policies.Insert(index < 0 ? Policies.Count : index, (policy, order, handle));
            return handle;
        }

        private sealed class PolicyHandle(ICompanionPolicy policy) : IDisposable
        {
            public void Dispose() => Policies.RemoveAll(entry => ReferenceEquals(entry.Policy, policy) && ReferenceEquals(entry.Handle, this));
        }
    }
}
