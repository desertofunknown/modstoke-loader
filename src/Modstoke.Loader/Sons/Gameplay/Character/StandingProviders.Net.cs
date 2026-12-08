// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Modstoke.Sons.Gameplay;

public static partial class StandingProviders
{
    // One Owner key: each Modstoke player receives only their own entries, and only when they changed.
    private const int MaxViewBytes = 1024;
    private static NetStateKey<StandingEntry[]> _view;

    private static void RegisterView()
    {
        _view = NetState.Register(GameplayNet.LoaderModule, "standing", NetScope.Owner, new ViewCodec());
        _view.Changed += Received;
    }

    // On the authority the local player's own value raises Changed here at once, so the host reads what it sends.
    private static bool Publish(PlayerKey player, List<StandingEntry> entries) => _view != null && _view.TrySet(player, entries.ToArray());

    private sealed class ViewCodec : INetCodec<StandingEntry[]>
    {
        private const byte Format = 1;

        // Entries past what fits in a kilobyte are left off the end; providers come in their order, so the first stay.
        public void Write(BinaryWriter writer, in StandingEntry[] value)
        {
            var entries = value ?? Array.Empty<StandingEntry>();
            var count = 0;
            var bytes = 2;
            while (count < entries.Length && count < MaxEntries)
            {
                var size = Size(entries[count]);
                if (bytes + size > MaxViewBytes) break;
                bytes += size;
                count++;
            }
            writer.Write(Format);
            writer.Write((byte)count);
            for (var i = 0; i < count; i++)
            {
                var entry = entries[i];
                writer.Write(entry.Id ?? "");
                writer.Write(entry.ModId ?? "");
                writer.Write(entry.NameKey ?? "");
                writer.Write((short)Math.Clamp(entry.Order, short.MinValue, short.MaxValue));
                writer.Write(entry.Reading.Value);
                writer.Write(entry.Reading.Min);
                writer.Write(entry.Reading.Max);
                writer.Write(entry.Reading.BandKey ?? "");
                writer.Write((byte)entry.Reading.Scope);
            }
        }

        public StandingEntry[] Read(BinaryReader reader)
        {
            if (reader.ReadByte() != Format) throw new InvalidDataException();
            var count = reader.ReadByte();
            if (count > MaxEntries) throw new InvalidDataException();
            var entries = new StandingEntry[count];
            for (var i = 0; i < count; i++)
            {
                var id = Short(reader.ReadString());
                var mod = Short(reader.ReadString());
                var name = Short(reader.ReadString());
                var order = reader.ReadInt16();
                var value = reader.ReadSingle();
                var min = reader.ReadSingle();
                var max = reader.ReadSingle();
                var band = Short(reader.ReadString());
                var scope = (StandingScope)reader.ReadByte();
                if (!float.IsFinite(value) || !float.IsFinite(min) || !float.IsFinite(max) || !(max > min) || !Enum.IsDefined(scope))
                    throw new InvalidDataException();
                entries[i] = new StandingEntry(id, mod, name, order, new StandingReading(Math.Clamp(value, min, max), min, max, band, scope));
            }
            return entries;
        }

        private static int Size(in StandingEntry entry) => Text(entry.Id) + Text(entry.ModId) + Text(entry.NameKey) + Text(entry.Reading.BandKey)
            + sizeof(short) + 3 * sizeof(float) + 1;

        // A length prefix of one byte for these short texts, two past 127 bytes.
        private static int Text(string value)
        {
            var bytes = Encoding.UTF8.GetByteCount(value ?? "");
            return bytes + (bytes < 128 ? 1 : 2);
        }

        private static string Short(string value) => value.Length > MaxIdLength ? throw new InvalidDataException() : value;
    }
}
