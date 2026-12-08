// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Globalization;

namespace Modstoke.Sons.Gameplay;

// Where a tracked item goes on a server, as the server sees its joined players move it: into a storage and out of it,
// onto the ground as a pickup and back up. The record goes with the item, so whoever takes it gets its condition. A
// storage request is the client's word, so it counts only when the item it carries is the one it names, the server's
// own slot backs it (the item really lies there to be taken), no server policy refused it, and the player isn't moving
// tools faster than hands do; it is settled on the next tick, or at once before a later drop or pickup so they apply in
// order. Drops are seen as the server spawns them, and pickups arrive on the bus once the server has removed them. A
// listen host's own hands move nothing here, and single player has one account, whose records never need to move.
public static partial class ItemCondition
{
    // A player moves a tool in or out of storage at most this often; faster requests keep their records where they are.
    private const float StorageSeconds = 0.5f;
    private static readonly List<(StorageRequest Request, PlayerKey Player)> HeldStorage = new();
    private static readonly Dictionary<PlayerKey, float> StorageAt = new();

    private static void InstallCustody()
    {
        ServerStorage.Receiving += OnStorage;
        ServerItemDrops.Handled += OnDropped;
        GameplayEvents.Subscribe(GameplayEventKind.ItemPickedUp, OnPickedUp, EventSide.Remote);
    }

    private static void OnStorage(StorageRequest request)
    {
        try
        {
            var itemId = request.RequestedItemId;
            if (!IsActive || !Tracked.ContainsKey(itemId) || request.RequestedInstanceItemId != itemId || request.SourceSession == null
                || !GameplayAuthority.TryGetKey(request.SourceSession, out var player)) return;
            var status = request.InspectTargetSlot(out var slot);
            if (status != StorageReadStatus.Success || request.Operation == StorageOperation.Remove
                && (slot.HasItemEntry != true || slot.ItemId != itemId || slot.NativeItemCount is not > 0)) return;
            var now = UnityEngine.Time.unscaledTime;
            if (StorageAt.TryGetValue(player, out var at) && now - at < StorageSeconds) return;
            StorageAt[player] = now;
            HeldStorage.Add((request, player));
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("item condition storage", error); }
    }

    private static void SettleStorage()
    {
        if (HeldStorage.Count == 0) return;
        foreach (var (request, player) in HeldStorage)
        {
            if (request.IsRejected) continue;
            var place = "s:" + _epoch + ":" + request.RequestedTargetNetworkId.ToString(CultureInfo.InvariantCulture);
            if (request.Operation == StorageOperation.Add) PutDown(player, request.RequestedItemId, place);
            else TakeUp(player, request.RequestedItemId, place);
        }
        HeldStorage.Clear();
    }

    private static void OnDropped(ItemDropObservation drop)
    {
        try
        {
            var source = drop.Source;
            SettleStorage();
            if (!IsActive || source?.SourceSession == null || drop.Outcome != ItemDropCallOutcome.Returned || !drop.PolicyAllowed
                || source.RequestedInstanceItemId is not { } itemId || !Tracked.ContainsKey(itemId)
                || !GameplayAuthority.TryGetKey(source.SourceSession, out var player)) return;
            foreach (var result in drop.FactoryResults)
                if (result.Status == ItemDropResultReadStatus.Available && result.NetworkId is { } pickup && pickup != 0)
                {
                    PutDown(player, itemId, "p:" + _epoch + ":" + pickup.ToString(CultureInfo.InvariantCulture));
                    return;
                }
        }
        catch (Exception error) { GameplayRuntime.ReportHandler("item condition drops", error); }
    }

    private static void OnPickedUp(in GameplayEvent e)
    {
        if (e.Trust != Trust.ServerObserved || e.NodeId == 0 || !Tracked.ContainsKey(e.ItemId) || !IsActive) return;
        SettleStorage();
        TakeUp(e.Actor, e.ItemId, "p:" + _epoch + ":" + e.NodeId.ToString(CultureInfo.InvariantCulture));
    }

    private static void PutDown(PlayerKey player, int itemId, string place)
    {
        if (_records is not { IsReady: true, IsReadOnly: false } || !_records.TryRead(player, out var ledger)
            || ledger.Held(itemId) is not { } entry) return;
        entry.Place = place;
        entry.Hours = GameClock.GameHours;
        _records.Write(player, ledger);
    }

    // Whoever takes the item from that place takes its record, the putter's own first. A record the taker held already
    // can't be in their hands too, so it is marked lost and stays as their fallback.
    private static void TakeUp(PlayerKey player, int itemId, string place)
    {
        if (_records is not { IsReady: true, IsReadOnly: false }) return;
        PlayerKey from = default;
        ConditionEntry moved = null;
        foreach (var owner in _records.Players)
        {
            if (!_records.TryRead(owner, out var ledger)) continue;
            foreach (var entry in ledger.Items)
                if (entry.Item == itemId && entry.Place == place && (moved == null || owner == player))
                {
                    from = owner;
                    moved = entry;
                }
            if (moved != null && from == player) break;
        }
        if (moved == null) return;
        TryRead(player, itemId, out var before);
        _records.TryRead(from, out var source);
        if (from != player)
        {
            TryRead(from, itemId, out var fromBefore);
            source.Items.Remove(moved);
            _records.Write(from, source);
            TryRead(from, itemId, out var fromAfter);
            if (fromAfter != fromBefore) Report(from, itemId, fromBefore, fromAfter, "custody");
        }
        var target = _records.GetOrCreate(player);
        if (from != player)
        {
            if (target.Held(itemId) is { } held) held.Place = "?";
            target.Keep(moved);
        }
        else if (target.Held(itemId) is { } held && held != moved) held.Place = "?";
        moved.Place = "";
        moved.Hours = GameClock.GameHours;
        _records.Write(player, target);
        var after = moved.State;
        if (after != before) Report(player, itemId, before, after, "custody");
    }
}
