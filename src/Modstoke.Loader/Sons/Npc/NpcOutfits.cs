// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Modstoke.Loader;
using global::Sons.Ai.Vail;
using global::Sons.Items.Core;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Modstoke.Sons.Npc;

// The look of what an NPC holds in the hand the game's weapon chooser fills (the left hand's Weapon node of the male
// rigs). A weapon a mod registers becomes an entry of that chooser, appended the first time an actor on this machine
// holds it, with its model on the node: the mod's own model, or the item's as a copy of the renderable the game hangs
// its AI torch from, pointed at the item's own asset so it loads as the torch does, and made to load it under itself,
// where the weapon's grip places it in the node's frame (the bone clubs' own). The game picks an entry whenever it
// dresses the actor (SetVariation); while the actor holds one of ours, a pick of the default (the bone clubs) or of
// nothing it lists becomes ours, and the torch, or any other entry an outfit names, goes through. The outfit's index,
// which the game sends clients and saves, is never touched.
// The heavy holds his club in his right hand with no chooser, and his LODs turn its renderer on and off (VailActorLods):
// a model of a mod's own is drawn by that renderer, its mesh and materials and the club's pose swapped while he holds
// it, so it comes and goes with his LODs, and with the club when the game gives him the boat engine instead. A dedicated
// server shows nothing and appends nothing.
internal static class NpcOutfits
{
    // The heavy's club blows (HeavyMaleCannibalActor/Melee).
    internal const string HeavyClubMelee = "RightClubMelee";
    private const string TorchEntry = "Torch";
    // What each chooser here holds of ours, by the chooser.
    private static readonly Dictionary<IntPtr, string> Holding = new();
    // The heavies' clubs drawing a model of ours, by the club.
    private static readonly Dictionary<IntPtr, Club> Clubs = new();
    // Each item's renderable asset, found once.
    private static readonly Dictionary<int, UnityEngine.AddressableAssets.AssetReference> Assets = new();
    // Each model of a mod's own as its bundle gave it, or null where it could not be made.
    private static readonly Dictionary<NpcWeaponModel, GameObject> Models = new();
    private static readonly HashSet<string> Logged = new(StringComparer.Ordinal);
    private static bool _hooked;

    // A heavy's club drawing one of ours, with what it drew before.
    private sealed class Club
    {
        internal string Weapon;
        internal Mesh Mesh;
        internal Material[] Materials;
        internal Vector3 Position, Scale;
        internal Quaternion Rotation;
    }

    // Shows the weapon in the actor's hand; null when shown, else why not.
    internal static string Dress(VailActor actor, string id, NpcWeapon weapon)
    {
        if (GameBuild.IsDedicatedServer) return null;
        var chooser = ChooserOf(actor);
        if (chooser == null) return HeavyClub(actor) is { } club ? Swap(club, id, weapon) : "its rig has no weapon chooser";
        if (Entry(chooser, id) == null && Append(chooser, id, weapon) is { } refused) return refused;
        Hook();
        Holding[chooser.Pointer] = id;
        chooser.ChooseWeapon(id);
        return null;
    }

    // Gives the actor back the weapon its outfit names.
    internal static void Undress(VailActor actor)
    {
        var chooser = ChooserOf(actor);
        if (chooser == null)
        {
            // A client undresses every copy attached holding nothing, in the frames of a join: the rig is searched only
            // while some heavy draws one of ours.
            if (Clubs.Count > 0 && HeavyClub(actor) is { } club && Clubs.Remove(club.Pointer, out var swapped)) Restore(club, swapped);
            return;
        }
        if (!Holding.Remove(chooser.Pointer)) return;
        var variations = actor._actorVariations;
        var outfits = variations._outfits;
        var index = variations._currentIdx;
        chooser.ChooseWeapon(outfits is not null && index >= 0 && index < outfits.Count ? outfits[index]?._weapon : null);
    }

    // Whether the weapon goes in this actor's hand: any in a chooser's, one with a model of the mod's own in the heavy's.
    internal static bool CanDress(VailActor actor, NpcWeapon weapon) => HasChooser(actor) || weapon.Model != null && HeavyClub(actor) != null;

    // The node a weapon of ours sits on: the chooser's, or the one the heavy's club hangs from.
    internal static Transform Hand(VailActor actor) => ChooserOf(actor)?.transform ?? HeavyClub(actor)?.transform.parent;

    // The heavy's club (HeavyEngineEquip hides it while he holds the boat engine), or null for any other rig.
    internal static GameObject HeavyClub(VailActor actor)
    {
        var equip = actor.GetComponentInChildren<HeavyEngineEquip>(true);
        var club = equip is { WasCollected: false } && equip ? equip._hideObject : null;
        return club is { WasCollected: false } && club && club.GetComponent<MeshFilter>() is { } filter && filter ? club : null;
    }

    // The entry this actor's chooser shows now, what the heavy's club draws, or null.
    internal static string Shown(VailActor actor)
    {
        var chooser = ChooserOf(actor);
        if (chooser == null)
            return HeavyClub(actor) is not { } club ? null : Clubs.TryGetValue(club.Pointer, out var swapped) ? swapped.Weapon : "his own club";
        var weapons = chooser._weapons;
        if (weapons is null) return null;
        foreach (var entry in weapons)
        {
            var objects = entry?._gameObjects;
            if (objects is null) continue;
            foreach (var model in objects)
                if (model is { WasCollected: false } && model && model.activeSelf) return entry._name;
        }
        return null;
    }

    internal static bool HasChooser(VailActor actor) => ChooserOf(actor) != null;

    // Finds the item's model and hooks the chooser, so the first actor to hold it pays for neither.
    internal static void Prepare(NpcWeapon weapon)
    {
        if (GameBuild.IsDedicatedServer) return;
        Hook();
        if (weapon.ItemId > 0) TryAsset(weapon.ItemId, out _);
    }

    // Makes the mod's own model from its bundle, outside the world's scene loading.
    internal static void PrepareModel(NpcWeapon weapon)
    {
        if (!GameBuild.IsDedicatedServer && weapon.Model != null) TryModel(weapon.Model, out _);
    }

    internal static string ModelState(NpcWeaponModel model) => GameBuild.IsDedicatedServer ? " (not drawn here)"
        : !Models.TryGetValue(model, out var prefab) ? " (not made yet)" : prefab != null ? " (ready)" : " (can't be shown here)";

    // A first dressing while the world loads, on a copy of a pooled rig's hand kept off under an inactive object: each
    // weapon appended and chosen there, so the first actor dressed in play pays for his own model alone. The prefab is
    // only read; a hand whose models are not all under its node gets the entries without the choosing, which would turn
    // the prefab's own models on and off. The items' weapons, or those with a model of the mod's own once it is made.
    internal static string Rehearse(VailActor prefab, IReadOnlyDictionary<string, NpcWeapon> weapons, bool models)
    {
        if (GameBuild.IsDedicatedServer) return "a dedicated server dresses none";
        var hand = ChooserOf(prefab);
        if (hand == null) return "no weapon chooser";
        var nursery = new GameObject("npc weapon rehearsal");
        nursery.SetActive(false);
        EnemyWeaponChooser copy = null;
        try
        {
            copy = Object.Instantiate(hand.gameObject, nursery.transform, false).GetComponent<EnemyWeaponChooser>();
            var own = Within(copy);
            var dressed = 0;
            var asked = 0;
            foreach (var (id, weapon) in weapons)
            {
                if (models ? weapon.Model == null || !Models.TryGetValue(weapon.Model, out var made) || made == null : weapon.Model != null) continue;
                asked++;
                if (Append(copy, id, weapon) is { } refused) return "not dressed: " + refused;
                if (!own) continue;
                Holding[copy.Pointer] = id;
                copy.ChooseWeapon(id);
                dressed++;
            }
            return dressed + " of " + asked + " weapon(s) dressed on a copy of its hand" + (own ? "" : " (its models are not all under the hand)");
        }
        finally
        {
            // The copy's pointer may be another chooser's once it is gone.
            if (copy is not null) Holding.Remove(copy.Pointer);
            Object.Destroy(nursery);
        }
    }

    // Whether every model the chooser shows lies under its own node.
    private static bool Within(EnemyWeaponChooser chooser)
    {
        var weapons = chooser._weapons;
        if (weapons is null) return false;
        foreach (var entry in weapons)
        {
            var objects = entry?._gameObjects;
            if (objects is null) continue;
            foreach (var model in objects)
                if (model is { WasCollected: false } && model && !model.transform.IsChildOf(chooser.transform)) return false;
        }
        return true;
    }

    // Moves the weapon's model in this actor's hand to the weapon's grip; false when it has none made.
    internal static bool Regrip(VailActor actor, string id, NpcWeapon weapon)
    {
        var chooser = ChooserOf(actor);
        if (chooser == null)
        {
            if (HeavyClub(actor) is not { } club || !Clubs.TryGetValue(club.Pointer, out var swapped) || swapped.Weapon != id
                || weapon.Model == null || !TryModel(weapon.Model, out var prefab)) return false;
            PoseClub(club.transform, weapon, prefab.transform, FirstMesh(prefab).transform);
            return true;
        }
        var model = Entry(chooser, id)?._gameObjects is { Length: > 0 } objects ? objects[0] : null;
        if (model is null || !model) return false;
        Pose(model.transform, weapon);
        return true;
    }

    internal static void Reset()
    {
        Holding.Clear();
        Clubs.Clear();
    }

    private static EnemyWeaponChooser ChooserOf(VailActor actor)
    {
        var variations = actor._actorVariations;
        var chooser = variations is { WasCollected: false } && variations ? variations._weaponChooser : null;
        return chooser is { WasCollected: false } && chooser ? chooser : null;
    }

    private static EnemyWeaponChooser.WeaponInfo Entry(EnemyWeaponChooser chooser, string name)
    {
        var weapons = chooser._weapons;
        if (weapons is null) return null;
        foreach (var entry in weapons)
            if (entry is not null && entry._name == name) return entry;
        return null;
    }

    // The model goes on the chooser's node, off until chosen: a copy of the mod's own, or of the torch's renderable with the
    // item's asset in it. The entry is added after the game's own.
    private static string Append(EnemyWeaponChooser chooser, string id, NpcWeapon weapon)
    {
        GameObject model = null;
        if (weapon.Model != null) TryModel(weapon.Model, out model);
        var template = model == null ? TorchRenderable(chooser) : null;
        UnityEngine.AddressableAssets.AssetReference asset = null;
        if (model == null)
        {
            if (weapon.ItemId <= 0) return "its model can't be shown here and it names no item to show instead";
            if (template == null) return "its chooser has no torch to copy a renderable from";
            if (!TryAsset(weapon.ItemId, out asset)) return "item " + weapon.ItemId + " has no renderable asset";
        }
        using var capture = Timings.MeasureCapture("Npc.Weapons.Model");
        var nursery = new GameObject("npc weapon");
        nursery.SetActive(false);
        try
        {
            if (model != null)
            {
                var own = Object.Instantiate(model, nursery.transform, false);
                own.name = id;
                own.SetActive(false);
                own.transform.SetParent(chooser.transform, false);
                foreach (var part in own.GetComponentsInChildren<Transform>(true)) part.gameObject.layer = chooser.gameObject.layer;
                Pose(own.transform, weapon);
                own.transform.localScale = Vector3.one * weapon.Model.Scale;
                Add(chooser, id, own);
                return null;
            }
            var copy = Object.Instantiate(template.gameObject, nursery.transform, false);
            copy.name = id;
            // The torch's own children and parts (its flame, light and sound) stay behind; the renderable loads the item.
            var children = copy.transform.childCount;
            for (var i = children - 1; i >= 0; i--) Object.DestroyImmediate(copy.transform.GetChild(i).gameObject);
            var parts = new List<string>();
            foreach (var part in copy.GetComponents<Component>())
                if (part is not null && part.TryCast<Transform>() is null && part.TryCast<ItemRenderable>() is null)
                {
                    parts.Add(part.GetIl2CppType().Name);
                    Object.DestroyImmediate(part);
                }
            if (Logged.Add(id))
                RuntimeEntryPoint.LogSource?.LogInfo("[Npc] " + id + " is held as a copy of the torch's renderable " + template.name + " with item " + weapon.ItemId
                    + "'s asset, without its " + children + " child object(s)" + (parts.Count > 0 ? " and its " + string.Join(", ", parts) : ""));
            var renderable = copy.GetComponent<ItemRenderable>();
            renderable._itemId = weapon.ItemId;
            renderable._baseRenderable = asset;
            renderable._useVariations = renderable._hasVariations = renderable._useAnimated = false;
            renderable._createRenderableAsChild = true;
            renderable._cachedLoadedObject = null;
            copy.SetActive(false);
            copy.transform.SetParent(chooser.transform, false);
            copy.layer = template.gameObject.layer;
            Pose(copy.transform, weapon);
            Add(chooser, id, copy);
            return null;
        }
        finally
        {
            Object.Destroy(nursery);
        }
    }

    private static void Add(EnemyWeaponChooser chooser, string id, GameObject model)
    {
        var weapons = chooser._weapons;
        var grown = new Il2CppReferenceArray<EnemyWeaponChooser.WeaponInfo>(weapons.Length + 1);
        for (var i = 0; i < weapons.Length; i++) grown[i] = weapons[i];
        var models = new Il2CppReferenceArray<GameObject>(1);
        models[0] = model;
        grown[weapons.Length] = new EnemyWeaponChooser.WeaponInfo { _name = id, _default = false, _gameObjects = models };
        chooser._weapons = grown;
    }

    // The heavy's club draws the model's mesh at the weapon's grip until Undress gives it its own back.
    private static string Swap(GameObject club, string id, NpcWeapon weapon)
    {
        if (weapon.Model == null || !TryModel(weapon.Model, out var model)) return "the heavy's club gives way only to a model of a mod's own, and none can be shown here";
        if (Clubs.TryGetValue(club.Pointer, out var swapped) && swapped.Weapon == id) return null;
        var part = FirstMesh(model);
        var renderer = club.GetComponent<MeshRenderer>();
        if (part == null || part.GetComponent<MeshRenderer>() is not { } drawn || renderer == null || !renderer) return "the model or the heavy's club has no mesh renderer";
        using var capture = Timings.MeasureCapture("Npc.Weapons.Model");
        var filter = club.GetComponent<MeshFilter>();
        var transform = club.transform;
        if (swapped == null)
            Clubs[club.Pointer] = swapped = new Club
            {
                Mesh = filter.sharedMesh, Materials = renderer.sharedMaterials,
                Position = transform.localPosition, Rotation = transform.localRotation, Scale = transform.localScale
            };
        swapped.Weapon = id;
        filter.sharedMesh = part.sharedMesh;
        renderer.sharedMaterials = drawn.sharedMaterials;
        PoseClub(transform, weapon, model.transform, part.transform);
        return null;
    }

    private static void Restore(GameObject club, Club swapped)
    {
        if (club is null || club.WasCollected || !club) return;
        club.GetComponent<MeshFilter>().sharedMesh = swapped.Mesh;
        club.GetComponent<MeshRenderer>().sharedMaterials = swapped.Materials;
        club.transform.SetLocalPositionAndRotation(swapped.Position, swapped.Rotation);
        club.transform.localScale = swapped.Scale;
    }

    // The club takes the pose the mesh has in the model while the model sits at the weapon's grip, scaled as the model is.
    private static void PoseClub(Transform club, NpcWeapon weapon, Transform model, Transform part)
    {
        var position = Vector3.zero;
        var rotation = Quaternion.identity;
        var scale = 1f;
        for (var level = part; level != null && level.Pointer != model.Pointer; level = level.parent)
        {
            position = level.localRotation * (position * level.localScale.x) + level.localPosition;
            rotation = level.localRotation * rotation;
            scale *= level.localScale.x;
        }
        var grip = Quaternion.Euler(weapon.GripEuler.X, weapon.GripEuler.Y, weapon.GripEuler.Z);
        var size = weapon.Model.Scale;
        club.SetLocalPositionAndRotation(new Vector3(weapon.GripOffset.X, weapon.GripOffset.Y, weapon.GripOffset.Z) + grip * (position * size), grip * rotation);
        club.localScale = Vector3.one * (scale * size);
    }

    // The model's nearest mesh: its LOD0.
    private static MeshFilter FirstMesh(GameObject model)
    {
        var filters = model.GetComponentsInChildren<MeshFilter>(true);
        foreach (var filter in filters)
            if (filter.name.EndsWith("_LOD0", StringComparison.Ordinal)) return filter;
        return filters.Length > 0 ? filters[0] : null;
    }

    // The mod's own model as its bundle gives it, made once; where it can't be, said once in the log.
    private static bool TryModel(NpcWeaponModel model, out GameObject prefab)
    {
        if (Models.TryGetValue(model, out prefab)) return prefab != null;
        string problem;
        if (ItemArt.TryLoadBundle(model.Owner, model.Bundle, out var bundle, out problem)
            && ItemArt.TryGetTemplate(bundle, model.Code, model.Textures ?? model.Code, out var template, out problem))
            prefab = template.transform.GetChild(0).gameObject;
        Models[model] = prefab;
        RuntimeEntryPoint.LogSource?.LogInfo("[Npc] model " + model.Code + " from " + model.Bundle + (prefab != null ? " is ready" : " can't be shown: " + problem));
        return prefab != null;
    }

    private static ItemRenderable TorchRenderable(EnemyWeaponChooser chooser)
    {
        var torch = Entry(chooser, TorchEntry)?._gameObjects is { Length: > 0 } objects ? objects[0] : null;
        var renderable = torch is null || !torch ? null : torch.GetComponentInChildren<ItemRenderable>(true);
        return renderable is null || !renderable ? null : renderable;
    }

    private static void Pose(Transform model, NpcWeapon weapon) => model.SetLocalPositionAndRotation(
        new Vector3(weapon.GripOffset.X, weapon.GripOffset.Y, weapon.GripOffset.Z), Quaternion.Euler(weapon.GripEuler.X, weapon.GripEuler.Y, weapon.GripEuler.Z));

    // The asset of the item's first renderable, from its held, prop or pickup prefab.
    private static bool TryAsset(int itemId, out UnityEngine.AddressableAssets.AssetReference asset)
    {
        if (Assets.TryGetValue(itemId, out asset)) return asset != null;
        var item = ItemDatabaseManager._instance ? ItemDatabaseManager.ItemById(itemId) : null;
        if (item is not null && item)
            foreach (var prefab in new[] { item._heldPrefab, item._propPrefab, item._pickupPrefab })
            {
                if (prefab is null || !prefab) continue;
                foreach (var renderable in prefab.GetComponentsInChildren<ItemRenderable>(true))
                    if (renderable._itemId == itemId && renderable._baseRenderable is { } found && !string.IsNullOrEmpty(found.m_AssetGUID))
                    {
                        asset = found;
                        break;
                    }
                if (asset != null) break;
            }
        // Not kept while the item database is still loading.
        if (asset != null || item is not null && item) Assets[itemId] = asset;
        RuntimeEntryPoint.LogSource?.LogInfo("[Npc] item " + itemId + (asset != null ? "'s renderable asset is " + asset.m_AssetGUID : " has no renderable asset to hold"));
        return asset != null;
    }

    private static void Hook()
    {
        if (_hooked) return;
        _hooked = true;
        try
        {
            new HarmonyLib.Harmony(RuntimeEntryPoint.PluginGuid + ".sons-npc-outfits").Patch(
                AccessTools.Method(typeof(EnemyWeaponChooser), nameof(EnemyWeaponChooser.ChooseWeapon))
                    ?? throw new MissingMethodException(nameof(EnemyWeaponChooser), nameof(EnemyWeaponChooser.ChooseWeapon)),
                prefix: new HarmonyMethod(typeof(NpcOutfits), nameof(BeforeChoose)));
        }
        catch (Exception error)
        {
            RuntimeEntryPoint.LogSource?.LogWarning("NPC weapons go back to the game's own whenever it dresses an NPC again: " + error.Message);
        }
    }

    // The game dressing an actor that holds ours: its default or an unknown name becomes ours; a named entry of its own
    // (the torch) goes through.
    private static void BeforeChoose(EnemyWeaponChooser __instance, ref string __0)
    {
        if (Holding.Count == 0 || !Holding.TryGetValue(__instance.Pointer, out var id) || __0 == id) return;
        var asked = string.IsNullOrEmpty(__0) ? null : Entry(__instance, __0);
        if (asked is null || asked._default) __0 = id;
    }
}
