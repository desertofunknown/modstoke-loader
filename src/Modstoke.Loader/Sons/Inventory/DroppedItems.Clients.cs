// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using Modstoke.Loader;
using Modstoke.Sons.Gameplay;
using RedLoader;
using global::Sons.Gameplay;
using global::Sons.Inventory;
using global::Sons.Items.Core;
using global::Sons.Multiplayer;
using TheForest.Items.Inventory;
using TheForest.Utils;

namespace Modstoke.Sons
{
    // A client writes its own player save, and only where the game has it do so: at a shelter or bed it saves at
    // (SaveInteract), on the game's queued client autosave and on the console's saveplayer, the only callers of
    // CoopSaveUtils.SavePlayerData. A dedicated server's autosave writes the world alone and a host's save menu the
    // world and the host; neither asks the clients. So what a client drops stays in that client's save until it saves
    // again, and after a rejoin the item was carried and lying both, for good once the world save kept the pickup.
    // The server asks a Modstoke client to save after each drop or throw of its that the server spawns and a duplicate
    // matters for (Matters), and after it takes a pickup the world save keeps (the Owner key modstoke/drops.save counts
    // the asks). The client saves where its frame is covered, as its pause menu opens or its inventory closes, or at
    // once when the server hurries it (modstoke/drops.now): another player wants the drop, or the world is saving. It
    // answers once a save of its own has gone through after an ask (the intent modstoke/drops.saved). Until then its
    // drop stays out of the world save and no other player can take it (modstoke/drops.held lists them for Modstoke
    // clients; a refused take asks the server to hurry the owner with modstoke/drops.wanted), and if the client leaves
    // first the pickup goes, since its save still holds the item. The client's word is all a server has about a save
    // only the client writes. Vanilla clients take part in none of this: their drops are the game's, and their takes
    // only hurry the owner.
    internal static partial class DroppedItems
    {
        private const string SaveAskKey = "drops.save", HurryKey = "drops.now", HeldKey = "drops.held",
            SavedIntent = "drops.saved", WantedIntent = "drops.wanted";
        // A save that didn't go through is tried again no sooner; an answer goes again until the server takes it; a
        // refused take asks for the owner's save at most this often.
        private const long RetryMs = 3000, AnswerMs = 2000, WantedMs = 1000;
        private static NetStateKey<int> _saveAsk, _hurry;
        private static NetStateKey<ulong[]> _held;
        // On a server: drops waiting on their player's save, and each player's latest ask and latest answer.
        private static readonly List<Held> Unsaved = new();
        private static readonly Dictionary<PlayerKey, int> Asked = new(), Answered = new();
        // On a client: the latest ask, the latest to save at once, the one the save under way answers, the latest saved
        // and the latest answered; and other players' drops waiting on their saves, by network id, with their owner.
        private static int _asked, _hurried, _saving, _saved, _answered, _answering;
        private static bool _covered, _inventoryOpen;
        private static long _retryAt, _answerAt, _wantedAt;
        private static Guid _answer;
        private static readonly Dictionary<ulong, ulong> Waiting = new();

        // Saver is null for an item the world save does not keep; it goes into the save with the answer. Ours is false
        // for the saver the game's own pickup came with.
        private sealed record Held(PlayerKey Owner, int Ask, PickUp Pickup, ulong Entity, WorldItemSaver Saver, bool Ours);

        private static void StartClientSaves()
        {
            _saveAsk = NetState.Register(GameplayNet.LoaderModule, SaveAskKey, NetScope.Owner, NetCodecs.Int32);
            _saveAsk.Changed += ask => { if (BoltNetwork.isClient) _asked = Math.Max(_asked, ask); };
            _hurry = NetState.Register(GameplayNet.LoaderModule, HurryKey, NetScope.Owner, NetCodecs.Int32);
            _hurry.Changed += ask => { if (BoltNetwork.isClient) _hurried = Math.Max(_hurried, ask); };
            _held = NetState.Register(GameplayNet.LoaderModule, HeldKey, NetScope.World, NetCodecs.Json<ulong[]>());
            _held.Changed += OnHeldChanged;
            NetIntents.Handle<int>(GameplayNet.LoaderModule, SavedIntent, NetCodecs.Int32, OnClientSaved);
            NetIntents.Handle<ulong>(GameplayNet.LoaderModule, WantedIntent, NetCodecs.Json<ulong>(), OnWanted);
            NetIntents.Answered += OnAnswered;
            ServerSessions.Closed += OnClientLeft;
            ServerPickups.Destroying += OnPickupTaken;
            SaveLifecycle.Lifecycle += OnSave;
            GameRuntime.PauseMenuChanged += e => { if (e.Open) _covered = true; };
            GlobalEvents.OnUpdate.Subscribe(TickClientSave);
        }

        // On a server: a client that hears the save asks, whose own save comes before the world keeps its drop.
        private static bool SavesFirst(PlayerKey owner) =>
            owner.IsValid && BoltNetwork.isServer && GameplayNet.Hears(owner, GameplayNet.LoaderModule);

        // What a duplicate is worth a save for: a mod's item, one whose pickup the world save keeps by itself, one unique
        // to its instance (a gun with its rounds) and anything a player carries only one of. Resources, food and
        // ammunition stay the game's, so building asks no saves.
        private static bool Matters(PickUp pickup, WorldItemSaver saver)
        {
            if (saver != null || ItemIds.TryGetOwner(pickup._itemId, out _)) return true;
            var data = ItemDatabaseManager._instance ? ItemDatabaseManager.ItemById(pickup._itemId) : null;
            return data != null && (data._eachInstanceIsUnique || data._maxAmount == 1);
        }

        private static bool Holds(PickUp pickup) => Unsaved.Exists(held => held.Pickup.Pointer == pickup.Pointer);

        private static void Hold(PickUp pickup, PlayerKey owner, WorldItemSaver saver, bool ours)
        {
            // The game's own saver put its pickup in the world save as it woke.
            if (saver != null && !ours) WorldItemManager.UnregisterItem(saver, true);
            var entity = pickup.GetComponent<BoltEntity>();
            Unsaved.Add(new Held(owner, Ask(owner), pickup, Live(entity) && entity.isAttached ? entity.networkId.PackedValue : 0, saver, ours));
            PublishHeld();
            if (saver != null)
                RuntimeEntryPoint.LogSource?.LogInfo("Item " + pickup._itemId + " a player dropped lies at "
                    + pickup.transform.position.ToString("F1") + " and goes into the world save once their own save no longer has it.");
        }

        private static int Ask(PlayerKey player)
        {
            var ask = Asked.GetValueOrDefault(player) + 1;
            Asked[player] = ask;
            _saveAsk.TrySet(player, ask);
            return ask;
        }

        private static void Hurry(PlayerKey player)
        {
            var ask = Asked.GetValueOrDefault(player);
            if (ask > Answered.GetValueOrDefault(player)) _hurry.TrySet(player, ask);
        }

        // What Modstoke clients may not take yet: network id and owner, in pairs.
        private static void PublishHeld()
        {
            var pairs = new List<ulong>(Unsaved.Count * 2);
            foreach (var held in Unsaved)
                if (held.Entity != 0)
                {
                    pairs.Add(held.Entity);
                    pairs.Add(held.Owner.SteamId);
                }
            _held.TrySet(pairs.ToArray());
        }

        private static IntentVerdict OnClientSaved(IntentContext<int> context)
        {
            if (context.IsLocal) return IntentVerdict.Accept();
            var owner = context.Sender;
            if (context.Request <= 0 || context.Request > Asked.GetValueOrDefault(owner))
                return IntentVerdict.Reject("No save was asked for.");
            Answered[owner] = Math.Max(Answered.GetValueOrDefault(owner), context.Request);
            var count = Unsaved.Count;
            for (var index = Unsaved.Count - 1; index >= 0; index--)
            {
                var held = Unsaved[index];
                if (held.Owner != owner || held.Ask > context.Request) continue;
                Unsaved.RemoveAt(index);
                if (held.Saver == null || !Live(held.Saver) || !Live(held.Pickup) || held.Pickup._isCollected) continue;
                if (held.Ours) Register(held.Saver);
                else WorldItemManager.RegisterItem(held.Saver);
            }
            if (Unsaved.Count != count) PublishHeld();
            return IntentVerdict.Accept();
        }

        private static IntentVerdict OnWanted(IntentContext<ulong> context)
        {
            if (context.IsLocal || context.Request == 0) return IntentVerdict.Accept();
            var held = Unsaved.Find(h => h.Entity == context.Request);
            if (held == null) return IntentVerdict.Reject("That drop waits for no save.");
            Hurry(held.Owner);
            return IntentVerdict.Accept();
        }

        private static void OnClientLeft(ServerSession session)
        {
            try
            {
                if (session?.RegisteredSteamId is not { } steamId) return;
                var owner = new PlayerKey(steamId);
                Answered.Remove(owner);
                if (!Asked.Remove(owner)) return;
                // A rejoin starts the count again.
                _saveAsk.TrySet(owner, 0);
                _hurry.TrySet(owner, 0);
                var gone = 0;
                var count = Unsaved.Count;
                for (var index = Unsaved.Count - 1; index >= 0; index--)
                {
                    var held = Unsaved[index];
                    if (held.Owner != owner) continue;
                    Unsaved.RemoveAt(index);
                    var entity = Live(held.Pickup) && !held.Pickup._isCollected ? held.Pickup.GetComponent<BoltEntity>() : null;
                    if (!Live(entity) || !entity.isOwner) continue;
                    BoltNetwork.Destroy(held.Pickup.gameObject);
                    gone++;
                }
                if (Unsaved.Count != count) PublishHeld();
                if (gone > 0)
                    RuntimeEntryPoint.LogSource?.LogInfo(gone + " item(s) a player dropped went with them: they left before their own save "
                        + "no longer had them.");
            }
            catch (Exception error) { Failed(error); }
        }

        // A take that reaches the server: a Modstoke player's of a drop waiting on another's save is refused before it
        // gets here (WaitsForOther), so one that does came from a vanilla client, and the owner's save has to lose the
        // item before they leave. A pickup the world save keeps leaves it at the next save, and is in the taker's save
        // only once they save.
        private static void OnPickupTaken(PickupDestroyRequest request)
        {
            try
            {
                if (request.RegisteredSteamId is not { } steamId || Kept.Count + Unsaved.Count == 0) return;
                var entity = BoltNetwork.FindEntity(new Bolt.NetworkId(request.RequestedPickupNetworkId));
                var pickup = Live(entity) ? entity.GetComponent<PickUp>() : null;
                if (!Live(pickup)) return;
                var taker = new PlayerKey(steamId);
                var index = Unsaved.FindIndex(held => held.Pickup.Pointer == pickup.Pointer);
                if (index >= 0)
                {
                    var owner = Unsaved[index].Owner;
                    Unsaved.RemoveAt(index);
                    PublishHeld();
                    if (owner != taker) Hurry(owner);
                }
                if ((index >= 0 || Kept.Exists(kept => kept.Pickup.Pointer == pickup.Pointer)) && SavesFirst(taker)) Ask(taker);
            }
            catch (Exception error) { Failed(error); }
        }

        /// <summary>Whether a pickup is another player's drop still waiting on their save, which a take now would leave in both saves.</summary>
        /// <remarks>Refused takes hurry that save and tell the player to try again in a moment.</remarks>
        internal static bool WaitsForOther(PickUp pickup)
        {
            if (Unsaved.Count + Waiting.Count == 0 || !Live(pickup)) return false;
            var entity = pickup.GetComponent<BoltEntity>();
            var id = Live(entity) && entity.isAttached ? entity.networkId.PackedValue : 0;
            if (id == 0) return false;
            if (BoltNetwork.isServer)
            {
                // A listen host takes from the world directly.
                var held = Unsaved.Find(h => h.Entity == id);
                if (held == null) return false;
                Hurry(held.Owner);
            }
            else
            {
                if (!Waiting.TryGetValue(id, out var owner) || GameplayAuthority.TryGetLocalKey(out var local) && local.SteamId == owner)
                    return false;
                var now = Environment.TickCount64;
                if (now >= _wantedAt && NetIntents.TrySend(GameplayNet.LoaderModule, WantedIntent, id, out _)) _wantedAt = now + WantedMs;
            }
            Hud.Toast(new ToastSpec(LocalizationStartup.Text["hud.waitForSave"], 3f, "drops/wait"));
            return true;
        }

        private static void OnHeldChanged(ulong[] pairs)
        {
            Waiting.Clear();
            if (!BoltNetwork.isClient || pairs == null) return;
            for (var i = 0; i + 1 < pairs.Length; i += 2) Waiting[pairs[i]] = pairs[i + 1];
        }

        // Any save of the client's own answers the asks it had by then, a shelter's as much as the one asked for. The
        // world saving hurries every player still to answer, so a drop waits at most until the next autosave.
        private static void OnSave(SaveLifecycleEvent e)
        {
            if (e.Operation != "Save") return;
            if (BoltNetwork.isServer)
            {
                if (e.Phase == "Before")
                    foreach (var player in Asked.Keys) Hurry(player);
                return;
            }
            if (!BoltNetwork.isClient) return;
            if (e.Phase == "Before") _saving = _asked;
            else if (e.Phase == "After" && _saving > _saved)
            {
                _saved = _saving;
                RuntimeEntryPoint.LogSource?.LogInfo("Saved this player's data as the server asked (" + _saved + ").");
            }
        }

        // The game's player save takes 7-16 ms in one frame, so an asked one waits for a frame the player isn't looking
        // at the world in: the pause menu opening, the inventory closing. Hurried, it goes at once.
        private static void TickClientSave()
        {
            if (!BoltNetwork.isClient)
            {
                _asked = _hurried = _saved = _answered = 0;
                _covered = false;
                Waiting.Clear();
                return;
            }
            // A save runs within one call, so one still open here threw before its After.
            _saving = 0;
            var now = Environment.TickCount64;
            if (_asked > _saved)
            {
                var open = InventoryOpen();
                if (_inventoryOpen && !open) _covered = true;
                _inventoryOpen = open;
                if ((_covered || _hurried > _saved) && now >= _retryAt && GameRuntime.IsWorldLoaded)
                {
                    _retryAt = now + RetryMs;
                    using var timing = Timings.MeasureCapture("Sons.DroppedItems.Save");
                    CoopSaveUtils.SavePlayerData();
                }
            }
            else _inventoryOpen = false;
            _covered = false;
            if (_saved > _answered && now >= _answerAt
                && NetIntents.TrySend(GameplayNet.LoaderModule, SavedIntent, _saved, out _answer))
            {
                _answering = _saved;
                _answerAt = now + AnswerMs;
            }
        }

        private static bool InventoryOpen()
        {
            var inventory = LocalPlayer.Inventory;
            return inventory != null && inventory._currentView == PlayerInventory.PlayerViews.Inventory;
        }

        private static void OnAnswered(IntentAnswer answer)
        {
            if (answer.Id == _answer && answer.Id != Guid.Empty) _answered = Math.Max(_answered, _answering);
        }

        private static void ForgetSaveAsks()
        {
            Unsaved.Clear();
            Asked.Clear();
            Answered.Clear();
        }
    }
}
