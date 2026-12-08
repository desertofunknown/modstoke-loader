// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Globalization;
using System.IO;
using Modstoke.Sons.Gameplay;
using UnityEngine;

namespace Modstoke.Sons
{
    // A client's order goes to the server as the intent modstoke/companions.order (one small packet per order, none
    // idle) and comes back as the intent's answer. A joined Modstoke player whose notepad order was dropped hears why
    // through the Owner key modstoke/companions.notice; vanilla players receive neither.
    public static partial class CompanionCommands
    {
        internal const string IntentName = "companions.order", NoticeName = "companions.notice";
        // A notice older than this in game hours (about fifteen real seconds) is one a rejoin brought back, not news.
        private const double NoticeHours = 0.1;
        private static NetStateKey<string> _notice;

        private readonly record struct OrderRequest(CompanionCommand Command, CompanionSource Source);

        // 30 bytes: order, lane, target, source, two sub-orders, the aimed point and the companion.
        private sealed class OrderCodec : INetCodec<OrderRequest>
        {
            public void Write(BinaryWriter writer, in OrderRequest value)
            {
                var command = value.Command;
                writer.Write((byte)command.Order);
                writer.Write((byte)command.Lane);
                writer.Write((byte)command.Target);
                writer.Write((byte)value.Source);
                writer.Write((short)Math.Clamp(command.Sub1, short.MinValue, short.MaxValue));
                writer.Write((short)Math.Clamp(command.Sub2, short.MinValue, short.MaxValue));
                writer.Write(command.TargetPosition.x);
                writer.Write(command.TargetPosition.y);
                writer.Write(command.TargetPosition.z);
                writer.Write(command.Companion);
            }

            public OrderRequest Read(BinaryReader reader)
            {
                var order = reader.ReadByte();
                var lane = reader.ReadByte();
                var target = reader.ReadByte();
                var source = reader.ReadByte();
                var sub1 = reader.ReadInt16();
                var sub2 = reader.ReadInt16();
                var position = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                var companion = reader.ReadUInt64();
                if (order > (byte)CompanionOrder.MaintainBase || lane > (byte)CompanionLane.Queue || target > (byte)CompanionTarget.Ground
                    || source > (byte)CompanionSource.Console || !float.IsFinite(position.x) || !float.IsFinite(position.y)
                    || !float.IsFinite(position.z))
                    throw new InvalidDataException("A companion order out of range.");
                // Only the server itself knows a notepad order; a client's claim to one is a wheel order.
                var from = (CompanionSource)source == CompanionSource.Notepad ? CompanionSource.Wheel : (CompanionSource)source;
                return new OrderRequest(new CompanionCommand((CompanionOrder)order, sub1, sub2, (CompanionLane)lane, (CompanionTarget)target,
                    position, companion), from);
            }
        }

        private static void StartNet()
        {
            NetIntents.Handle(GameplayNet.LoaderModule, IntentName, new OrderCodec(), HandleOrder);
            _notice = NetState.Register(GameplayNet.LoaderModule, NoticeName, NetScope.Owner, NetCodecs.Text);
            _notice.Changed += OnNotice;
            NetIntents.Answered += OnIntentAnswered;
        }

        private static void OnIntentAnswered(IntentAnswer answer)
        {
            if (answer.ModId != GameplayNet.LoaderModule || answer.Name != IntentName) return;
            Raise(Answered, new CompanionAnswer(answer.Id, answer.Accepted, answer.Reason));
            if (!PendingEquips.Remove(answer.Id, out var companion) || !answer.Accepted) return;
            var known = companion != 0 ? Find(companion) : Nearest(LocalPosition(), GrabBagMetres, out _);
            OpenGrabBagNear(known);
        }

        // On the authority: tell a joined player why the notepad order didn't go through.
        private static void Notice(PlayerKey player, string reason)
            => _notice?.TrySet(player, Gameplay.GameClock.GameHours.ToString("R", CultureInfo.InvariantCulture) + "|" + reason);

        private static void OnNotice(string value)
        {
            if (GameplayAuthority.IsAuthority || string.IsNullOrEmpty(value)) return;
            var bar = value.IndexOf('|');
            if (bar <= 0 || !double.TryParse(value.AsSpan(0, bar), NumberStyles.Float, CultureInfo.InvariantCulture, out var hours)) return;
            if (Gameplay.GameClock.IsRunning && Math.Abs(Gameplay.GameClock.GameHours - hours) > NoticeHours) return;
            Raise(Answered, new CompanionAnswer(Guid.Empty, false, value.Substring(bar + 1)));
        }
    }
}
