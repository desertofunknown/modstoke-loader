// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Modstoke.Loader;
using Modstoke.Localization;

namespace Modstoke.Sons.Gameplay;

/// <summary>What applying an effect a player already has does.</summary>
public enum EffectStacking : byte
{
    /// <summary>Starts its time again.</summary>
    Refresh,
    /// <summary>Adds a stack, up to the definition's most, and starts its time again.</summary>
    Stack,
    /// <summary>Leaves the one the player has.</summary>
    Keep
}

/// <summary>One channel an effect changes, per stack: adds add up, multipliers multiply.</summary>
public readonly record struct EffectChannel(ModChannel Channel, ModOp Op, float Value);

/// <summary>An effect as a mod defines it in <c>defs</c>, kind <c>gameplay.effect</c>.</summary>
/// <remarks>
/// <code>{ "id": "warmed", "name": "effect.warmed", "minutes": 30, "stacking": "refresh", "shown": true,
///   "channels": [ { "channel": "ThermalRating", "op": "add", "value": 0.2 } ] }</code>
/// Minutes are game minutes; none lasts until removed. The name is a key in the defining mod's text; a shown effect has a
/// plate in the HUD's effect row with the time it has left.
/// </remarks>
public sealed class EffectDefinition
{
    internal EffectDefinition(DefId id, string nameKey, double minutes, EffectStacking stacking, int maxStacks, bool shown,
        EffectChannel[] channels)
    {
        Id = id;
        NameKey = nameKey;
        Minutes = minutes;
        Stacking = stacking;
        MaxStacks = maxStacks;
        Shown = shown;
        Channels = channels;
    }

    public DefId Id { get; }
    public string NameKey { get; }
    /// <summary>Game minutes; 0 lasts until removed.</summary>
    public double Minutes { get; }
    public EffectStacking Stacking { get; }
    public int MaxStacks { get; }
    public bool Shown { get; }
    public IReadOnlyList<EffectChannel> Channels { get; }

    internal static bool TryParse(DefId id, JsonElement json, out EffectDefinition definition, out string error)
    {
        definition = null;
        error = null;
        var minutes = json.TryGetProperty("minutes", out var m) && m.TryGetDouble(out var value) ? value : 0;
        var stacking = EffectStacking.Refresh;
        if (json.TryGetProperty("stacking", out var s) && (s.ValueKind != JsonValueKind.String || !Enum.TryParse(s.GetString(), true, out stacking)))
            error = "\"stacking\" is refresh, stack or keep";
        var maxStacks = json.TryGetProperty("maxStacks", out var x) && x.TryGetInt32(out var most) ? most : 1;
        var channels = new List<EffectChannel>();
        if (!json.TryGetProperty("channels", out var list) || list.ValueKind != JsonValueKind.Array) error ??= "it needs \"channels\"";
        else
            foreach (var item in list.EnumerateArray())
            {
                if (!item.TryGetProperty("channel", out var c) || c.ValueKind != JsonValueKind.String
                    || !Enum.TryParse<ModChannel>(c.GetString(), true, out var channel) || !Enum.IsDefined(channel))
                {
                    error ??= "each channel needs a \"channel\" by name, such as ThermalRating";
                    continue;
                }
                var op = ModOp.Add;
                if (item.TryGetProperty("op", out var o) && (o.ValueKind != JsonValueKind.String || !Enum.TryParse(o.GetString(), true, out op)))
                    error ??= "\"op\" is add or mul";
                if (!item.TryGetProperty("value", out var v) || !v.TryGetSingle(out var amount) || !float.IsFinite(amount))
                    error ??= "each channel needs a \"value\"";
                else channels.Add(new EffectChannel(channel, op, amount));
            }
        if (error == null && channels.Count == 0) error = "it changes no channel";
        if (error == null && !(minutes >= 0 && minutes <= 60 * 24 * 30)) error = "\"minutes\" runs from 0 (until removed) to 30 game days";
        if (error == null && maxStacks is < 1 or > 99) error = "\"maxStacks\" runs from 1 to 99";
        if (error != null) return false;
        var name = json.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
        var shown = !json.TryGetProperty("shown", out var w) || w.ValueKind != JsonValueKind.False;
        definition = new EffectDefinition(id, name, minutes, stacking, maxStacks, shown, channels.ToArray());
        return true;
    }
}

/// <summary>Who applied an effect, for the record and the console.</summary>
public readonly record struct EffectSource(string Id);

public readonly record struct EffectHandle(PlayerKey Player, uint Id)
{
    public bool IsValid => Player.IsValid && Id != 0;
}

/// <summary>An effect a player has now.</summary>
/// <param name="Effect">"mod:name", or "modstoke:console" for one applied by hand.</param>
/// <param name="UntilHours">The game hour it ends; negative while it lasts until removed.</param>
public readonly record struct ActiveEffect(EffectHandle Handle, string Effect, string NameKey, int Stacks, double FromHours,
    double UntilHours, bool Shown, string Source, IReadOnlyList<EffectChannel> Channels)
{
    /// <summary>The share of its time left, 1 for one that lasts.</summary>
    public float Left(double nowHours) => UntilHours < 0 || UntilHours <= FromHours ? 1f
        : (float)Math.Clamp((UntilHours - nowHours) / (UntilHours - FromHours), 0, 1);

    /// <summary>The effect's name in the player's language.</summary>
    public string Name
    {
        get
        {
            if (NameKey != null && DefId.TryParse(Effect, out var id)) return Strings.For(id.Mod)[NameKey];
            return string.Join(", ", Channels.Select(c => c.Channel + (c.Op == ModOp.Mul ? " x" : c.Value >= 0 ? " +" : " ")
                + c.Value.ToString("0.###", CultureInfo.InvariantCulture)));
        }
    }
}

/// <summary>Timed modifiers the authority gives players: defined as data, saved with the world, sent to their own player.</summary>
/// <remarks>
/// Game thread only. The authority (single player, a server) decides, keeps each player's effects in the world save and
/// ends them on the world's clock, sleep included. Each Modstoke player receives only their own effects and applies them
/// through <see cref="PlayerModifiers"/>; vanilla players receive nothing. <see cref="Evaluate"/> is the server's view of
/// a channel, for audits and bounds.
/// </remarks>
public static class Effects
{
    public const string Kind = "gameplay.effect";
    internal const string ConsoleEffect = "modstoke:console";
    // A share of the world save of its own, so effects never crowd out the world rules in the Loader's small share.
    private const string StoreId = "modstoke.effects";
    private const int Schema = 1;
    private const float TickSeconds = 0.25f;
    private static readonly HashSet<PlayerKey> Dirty = new();
    private static readonly List<PlayerKey> Ended = new();
    private static readonly List<IDisposable> Applied = new();
    private static readonly List<ActiveEffect> Mirror = new();
    private static IPlayerRecords<EffectsRecord> _records;
    private static NetStateKey<EffectsView> _view;
    private static IDisposable _melee;
    private static float _next;
    private static bool _installed;

    /// <summary>Raised on the authority for a player whose effects changed, and on a client for its own.</summary>
    public static event Action<PlayerKey> Changed;

    /// <summary>Applies a defined effect. Authority only.</summary>
    public static bool TryApply(PlayerKey player, DefId effect, EffectSource source, out EffectHandle handle)
    {
        handle = default;
        if (!Definitions.TryGet<EffectDefinition>(effect, out var definition)) return false;
        return TryApply(player, effect.ToString(), definition.NameKey, definition.Minutes, definition.Stacking, definition.MaxStacks,
            definition.Shown, definition.Channels, source, out handle);
    }

    /// <summary>Ends an effect early. Authority only.</summary>
    public static bool TryRemove(EffectHandle handle)
    {
        if (!Ready() || !handle.IsValid || !_records.TryRead(handle.Player, out var record)) return false;
        if (record.Active.RemoveAll(entry => entry.Id == handle.Id) == 0) return false;
        Store(handle.Player, record);
        return true;
    }

    /// <summary>Ends every effect a player has. Authority only.</summary>
    public static int Clear(PlayerKey player)
    {
        if (!Ready() || !_records.TryRead(player, out var record) || record.Active.Count == 0) return 0;
        var count = record.Active.Count;
        record.Active.Clear();
        Store(player, record);
        return count;
    }

    /// <summary>A channel as the player's effects make it from a base. Authority only; the base back when there are none.</summary>
    public static double Evaluate(PlayerKey player, ModChannel channel, double baseValue)
    {
        if (!Ready() || !_records.TryRead(player, out var record)) return baseValue;
        double add = 0, mul = 1;
        foreach (var entry in record.Active)
            foreach (var change in entry.Channels)
                if (change.Channel == channel)
                {
                    if (change.Op == ModOp.Add) add += (double)change.Value * entry.Stacks;
                    else mul *= Math.Pow(change.Value, entry.Stacks);
                }
        return PlayerModifiers.IsMultiplier(channel) ? baseValue * (1 + add) * mul : (baseValue + add) * mul;
    }

    /// <summary>A player's effects: anyone's on the authority, this machine's player's own elsewhere.</summary>
    public static int CopyActive(PlayerKey player, List<ActiveEffect> into)
    {
        ArgumentNullException.ThrowIfNull(into);
        into.Clear();
        if (GameplayAuthority.IsAuthority)
        {
            if (_records is { IsReady: true } && _records.TryRead(player, out var record))
                foreach (var entry in record.Active) into.Add(entry.ToActive(player));
        }
        else if (GameplayAuthority.TryGetLocalKey(out var local) && local == player) into.AddRange(Mirror);
        return into.Count;
    }

    internal static void Install()
    {
        if (_installed) return;
        _installed = true;
        Definitions.TryRegisterKind<EffectDefinition>(Kind, Schema, EffectDefinition.TryParse);
        _records = GameplayStore.RegisterPlayers<EffectsRecord>(StoreId, "effects", EffectsRecord.Version,
            (int _, JsonElement _, out EffectsRecord value) => { value = null; return false; }, () => new EffectsRecord());
        // A record that holds no effect is dropped when the share runs over.
        _records.SetCompaction(record => record.Active.Count == 0 ? null : record);
        _records.Loaded += player => Dirty.Add(player);
        _view = NetState.Register(GameplayNet.LoaderModule, "effects", NetScope.Owner, new ViewCodec());
        _view.Changed += Received;
        ServerSessions.PlayerJoined += joined =>
        {
            if (GameplayAuthority.TryGetKey(joined.Session, out var key)) Dirty.Add(key);
        };
    }

    internal static void Tick(float now)
    {
        if (now < _next || !Ready()) return;
        _next = now + TickSeconds;
        var hours = GameClock.GameHours;
        if (GameClock.IsRunning)
            foreach (var player in _records.Players)
                if (_records.TryRead(player, out var record) && record.Active.RemoveAll(entry => entry.Until >= 0 && hours >= entry.Until) > 0)
                    Ended.Add(player);
        foreach (var player in Ended) Store(player, _records.GetOrCreate(player));
        Ended.Clear();
        if (Dirty.Count == 0) return;
        foreach (var player in Dirty) Publish(player);
        Dirty.Clear();
    }

    internal static void Reset()
    {
        Dirty.Clear();
        Mirror.Clear();
        Release();
    }

    internal static IEnumerable<string> Lines(PlayerKey player)
    {
        var active = new List<ActiveEffect>();
        CopyActive(player, active);
        if (active.Count == 0) yield return player + ": no effects";
        var hours = GameClock.GameHours;
        foreach (var effect in active)
            yield return "  #" + effect.Handle.Id + " " + effect.Effect + " \"" + effect.Name + "\"" + (effect.Stacks > 1 ? " x" + effect.Stacks : "")
                + (effect.UntilHours < 0 ? ", until removed" : ", " + ((effect.UntilHours - hours) * 60).ToString("0.#", CultureInfo.InvariantCulture)
                    + " game minutes left") + " from " + effect.Source;
    }

    /// <summary>
    /// <c>gameplay.effects list | apply &lt;mod:effect&gt; | apply &lt;Channel&gt; &lt;value&gt; [game minutes] | clear</c>, each with an
    /// optional Steam ID last (this machine's player by default). Changes are made on the authority and logged.
    /// </summary>
    internal static ServerHostReply Command(string[] args)
    {
        const string usage = "gameplay.effects list | apply <mod:effect> | apply <Channel> <value> [game minutes] | clear, then [steamId]";
        if (args.Length == 0) return ServerHostReply.Fail("invalid-arguments", usage);
        var rest = args.Skip(1).ToList();
        var player = default(PlayerKey);
        // A Steam ID is 17 digits, so a value or a number of minutes is never taken for one.
        if (rest.Count > 0 && rest[^1].Length >= 15 && PlayerKey.TryParse(rest[^1], out player)) rest.RemoveAt(rest.Count - 1);
        else if (!GameplayAuthority.TryGetLocalKey(out player))
            return ServerHostReply.Fail("invalid-arguments", "Name a player's Steam ID on a dedicated server.");
        if (args[0] == "list") return ServerHostReply.Ok(null, string.Join("\n", Lines(player)));
        if (!Ready()) return ServerHostReply.Fail("unavailable", "Effects are applied by the server, in a loaded world.");
        switch (args[0])
        {
            case "clear":
                var cleared = Clear(player);
                RuntimeEntryPoint.LogSource?.LogInfo("Effects: " + cleared + " cleared for " + player + " from the console.");
                return ServerHostReply.Ok(null, cleared + " effect(s) cleared for " + player + ".");
            case "apply" when rest.Count == 1 && DefId.TryParse(rest[0], out var id):
                if (!TryApply(player, id, new EffectSource("console"), out var applied))
                    return ServerHostReply.Fail("refused", "There is no effect " + rest[0] + "; gameplay.defs lists the definitions.");
                RuntimeEntryPoint.LogSource?.LogInfo("Effects: " + rest[0] + " applied to " + player + " from the console (#" + applied.Id + ").");
                return ServerHostReply.Ok(null, rest[0] + " applied to " + player + " as #" + applied.Id + ".");
            case "apply" when rest.Count is 2 or 3 && Enum.TryParse<ModChannel>(rest[0], true, out var channel) && Enum.IsDefined(channel)
                && float.TryParse(rest[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && float.IsFinite(value):
                var minutes = rest.Count == 3 && double.TryParse(rest[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var m) && m >= 0
                    ? m : 0;
                if (!TryApplyConsole(player, channel, value, minutes, out var made))
                    return ServerHostReply.Fail("refused", "The effect could not be applied.");
                RuntimeEntryPoint.LogSource?.LogInfo("Effects: " + channel + " " + rest[1] + (minutes > 0 ? " for " + minutes + " game minutes" : "")
                    + " applied to " + player + " from the console (#" + made.Id + ").");
                return ServerHostReply.Ok(null, channel + " " + rest[1] + " applied to " + player + " as #" + made.Id
                    + (minutes > 0 ? " for " + minutes + " game minutes." : " until cleared."));
            default:
                return ServerHostReply.Fail("invalid-arguments", usage);
        }
    }

    /// <summary>A hand-made effect from the console, for checking channels: no definition, logged.</summary>
    internal static bool TryApplyConsole(PlayerKey player, ModChannel channel, float value, double minutes, out EffectHandle handle)
        => TryApply(player, ConsoleEffect, null, minutes, EffectStacking.Stack, 99, true,
            new[] { new EffectChannel(channel, ModOp.Add, value) }, new EffectSource("console"), out handle);

    private static bool TryApply(PlayerKey player, string effect, string nameKey, double minutes, EffectStacking stacking, int maxStacks,
        bool shown, IReadOnlyList<EffectChannel> channels, EffectSource source, out EffectHandle handle)
    {
        handle = default;
        if (!Ready() || !player.IsValid) return false;
        // Right after a world loads the clock may not have stepped yet; the game's own time holder answers then.
        double now;
        if (GameClock.IsRunning) now = GameClock.GameHours;
        else if (!GameClock.TryRead(out now)) return false;
        var record = _records.GetOrCreate(player);
        var until = minutes > 0 ? now + minutes / 60 : -1;
        var existing = effect == ConsoleEffect ? null : record.Active.Find(entry => entry.Effect == effect);
        if (existing != null)
        {
            if (stacking == EffectStacking.Keep)
            {
                handle = new EffectHandle(player, existing.Id);
                return true;
            }
            if (stacking == EffectStacking.Stack) existing.Stacks = Math.Min(maxStacks, existing.Stacks + 1);
            existing.From = now;
            existing.Until = until;
            handle = new EffectHandle(player, existing.Id);
        }
        else
        {
            var entry = new EffectEntry
            {
                Id = record.Next++, Effect = effect, Name = nameKey, Source = source.Id ?? "unknown", From = now, Until = until, Shown = shown,
                Channels = channels.Select(c => new EntryChannel { Channel = c.Channel, Op = c.Op, Value = c.Value }).ToList()
            };
            if (record.Next == 0) record.Next = 1;
            record.Active.Add(entry);
            handle = new EffectHandle(player, entry.Id);
        }
        Store(player, record);
        return true;
    }

    private static bool Ready() => GameplayAuthority.IsAuthority && _records is { IsReady: true, IsReadOnly: false };

    private static void Store(PlayerKey player, EffectsRecord record)
    {
        if (HasMelee(record)) Melee();
        _records.Write(player, record);
        // Sent at once, so the player's own fields (and the console) follow the change in the same frame.
        Publish(player);
        Raise(player);
    }

    // Each player is sent their own list; the local player's arrives through the same key's change on this machine.
    private static void Publish(PlayerKey player)
    {
        if (_view == null || !_records.TryRead(player, out var record)) return;
        // Effects loaded with the world reach hits here, on a dedicated server too.
        if (HasMelee(record)) Melee();
        _view.TrySet(player, new EffectsView { Entries = record.Active.Select(entry => entry.ToActive(player)).ToList() });
    }

    private static bool HasMelee(EffectsRecord record) => record.Active.Exists(entry => entry.Channels.Exists(c => c.Channel == ModChannel.MeleeDamage));

    private static void Received(EffectsView view)
    {
        Mirror.Clear();
        if (view?.Entries != null) Mirror.AddRange(view.Entries);
        Release();
        foreach (var effect in Mirror)
            foreach (var change in effect.Channels)
            {
                if (change.Channel == ModChannel.MeleeDamage) Melee();
                var stacked = change.Op == ModOp.Add ? (double)change.Value * effect.Stacks : Math.Pow(change.Value, effect.Stacks);
                // A stack that runs past what a float holds is left out rather than stopping the effects after it.
                if (!double.IsFinite(stacked) || Math.Abs(stacked) > float.MaxValue) continue;
                Applied.Add(PlayerModifiers.Add(change.Channel, change.Op, (float)stacked, "effect:" + effect.Effect));
            }
        if (Mirror.Exists(effect => effect.Shown)) StatusBadges.Ensure();
        if (GameplayAuthority.TryGetLocalKey(out var local) && !GameplayAuthority.IsAuthority) Raise(local);
    }

    // Melee effects reach hits through CombatMath, the one owner of melee damage: the attacker's game from what it
    // applies, the authority from its own record. Added with the first melee effect, so hits cost nothing more before.
    private static void Melee() => _melee ??= Combat.CombatMath.AddFactor(ModChannel.MeleeDamage, "modstoke.effects",
        (in Combat.CombatContext context) => context.Side == Combat.CombatSide.Attacker
            ? PlayerModifiers.TryReadApplied(ModChannel.MeleeDamage, out var applied) ? applied.Final : 1f
            : (float)Math.Clamp(Evaluate(context.Attacker, ModChannel.MeleeDamage, 1), 0, Combat.CombatMath.MaxFactor));

    private static void Release()
    {
        foreach (var applied in Applied) applied.Dispose();
        Applied.Clear();
    }

    private static void Raise(PlayerKey player)
    {
        var handlers = Changed;
        if (handlers == null) return;
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(player); }
            catch (Exception error) { GameplayRuntime.ReportHandler("effects", error); }
        }
    }

    internal sealed class EffectsRecord
    {
        internal const int Version = 1;
        public uint Next = 1;
        public List<EffectEntry> Active = new();
    }

    internal sealed class EffectEntry
    {
        public uint Id;
        public string Effect;
        public string Name;
        public string Source;
        public double From;
        // Negative: until removed. JSON has no infinity.
        public double Until = -1;
        public int Stacks = 1;
        public bool Shown;
        public List<EntryChannel> Channels = new();

        internal ActiveEffect ToActive(PlayerKey player) => new(new EffectHandle(player, Id), Effect, Name, Stacks, From, Until, Shown, Source,
            Channels.Select(c => new EffectChannel(c.Channel, c.Op, c.Value)).ToArray());
    }

    internal sealed class EntryChannel
    {
        public ModChannel Channel;
        public ModOp Op;
        public float Value;
    }

    private sealed class EffectsView
    {
        internal List<ActiveEffect> Entries = new();
    }

    private sealed class ViewCodec : INetCodec<EffectsView>
    {
        private const byte Format = 1;

        public void Write(BinaryWriter writer, in EffectsView value)
        {
            writer.Write(Format);
            writer.Write((byte)Math.Min(value.Entries.Count, byte.MaxValue));
            foreach (var effect in value.Entries.Take(byte.MaxValue))
            {
                writer.Write(effect.Handle.Id);
                writer.Write(effect.Effect ?? "");
                writer.Write(effect.NameKey ?? "");
                writer.Write((byte)Math.Clamp(effect.Stacks, 1, byte.MaxValue));
                writer.Write(effect.FromHours);
                writer.Write(effect.UntilHours);
                writer.Write(effect.Shown);
                writer.Write((byte)effect.Channels.Count);
                foreach (var change in effect.Channels)
                {
                    writer.Write((ushort)change.Channel);
                    writer.Write((byte)change.Op);
                    writer.Write(change.Value);
                }
            }
        }

        public EffectsView Read(BinaryReader reader)
        {
            if (reader.ReadByte() != Format) throw new InvalidDataException();
            var view = new EffectsView();
            GameplayAuthority.TryGetLocalKey(out var local);
            for (int i = 0, count = reader.ReadByte(); i < count; i++)
            {
                var id = reader.ReadUInt32();
                var effect = reader.ReadString();
                var name = reader.ReadString();
                var stacks = reader.ReadByte();
                var from = reader.ReadDouble();
                var until = reader.ReadDouble();
                var shown = reader.ReadBoolean();
                var channels = new EffectChannel[reader.ReadByte()];
                for (var c = 0; c < channels.Length; c++)
                {
                    var channel = (ModChannel)reader.ReadUInt16();
                    var op = (ModOp)reader.ReadByte();
                    var value = reader.ReadSingle();
                    if (!Enum.IsDefined(channel) || !Enum.IsDefined(op) || !float.IsFinite(value)) throw new InvalidDataException();
                    channels[c] = new EffectChannel(channel, op, value);
                }
                view.Entries.Add(new ActiveEffect(new EffectHandle(local, id), effect, name.Length == 0 ? null : name, Math.Max(1, (int)stacks),
                    from, until, shown, "server", channels));
            }
            return view;
        }
    }
}
