# Gameplay SDK

The pieces gameplay mods share: who a player is, when gameplay should hold still, what players did, where data is
saved, data files, world rules, and replicated state. They live in the Loader under `Modstoke.Sons.Gameplay`
(`src/Modstoke.Loader/Sons/Gameplay`). Everything here runs on the game thread.

"Authority" means single player or a server (listen host or dedicated). Clients ask; the authority decides.

## Players and trust

`PlayerKey(SteamId)` identifies a player in every mode. Single player uses the local Steam ID too, so a world played
alone and later hosted needs no remapping. On a server a remote key is the account the game registered for the
connection, not independent authentication.

`GameplayAuthority.Mode` is `Offline`, `Server` or `Client`; `IsAuthority` is true for the first two.
`TryGetLocalKey` gives the local player's key (false on a dedicated server), `TryGetKey(session)` a remote one. A
session without Steam falls back to one logged key; its records move to the host's real key when the world is first
hosted.

`Trust` ranks evidence: `ClientClaim` (a remote client's own report), `LocalAuthority` (the single player or the
listen host's own action), `ServerObserved` (seen by server hooks) and `ServerAuthored` (decided by the server). A
client claim may unlock a codex entry, or count a little toward skills where the server's rule says so; it never grants
items or rewards.

## The gate and the clock

`GameplayGate.Closed(player)` says why gameplay systems should hold still for a player: `Creative` (including an admin
switching it on mid-session), `Dead`, `Immortal`, `PausedInInventory` (the inventory is open and the world's setting
pauses there), `Loading` and `Cutscene`. `IsOpen(player)` is the usual check, and `Changed` reports changes. The gate is
followed four times a second. On a server, a joined player gets the world-wide reasons plus what the server sees of them
once a second: down or dead, loading in, and the world's immortal setting.

`GameClock.GameHours` is the world's time in hours since day 0, on a client the time the server replicates. `Stepped`
carries ordinary passage at 4 Hz. Anything over a quarter game hour at once, such as sleep, arrives once as `Jumped`,
so a system can apply it in closed form. `DayStarted` fires once per day crossed.

## Gameplay events

`GameplayEvents` is one bus for what players do. Native game events, local feeders and mod events all arrive as a
`GameplayEvent` (kind, actor, session, trust, item, actor type, node, amount, position, key, game hours, frame).

```csharp
var subscription = GameplayEvents.Subscribe(GameplayEventKind.TreeFelled, (in GameplayEvent e) =>
{
    if (e.Trust >= Trust.LocalAuthority && GameplayGate.IsOpen(e.Actor)) Credit(e.Actor, e.NodeId);
});
```

- Events are recorded when they happen and delivered in one batch at the end of the frame, so handlers never run
  inside game code. A handler may publish; that event goes out in the next batch.
- `Publish` sends a mod's own event; a client's trust is capped at `ClientClaim`. Use `Custom` (1024) and up with a
  `Key` for kinds of your own.
- `CopyRecent` reads the last 512 events.
- Events from loading (the game replaying saved inventory and clothing) are dropped.
- The SDK only listens to the game's events and never raises them, since that would tick Steam achievements.

| Kind | Where it comes from | Fields |
|---|---|---|
| ItemPickedUp, ItemCrafted, ItemConsumed, ItemPrinted, StructureCompleted, ClothingAdded, ArmorEquipped | The game's own events | `ItemId`; pickups also `Amount` (count). Eating off a bush is ItemConsumed with `Key` "pickup"; a spoiling food eaten from the inventory carries its state as eaten in `Key` (raw, stale, rotten, dried, cooked or burnt); plated items are ClothingAdded with "plated" |
| Drank | A drink from a water node (lake, river, pot) or from a container carried in the inventory | `Key` the game's drink recipe by its asset name (DirtyWaterStatRecipe for lake, river and unboiled water, CleanWater for boiled, a stew's own recipe), `ItemId` the container or 0 from the world, `Amount` the hydration the recipe gives. `CookingRecipes.TryGetIngredients(key, list)` gives a stew's ingredients (false for water) |
| LogPlaced, DugHole, PointOfInterestDiscovered, ViewedRecording, PlayerDied, DaySurvived | The game's own events | Whatever the game passes: a number in `ItemId` or `Amount`, a name in `Key` |
| WeaponSwung | Stamina paid for a melee swing or tool work | `Amount` stamina cost, `ItemId` held item, `Key` empty for a swing or stab, "tree" for a chop into a tree, "ground" for a ground attack, "dig" for a shovel dig, "saw" for half a second of chainsaw cutting into a tree, "chainsaw" for half a second of any other chainsaw work. The game can pay for one swing twice a frame apart (its animations crossfading); that is told once |
| ItemLifted | Lifting a log or stone | `ItemId` |
| TreeFelled | Felling a tree by hitting it | `NodeId` the tree |
| StrengthGained | The game's own strength gain, read around it | `Amount` gained, `ItemId` the new level, `Key` "level" on a level up |
| WeaponFired | This machine's player fired a ranged weapon (guns, bows and crossbows alike) | `ItemId` the weapon, `Key` the id of the round it was loaded with (empty when unknown); read the round with `WeaponRounds.RoundOf` |
| ItemDropped | An item left this machine's player's inventory for the ground; a drop the game only shows is not one | `ItemId`, `Amount` the count, `Position` where it lies, `NodeId` the pickup's instance id |
| Moved | Once a second while moving | `Amount` metres (ground distance on foot), `Key` Walk, Run, Swim, Climb, or Ride when carried (gliding, falling, carts, ziplines, rafts, sleds) |
| Slept | The game's sleep | `Amount` game hours slept, `Key` "interrupted" when the game woke the player early (an enemy close, a search party) |
| NpcHurt, NpcKilled | `CombatEvidence` | `ActorTypeId`, `Amount` health removed, `Key` melee, ranged, nonlethal (a less-lethal round such as a bean bag), explosion, trap or other, `ItemId` the held item for local hits |
| PlayerHurt | The game's hit on this machine's player (`PlayerStats.Hit`), blocked or not | `Amount` the damage the hit asked for, `Key` melee, ranged, explosion, demonic, fall (the game's landing damage) or other (poison, fire and traps), `ItemId` 1 when the player's block took it, `Position` the attacker. A killing blow's PlayerDied comes before its PlayerHurt |

These events fire on the machine where the player acted. A server also hears its joined players, below.

### Joined players

A server (listen host or dedicated) publishes what it sees its joined players do, `ServerObserved`, with the account the
game registered for the connection as `Actor` and that connection as `Session`. Vanilla players are seen the same way.

| Kind | Seen through | Fields |
|---|---|---|
| TreeFelled | The tree spawn the player's game asks the server for, when it names a tree within 15 m of the player and comes no faster than one every 4 s (a few in hand) | `NodeId` from the tree's GUID, `Position` |
| StructureCompleted | A blueprint finished by the player's ingredient or completion request | `ItemId` the recipe, `NodeId` the blueprint |
| ItemPickedUp | The pickup the server removes for the player, when the server holds that pickup with that item | `ItemId`, `Amount` 1 |
| PlayerRevived | The player reviving another player the server sees down | `NodeId` the revived player |
| CompanionOrderCompleted | Kelvin finishing, after at least 5 s, an order this player gave him (a rest pause isn't an end) | `NodeId` Kelvin, `Key` the order kind |
| Slept | The game's sleep together with the time jump it causes | `Amount` game hours, `Key` "interrupted" as above |
| DaySurvived | A new day while the player is in the world and alive | `ItemId` the day |
| PlayerDied | The player's replicated life state reaching dead (being downed and revived is not a death) | |
| PlayerHurt | A hit the server routes to the player, published at the end of the frame unless a hit policy refused it | `Amount` the damage asked for, `Key` as the local kind, `Position` the attacker's claimed place. Only the player's own game knows whether it blocked: `ItemId` is always 0 here, so a mod that cares asks that game (Survival's wounds do) |
| Moved | Once a second from the server's copy of the player | As the local kind; Walk and Run are told apart by pace, and covering ground without stepping is Ride |
| NpcHurt, NpcKilled | `CombatEvidence`, as below | |

- One action reaches the bus once. The listen host's own actions pass some of the same server hooks with no remote
  connection; those are left to its local feeders. A request another server policy refuses is never published, and a
  repeat of the same tree, build, pickup or revive is dropped.
- A request's payload is the player's game's word. Evidence the server's own state doesn't back isn't published and is
  logged once a minute per player; the game's own handling of the request is never touched.
- These kinds are never taken as claims (`GameplayClaims.IsClaimable` is false for them).

### Client claims

What a joined player's own machine sees and the server can't, such as crafting, eating, chopping and carrying, reaches
the server only as a claim. A mod names the kinds it wants, with its limits, on every side:

```csharp
var claim = GameplayClaims.Accept(GameplayEventKind.ItemCrafted, new ClaimTerms(PerMinute: 20, PerGameHour: 120));
```

- A client sends its own events of those kinds at most every two seconds, only kinds the server takes right now, and
  none while its gate holds it. A server that accepts none (or doesn't run Modstoke) gets nothing.
- The server takes a claim only from a joined player whose gate is open, of an accepted kind it doesn't see itself, and
  within the per-minute and per-game-hour limits for that player and kind, with the amount capped at `MaxAmount`. Each
  is published as `ClientClaim` with the server's own position for the player. Where several mods take a kind, the most
  generous rates and the strictest amount cap apply (0 is no opinion).
- Claims arriving while the gate holds the player are only counted. Other refusals are counted per player and logged
  with the account at most every ten seconds. `gameplay.claims` shows all three.
- A claim is a report, not a grant: each consumer decides what it is worth or ignores it.
- Accept a kind for as long as the mod runs, whatever the side. At the title every machine is its own authority, so a
  mod that accepts only `if (!GameplayAuthority.IsAuthority)` when it starts never offers anything once it joins a
  server, and one that withdraws when a world closes no longer offers after a single-player session.

`CombatEvidence` watches `VailActor.ServerProcessImpact`, where every player hit on an AI actor resolves on its
authority. Single player and a listen host's own hits are `LocalAuthority`; a remote client's hit is `ServerObserved`
and carries its account and connection. A hit nobody can be named for, such as a trap's on a server, isn't published.
It only observes. Remote dismember hits and damage over time don't pass there.

## Records

`GameplayStore` keeps versioned documents in the world save, one per world (`RegisterWorld`) or one per player
(`RegisterPlayers`).

```csharp
var profiles = GameplayStore.RegisterPlayers("author.mymod", "profile", 1, Migrate, () => new Profile());
// later, on the authority
var profile = profiles.GetOrCreate(player);
profile.Felled++;
profiles.Write(player, profile);
```

- Single player and servers keep records inside the world save, so Saved Games restores them with it. A client holds
  none; show it its data through NetState.
- Writes only mark data; the documents are captured when the game saves the world. Nothing touches disk on its own.
- `TryRead` hands back the stored instance for a class; change it and call `Write`.
- A record saved by an older version goes through your migration; returning false keeps it read-only. A record from
  a newer version stays exactly as saved, read-only, until that version runs again.
- Each mod has a budget in the world save. Over it, a per-player document with `SetCompaction` is summarized until it
  fits: players unseen for the set span first, then the least recently seen. A summary that comes back null drops a
  record holding nothing. If summaries alone don't fit, the document is saved over the budget and that is logged, so
  no one's progress stops saving. Any other document keeps its last saved form and its new data waits, logged every ten
  minutes and shown as over in `gameplay.records budget`. A save never fails because of it.
- Large documents are split across save records automatically.
- Wait for `IsReady` or `Loaded` before reading on world entry. A save from before these records loads empty with one
  log line.

Ids are lowercase letters, digits, `.`, `_` and `-`, up to 64 characters.

## Definitions

Data a mod ships as JSON in its `defs` folder, one kind per file:

```json
{ "kind": "author.mymod.recipe", "schema": 1, "definitions": [ { "id": "stew", "nameKey": "recipe.stew" } ] }
```

Register the kind with a parser, then read definitions by `DefId` ("mod:name") or all of them:

```csharp
Definitions.TryRegisterKind<Recipe>("author.mymod.recipe", 1, (DefId id, JsonElement json, out Recipe value, out string error) =>
{
    value = json.Deserialize<Recipe>();
    error = value == null ? "empty" : null;
    return value != null;
});
```

Text in a definition is a localization key. A file or definition that doesn't load is listed with its file and reason
in Mods > Diagnostics (Sons runtime, Sons Gameplay) and skipped; the rest load. Comments and trailing commas are
allowed. `gameplay.defs reload` reads the files again during development.

The files are read on a worker thread once the mod list is final, just after the Loader is ready, and each kind's
parser then runs on the game thread. A kind with many or large definitions can parse on the worker too, if its parser
only reads its JSON and touches no game or Unity object and no shared state:
`TryRegisterKind(kind, schema, parse, networked, parseOnWorker: true)`. Hand tracks do this; parsing them took 185 ms on
the game thread.

Kinds marked `networked` are checked when a Modstoke player joins. Each side digests every mod's networked definitions
separately, as compact JSON so spacing and comments don't count; where a mod both sides run differs, the server keeps that mod's replicated state and requests from the
player and both sides log which mod it is with both versions. The player stays in the world: the server goes on keeping
what it sees of them, as for a player without the mod. A mod can show the reason with `NetState.TryGetRefusal(modId, out
refusal)`. Vanilla players are never checked.

## World rules

Anything that changes play for other players is a world rule; per-player preferences stay in Options. `WorldRules`
holds the game's own custom-game rules (as `game.<id>`, stored and replicated by the game) and the rules mods register.

```csharp
WorldRules.TryRegister(new RuleDef("mymod.hunger", "author.mymod", "rules.hunger.name", "rules.hunger.about",
    RuleKind.Choice, new[] { "off", "normal", "harsh" },
    new Dictionary<Preset, string> { [Preset.Vanilla] = "off", [Preset.Standard] = "normal", [Preset.Hardcore] = "harsh" },
    RuleChange.LiveAdminOnly, Advertise: true));

if (WorldRules.Get("mymod.hunger") == "off") return;
```

- `Module` is the mod's id; `NameKey`, `AboutKey` and `ChoiceKeys` are keys in its own text. Without `ChoiceKeys`
  values show as `rules.choice.<value>` (off, on, low, normal, high are built in).
- `When` is `CreationOnly` (chosen when the world is created), `Live` (the host may change it in play) or
  `LiveAdminOnly` (the host and players with the Admin or Owner role may). A refusal says why.
- Presets run Vanilla, Story, Standard, Hard, Hardcore. Applying one sets every mod rule to its value there; changing a
  rule afterwards makes the world Custom. A new world starts on the preset its game mode suggests (Peaceful: Story,
  Normal: Standard, Hard and Hard Survival: Hard, Creative: Standard, with the gate holding everything). Hardcore is
  only ever chosen. A world made before these rules stays Vanilla until the host picks a preset.
- Changing the game mode on the custom game page never touches mod rules.
- `Get` works everywhere: the saved value on the authority, the replicated value on a client, and the value being
  chosen on the custom game page.
- Live changes are logged and shown as a toast to every Modstoke player.

Players reach rules in two places: a Modstoke tab on the custom game page, and Pause > Rules in play, where the host and
admins change what they may and everyone else reads them. A dedicated server takes `rules.preset` and `rules.<id>`
from the Loader settings file (`UserData/openacai-loader.settings.cfg`) at each world load:

```
rules.preset = Hard
rules.mymod.hunger = harsh
```

A dedicated server also publishes its preset (Custom once a rule moved) as `ms_rules` in its Steam rules, refreshed
each minute, and the Modstoke server list shows it on the selected server's address line ("Rules: Hardcore").

## Replicated state and intents

`NetState.Register<T>(modId, key, scope, codec)` gives a value the authority sets and Modstoke players receive.
`World` keys go to everyone, `Owner` keys only to their player. Register the same keys on every side.

```csharp
var view = NetState.Register("author.mymod", "camp", NetScope.Owner, NetCodecs.Json<CampView>());
view.TrySet(player, current);                  // authority
view.Changed += shown => Refresh(shown);       // client
```

- A client announces its mods when it joins; a key reaches only clients that announced its mod. Vanilla players and
  players without the mod receive nothing, and a Modstoke player on a vanilla server sends nothing beyond the Loader's
  own handshake.
- Values are versioned, resent until the client acknowledges them, and split into parts when larger than one packet.
  Keep them small: a join should stay within 16 KB, and one value can't exceed 32 KB.

`NetIntents.Handle` registers a request and the authority's handler; `TrySend` sends one. The handler sees the sender,
checks what it needs (alive, in range, role) and answers `Accept()` or `Reject(reason)`. In single player and for a
listen host's own requests the handler runs at once. Each player gets 4 requests a second (bursts of 8). A server
makes every registered request's decoding and its handler's code ready in its first tick, while nobody is on yet, so
a player's first request doesn't pay for them.

## Codex

`Codex` keeps each player's codex: entries mods define, unlocked from what that player saw. Entries are definitions of
kind `codex.entry` in a mod's `defs` folder, with text by key in the mod's own language files:

```json
{ "kind": "codex.entry", "schema": 1, "definitions": [
  { "id": "heavy", "section": "creatures", "order": 20, "name": "entry.heavy.name",
    "notes": [ { "at": 1, "text": "entry.heavy.1" }, { "at": 5, "text": "entry.heavy.5" } ],
    "actors": [ 30 ] } ] }
```

- An entry unlocks from evidence only: `items` (item ids) picked up, crafted, eaten, printed, worn or lifted, or already
  crafted, eaten or looked over in the save; `actors` (the game's actor type ids) hurt, with every kill counted; `places`
  (GPS point of interest link names) marked on the GPS; `flags` (the game's named story values) above zero. A trap's
  catch only counts toward a creature already found, since the player may never have seen it.
- `notes` deepen with the count: the first is readable once the entry is found, the next at its `at` count (kills for a
  creature, times held, made or eaten for an item), from 1 to 255.
- Entering a world reads the save through once, quietly and a few dozen reads a tick, so an older save fills in what the
  player already crafted, ate, looked over or found. After that a few locked entries are checked at a time, which is how
  a first look or a new GPS place shows, since the game raises no event naming them.
- The authority keeps every player's entries in the world save (the `modstoke.journal` share) and sends each joined
  Modstoke player theirs at most once a second. A joined player's own crafting, eating and first looks reach the server
  as claims, with how many more times it saw an entry up to its last note; they unlock and deepen codex entries and
  nothing else, and creatures unlock only from fights the server saw. A joined player's first claim, empty if need be,
  says its codex is listening: the server answers with its view, and keeps records only for such players, so vanilla
  visitors take no room in the save. Players and servers without codex entries send nothing, and vanilla players never
  receive anything. Players unseen for 60 game days are summarized when the share runs over budget.
- The codex grants nothing, so it notes what was seen in any mode, creative included.

```csharp
Codex.Unlocked += found =>
{
    if (found.Player == local && !found.Quiet) Hud.Toast(new ToastSpec(text.Get("found", ("name", Name(found.Entry)))));
};
if (Codex.TryGetMark(new DefId("modstoke.journal", "heavy"), out var mark)) Show(mark.Count, mark.FirstHours);
```

- `Unlocked` fires on the authority for every player and elsewhere for this machine's player, for a new entry
  (`IsNew`) and for each note reached. `Quiet` marks entries read from the save or a join's first sync.
- `TryGetMark(entry)` reads this machine's player on any side; `TryGetMark(player, entry)` reads anyone's on the
  authority. On a joined player `AtLeast` says the count is a floor: counts are sent only up to the entry's last note.
- `TryUnlock(player, entry, trust)` unlocks an entry from a mod's own evidence on the authority. Never grant a reward
  from an unlock: a joined player's claim can unlock entries too.
- An entry with `"granted": true` needs no items, actors, places or flags: only its own mod unlocks it, on the
  authority. `TryNote(player, entry, count, trust)` raises that player's count on an entry to at least `count`, finding
  the entry if need be, for notes that follow something the mod itself keeps (Wilds: the stage a family has reached).
  A grant with `Trust.ServerAuthored` starts a codex record for a player who has none.

## Objectives and hints

`Objectives` keeps the story as threads the world shares, short orientation tasks per player, and the player's own note,
with one objective tracked on the HUD and the watch. Objectives are definitions of kind `objective` (networked, so a
mismatch withholds the defining mod's state), with text by key in the mod's language files:

```json
{ "kind": "objective", "schema": 1, "definitions": [
  { "id": "orient.wheel", "kind": "orientation", "scope": "player", "order": 40, "title": "objective.wheel.title",
    "about": "objective.wheel.about", "requires": "modstoke.companions",
    "steps": [ { "id": "use", "text": "objective.wheel.step", "lead": "objective.wheel.lead",
                 "done": { "custom": "companions.wheel" } } ] } ] }
```

- `kind` is `story` (World scope by default) or `orientation` (Player scope); `requires` hides an objective unless that
  mod is loaded (a dedicated server keeps it, for its players' own mods); `"enabled": false` ships one switched off.
- `opens` is a condition, `after` names an objective that must be done first; without either an objective opens as
  soon as the world is read. The Loader raises `world.new` (a first-day world with no GPS place found) or `world.old`
  once per world, so a thread can open on a new game and finish quietly on an older save.
- Conditions: `event` (a `GameplayEventKind` name) with optional `key`, `item`, `actor` and `count`; `custom` (a Custom
  event's key); `flag` (a named story value above zero); `objective` (another objective done, so a thread can open on
  its prerequisite or on its own story value); `place` (a GPS link name, readable for the authority's own
  player); `codex` (`mod:entry`); `near` `[x, z, radius]`, checked at 2 Hz; `all`, `any` and `not`; and `trust`, the
  lowest evidence taken (`claim`, `local`, `observed`, `authored`). Conditions compile to subscriptions by event kind and
  key, item or actor, so an event costs only the steps it can count for. A state test seen true stays counted.
- A step can point somewhere for Markers: `"area": [x, z]`, the centre of its `near`, or `"area": "mark"`, where an
  earlier step with `"mark": true` saw its evidence (Shelter points back to the camp). `variants` give a finished last
  step a different text by the first story value set, as how the story ended.
- Story progress is one world document and orientation one record per player, in the Journal's share of the save. A
  world read for the first time fills in from story values, the save's GPS places and codex marks, quietly; a finished
  thread loads as done with nothing announced. Evidence from a player held by the gate (creative, down, loading, a
  cutscene) counts for nothing; story values are read whatever the gate.
- A joined player's Custom events (device use) and GPS places reach the server as claims; they advance story and
  orientation steps, which grant nothing. Its Journal says hello once connected, which is when the server keeps a record
  for it, so vanilla visitors take no room. Views go out on change, at most once a second.

```csharp
var views = new List<ObjectiveView>();
Objectives.Changed += change => { if (!change.Quiet) Objectives.CopyVisible(views); };
if (Objectives.TryGetTracked(out var tracked) && tracked.Area is { } area) PointAt(area);
Objectives.TryTrack(new DefId("modstoke.journal", "signals"));
GameplayEvents.Publish(new GameplayEvent { Kind = GameplayEventKind.Custom, Key = "companions.wheel" });
```

- `CopyVisible` and `TryGetTracked` read this machine's player on any side and allocate nothing given a list. A view's
  `Area` is set only while Guidance is Markers; `Count`/`Needed` describe a counted step.
- `TryGetView(id, out view)` builds the one view a `Changed` listener needs, false while that objective is hidden. A
  world's first read raises every objective in turn, so a listener that copies them all on each raise does that work
  once per objective.
- A new game's story, opened by that first read, is told (raised without `Quiet`) at the tick after it, in a frame of
  its own.
- `TryTrack` is a request on a client, checked against what the player can see and kept in their record, so tracking
  survives saves and reconnects. `SetPersonal` sets the player's own note (the Field Devices watch feeds its Mission note).
- `TryAdvance(player, id, stepId, trust)` finishes a step on the authority and is logged.
- World rules: `gameplay.guidance` (Off, Leads, Markers: no tracker, objective toasts or banners when Off) and
  `gameplay.hints` (Off, Essentials, Helpful, All); Vanilla sets both Off.

`Hints` names the right key once, then keeps the hint in the Journal's Field manual. Hints are definitions of kind
`hint`: `{ "id": "wheel", "text": "hint.wheel", "level": "essentials", "keybind": "modstoke.companions.wheel",
"shows": 2, "cooldown": 10, "when": { "event": "Custom", "key": "x" } }`.

- `Hints.Request(id)` queues one; it shows when the level allows it (the lower of `Hints.PlayerLevel` and the hint
  rule), the game's Tutorials option is on, it has showings left and its `cooldown` (real minutes) has passed, no hint
  showed in the last 90 seconds, no fight touched the player in the last 5, and the player is simply in the world.
  `when` requests it on one event of the player's own. It shows as a toast naming `keybind`'s key, or its button after
  pad input. What was shown is written to the Loader's preferences only at the game's save and at quit.
- `Hud.Banner(new BannerSpec(title, line))` puts a milestone banner at the top centre for 2.4 s with the forward sound,
  waiting out fights, menus and dialogs, at most four waiting; `Hud.ReduceMotion` drops its jolt.
- Pages: `PageItem.Secondary = new PageAction(label, run)` gives a row a second action on Y or T, named in the prompts.
- Console: `gameplay.objectives [steamId] | track <mod:id|none> | advance <mod:id> <step> [steamId] | forge`,
  `gameplay.hints [reset | show <mod:id>]`, `gameplay.flags get|set <name> [value]` (a test-save tool: authority,
  desktop or server console, logged), `gameplay.hud banner <text>` and `gameplay.hud toast <text>`.

## Modifiers, effects and the body

`PlayerModifiers` is the one way to change the local player's ratings, regen and wetness; mods never write those game
fields themselves. A rating channel (`ThermalRating`, `WaterResistRating`, `ComfortRating`, `StealthRating`,
`ExternalWetness`) is (base + adds) x multipliers; a multiplier channel (`RestRegen`, `StaminaRegen`, `HealthRegen`,
`SwingStaminaCost`, `WalkSpeed`, `RunSpeed`, `SwimSpeed`, `MeleeDamage`, `StaminaCap`, `AimSway`) is base x (1 + adds) x
multipliers.

```csharp
var warm = PlayerModifiers.Add(ModChannel.ThermalRating, ModOp.Add, 0.2f, "author.mymod.fire");   // dispose to remove
var layers = PlayerModifiers.ProvideBase(ModChannel.ThermalRating, () => layered, 100, "author.mymod");
```

- The base is the game's own value: clothing, armour, food and a save's equip replay all keep landing in the field, and
  the broker keeps them as the base rather than stacking on top. When the last modifier goes, the field holds the game's
  own value again: exactly when the game changed nothing meanwhile, else within one float step. `ProvideBase` replaces
  that base (the highest priority wins); Survival provides its layered clothing this way. A base that throws is dropped.
- Written fields: the four ratings, `_externalWetnessLevel`, `_staminaRecoverRate`, and the rest multiplier in both the
  awake and asleep sets (composed with the game's own sleep comfort). `HealthRegen` scales the game's survival setting
  `HealthRegenPerSecond`, the rate health returns towards its target, and puts the game's value back when the last
  modifier goes (unless the game set a new one meanwhile). `MeleeDamage` belongs to `CombatMath`. `TryReadApplied` reads any channel as composed now.
- The speed channels write nothing: they scale the velocity the controller asks for each physics step
  (`FirstPersonCharacter.GetTargetVelocity`), after the game chose walk, run, crouch or swim speed and after its own
  slows, so those compose with ours. `WalkSpeed` covers crouching; `SwimSpeed` scales every axis, the land channels only
  the ground plane, so a fall is never slowed. `SwingStaminaCost` scales each swing's stamina cost.
- `StaminaCap` scales the ceiling stamina refills to. The game works that ceiling out each frame from hydration, fullness
  and rest (its vitality) inside `PlayerStats.Update`, so the channel scales the value as the game stores it
  (`Vitals.SetVitality`), for this machine's player only; every store is computed fresh, so it never compounds. It
  lowers the ceiling only, never raises it past the game's.
- `AimSway` has no game field: whoever draws the aimed weapon's sway reads it with `PlayerModifiers.Current(channel)`,
  which composes any channel as it stands now (Modstoke Combat multiplies its sway by it).
- `PlayerModifiers.Refuse(PlayerAct.Sprint | PlayerAct.Jump, source)` keeps the player from running (the run input is let
  go each frame, so no running stamina is spent and the run animation never starts) or jumping, until the handle is
  disposed. `Refused` is raised on the game thread when the player tries anyway, at most once a second per act, with the
  newest refusal's source, so the mod that refused can say why. `gameplay.modifiers` lists refusals and what they stopped.
- Applying runs on the player's own machine, as the game's vitals do, so it is client-trusted.

`Effects` are timed modifiers the authority gives players. A mod defines them in `defs` (kind `gameplay.effect`: a name
key, game minutes, `refresh`, `stack` or `keep`, whether the HUD shows it, and channels with `add` or `mul`), and the
authority applies them:

```csharp
Effects.TryApply(player, new DefId("author.mymod", "warmed"), new EffectSource("author.mymod"), out var handle);
var thermal = Effects.Evaluate(player, ModChannel.ThermalRating, layered);   // the server's view, for audits and bounds
```

- Effects are saved in the world (their own `modstoke.effects` share), end on the world's clock (sleep included) and reach
  only their own player, who applies them through `PlayerModifiers`. Vanilla players receive nothing. Shown effects stand
  as badges on the vitals dial with the time they have left. Melee effects reach hits through `CombatMath`.

`Stats` reads this machine's player in one place: the game's own numbers (health, the bars, `body.temperature`,
`body.wetness`, cold and freeze thresholds, ratings) and numbers mods provide with `Stats.Provide(id, read)`. A mod's
value takes over the game's for the same id; `TryReadGame` always reads the game's. Survival provides `body.temperature`,
`body.wetness`, `body.trend`, `body.windChill`, `body.cold` (0, 1, 2), `body.wet`, `body.warming`, `body.fahrenheit` and,
with injuries on, `body.bleeding` (health lost a minute); the Field Devices watch reads them from here.

`PlayerHealth.Take(amount)` takes health from this machine's player over time, as bleeding or poison would: health and the
target the game regenerates towards fall together, and at zero the game's own death check runs, so being downed, the
death screen and god mode behave as for the game's own starvation damage. No hit reaction plays. It returns what it
took, and nothing in god mode, after death or with no player. Call it on the player's own machine, where the game keeps
its vitals; the server decides what is owed and tells that machine. The strict server life path
(`PlayerLifeAuthority`) doesn't see this damage yet.

`PlayerVitals` reads and changes the game's own hunger, thirst, energy and sickness on this machine's player:
`Get(Vital.Fullness)`, `Max(...)` and `Change(Vital.Sickness, 8f)`, which returns the change made. Values stay within
the game's bounds, so its hunger and thirst damage, its sickness cap on maximum health and its warnings follow. Losses
and new sickness are refused in god mode and after death; gains and cures are not. Survival's illness uses it for
nausea, vomiting and fever. `PlayerVitals.TrySleep()` starts the game's own sleep where the player stands, as a bed or a
shelter does (fade, time jump, what sleep restores, and `Slept` on waking); false when the game allows none now, too soon
after the last or with an enemy close.

The game's body temperature is its own scale (a start of 21, cold at 0, freezing at -10), which reads like a feels-like
temperature, not a body. Show players `body.core`: the same body as a core temperature in °C (37 at the start, 35 at the
cold line, 32 at the freeze line), following whatever answers for `body.temperature`; `Stats.CoreOf` converts any value.
Keep the game's scale for the console and logs.

Modstoke Survival's body heat counts water under a diver rule: while the player is in water of a known temperature
(`Diving.TryReadWaterTemperature`), the body moves on the game's scale towards 28.5 below the water when unclothed and
soaked, at 0.22 an hour (the water chill scales with the world's cold rule and the diver level's cold). Wet clothing
keeps a third of its warmth in water, swimming doesn't warm, and each millimetre of neoprene adds 1.2 and slows the
cooling by a quarter. In water the body counts real time, as the breath and the limbs do (150 real seconds to the hour),
so the night's faster clock or a long day doesn't change how long a swimmer lasts: the freeze line comes about when the
limbs give out, 13 real minutes into a winter lake, 16 into the winter sea and 22 into the summer sea (the cold line at
about half that), and never in water over 18.5 °C; a 3 mm suit about doubles those. That is quicker than life, so the
danger shows within a swim. The diver's Real level (`coreRate` 0.35) gives the real times instead: the freeze line,
about 31 °C in the core, 38 minutes into a winter lake, 45 into the winter sea and an hour into the summer sea
unclothed, about a fifth longer in ordinary clothes, and 1.5 to 3 hours in a 3 mm suit. Those follow the survival charts
derived from Hayward, Eckerson and Collis (1975), as the US Coast Guard and Cold Water Safety give them: 30 to 60
minutes to exhaustion or unconsciousness in 4.5-10 °C water and 1 to 2 hours in 10-15.5 °C, with the 1-10-1 rule's
"about an hour" and Golden and Tipton's order of cold shock, swim failure, then hypothermia (*Essentials of Sea
Survival*, 2002). Survival and Real numb the limbs at the same minutes; Story's half cold numbs them half as fast and
keeps the core warmer. The Body page shows Water in place of Air while it counts; without a diver rule the water counts
as air, as before.

`ThermalProviders` owns the thermal inputs to the game's `PlayerStats.Update` and `Vitals.Update`. A mod that knows the
air better than the game registers a climate; the first that answers each frame, by priority, counts:

```csharp
ThermalProviders.Register("author.mymod.hut", 50, (out ThermalClimate climate) =>
{
    climate = new ThermalClimate { Interior = true, AirTemperature = 18f, WindExposure = 0f };
    return InHut();
});
```

- `Interior` counts as one of the game's warm rooms, `AirTemperature` replaces the game's heat sources, `WindExposure`
  scales wind chill for body models, and `Sealed` gives the climate the body outright. Everything is put back after each
  update, so the game's own rooms and heat volumes keep their state. The Spacecraft cabin is a sealed provider.
- One body model at a time may hold the game's body temperature and wetness with `TryOwnBody`: the game's update starts
  from its values each frame, so the game's cold flags, frost and shiver follow. Letting go never jumps.
- `HooksReady` says the game's update is hooked (always on a dedicated server, which has no local player);
  `HooksUnavailable` that it can't be in this run. A provider that needs its climate applied waits for the first and
  stops on the second.

`ServerPlayerEnvironment` samples a player's surroundings on the authority without their machine: ambient air with the
game's elevation and indoor rules, heat sources, wind, rain reaching them, snow, water and its depth where they stand
(a joined player wading counts from 0.05 m, as the game replicates only swimming), rooms of their base (through the
base's own room database, in the order the game's warmth probe looks), caves, and for the local player a thermal
provider's climate. `TryCopyWorn` gives the clothing and armour item ids they wear.

A joined player's climate comes only from what the server itself simulates: a mod registers
`ServerPlayerEnvironment.RegisterClimate(id, priority, (PlayerKey player, out ThermalClimate climate) => ...)` and answers
from its own state. The Spacecraft host does, from the suits, cabin and station it runs. A player's own report never
counts, so no one can claim a warm room on the island.

States stand on the game's vitals dial as badges: `HudStatus.Set(id, new StatusPlate(text, tone, order) { Glyph = ... })`
shows one while a state lasts, `Clear` takes it off. Badges sit on the dial's own icon circle after the game's icons, at
their size, with a `StatusGlyph` the Loader draws and a ring in the tone (Quiet, Good, Warning, Urgent); `Meter` fills the
ring part of the way for a time or amount left, and `Place = StatusPlace.Stealth` takes the game's stealth slot while its
own eye is hidden. Field shows the text for a few seconds after a change, Full always; Immersive leaves the states to the
watch. The HUD profile is the player's choice under Options > Gameplay > HUD.

## Water

`PlayerWater` reads the water around a player: whether he is in it, whether his head is under, how deep the waterline
point (the game's own, at the mouth) is under the surface, how far the bottom is below it, the surface height and
where it came from, and the kind of water:

```csharp
if (PlayerWater.TryReadLocal(out var water) && water.HeadUnder && water.Body == WaterBody.Ocean) { ... }
PlayerWater.Changed += (player, reading) => { ... };     // in or out of water, head under or out, body
var there = PlayerWater.At(new System.Numerics.Vector3(-984, 84, 839));   // any point, for tools and NPCs
```

- The local reading is taken once a frame from the game's own water sensor and its depth query, so it agrees with what
  the game does. `TryRead(player, ...)` on the authority reads a joined player twice a second from his replicated
  swimming, head and cave state and the server's copy of his waterline. A cave his game reports is taken only below the
  island's ground, since the game leaves the sea out in caves.
- The sea's surface comes from Crest where Crest answers a point read, else the game's sea level, 14
  (`PlayerWater.SeaLevel`). In this build Crest answers collision queries by displacement only, so the sea reads as
  14 and a wave's height is not in it. Lakes and rivers read their own volume's surface (Lake H at about 86.9).
- `Body` is Ocean, Lake, River, Cave or Lava from the water volume's name and the player's cave area; Unknown is a
  volume of a kind the Loader doesn't know.
- The game sees no sea below y -26.1 (its ocean trigger runs from -26.05 to 13.95), so a point deeper than that reads
  dry, for the game and here. A floor collider lies at y -14 under the sea past the island's terrain, out to and beyond
  the world's edge: a swimmer stands on it there.

`Breathing` replaces the game's lungs only when asked. With the world's rule `water.breathing` at `vanilla` (the
Vanilla preset's value) and no multiplier, the game's own air drain runs untouched: 20 air in full lungs, one a second
under water, full lungs the moment the head is out, and death at once when they are empty. `struggle` gives a few
seconds of fighting for air at empty lungs that cost health, and surfacing in time ends it. `story`, `survival` and
`real` give the player a diver's body (`Diving`, below); Story's preset is `story`, Standard and Hard are `survival`,
Hardcore is `real`. A world saved before the diver rule existed keeps `vanilla` until its owner changes it:

```csharp
using var cold = Breathing.MultiplyDrain("author.mymod:cold", (in WaterReading water) => water.Body == WaterBody.Cave ? 1.5f : 1f);
Breathing.PhaseChanged += (previous, phase) => { if (phase == BreathPhase.Struggling) ShowPanic(); };
if (Breathing.TryReadLocal(out var breath)) Show(breath.Air / breath.Capacity);
Breathing.TryRescue("author.mymod:buddy-regulator");     // ends a struggle with a breath of RescueAir
```

- The struggle's numbers are a `water.breathing` definition (schema 1, networked): `lungSeconds` (0 keeps the game's 20
  and its custom-game lung setting), `refillHalfLife` (0 fills at once), `tankUse` (2.5, the game's two minutes a tank),
  `canisterRefill` (300), `struggleSeconds`, `struggleDamage`, `rescueAir` (0.25) and `priority`. The highest priority
  among the mods' definitions applies while the rule is `struggle`; with none, `BreathingProfile.Struggle` (8 s at 5
  health a second). The rebreather keeps the lungs full as in the game, at the profile's tank rates.
- A drain multiplier is asked once a frame while the head is under and turns the model on under either rule. All of
  them multiply; one that throws is dropped and logged.
- The model steps this machine's player, and drowning ends in the game's own death (`Drowning`), which the game's
  no-survival cheat skips as it does in the game.

Under the struggle rule a server keeps its own breathing clock for each joined player, at ten steps a second:

- The head is under when the player's game says so, or when the server sees his waterline point under the surface on
  two samples running: 0.2 m under a lake's or river's surface, 1 m under the sea's flat level, whose waves the server
  can't read. A game that says its head is out gains nothing while the server sees it 1 m under. A swimmer floating at
  the surface dipped at most 0.22 m under that level on the rig in calm weather; storm waves are not measured yet.
- The clock runs the lungs, the rebreather's tank (when the game's replicated equipment holds one) and the struggle
  with the profile's numbers and the drain multipliers, and gives the verdict when the struggle runs out.
- Each Modstoke player gets his clock (an Owner value, `modstoke/water.breath`) on every change and each second while
  under water. His model keeps stepping the lungs for smoothness and takes the clock's air where they differ by more
  than 1.5, starts and ends the struggle with it, and puts the server's tank in his rebreather. His own struggle's end
  waits for the verdict, five seconds at most, and the verdict is the game's drowning death. The server can't see his
  menus, so they don't stop his lungs as they do in single player.
- He answers with a receipt once a second while under water or short of breath: the revision applied and his own air,
  tank and life. Prevention first: a receipt that claims more air under water than the clock allows is corrected at
  once, and a tank raised under water is refused. The first correction per player is logged in full, then a summary at
  most once a minute, and none counts toward a strike. A tank rises only above water, as a canister the server can't
  see, at the profile's refill rate; the first report may only lower the full tank the server assumed.
- A verdict that brings no death within 5 s is sent again, twice; then it is logged and the clock goes on from empty
  lungs. Dead or down, the clock holds for 30 s at most between two surfacings the server sees, so a game that only
  claims it gains no air. The first receipt after a death isn't checked: the game revives with full lungs where the
  server may still see the water. Leaving and joining again keeps the server's tank, and a rule switched off and on keeps
  the revisions rising, so a game holding the last clock's isn't refused.
- A creative world sets the game's no-survival cheat, and then the game drowns no one, Modstoke or vanilla; the receipt
  says so and the server takes the verdict as applied.
- A vanilla player (or a Loader from before the clock) never answers. His game keeps the instant death, and the server
  only times him with the game's own numbers: still seen under 5 s after his lungs and tank would have run out, he is
  logged once a dive as evidence.
- `Breathing.TryRead(player, out state)` reads a joined player's clock on the authority, with `Tank`. `water.status`
  on the server prints a line per player: following, offered or vanilla, phase, air, tank, head under, revisions and
  corrections.
- `Breathing.Blocked` is raised for the requests an honest game never sends: a rescue of oneself or from over
  9 m, and a receipt for a revision never sent. It is the only breathing report an anti-cheat may count as a
  strike.

```csharp
using var lifeguard = Breathing.JudgeDrowning("author.mymod:lifeguard",
    (in DrowningCase d) => d.Water.Body == WaterBody.Lake ? DrowningVerdict.Spare : DrowningVerdict.Drown);
Breathing.Blocked += block => Strike(block.Player, block.What, block.Detail);
```

Drowning rules judge every struggle that runs out on the authority, joined players' and the host's own; any `Spare`
ends it with a breath of `RescueAir`. A player in reach of a struggling one (3 m by the server's copies, 4.5 with the
slack for their lag) pulls him up for a breath with the rescue keybind, the game's own Interact (E, or South on a
controller), named in a toast as he comes in reach. The server checks both players and the distance; on a joined
player's machine `TryRescue` lasts only until the server's next clock. `water.rescue <steam id> [metres]` on the server's
console does the same as a rescuer that far above the player (2 m by default).

### The diver

`Diving` is the body under the `story`, `survival` and `real` rules: the urge to breathe, the oxygen behind it, cold
water and the ears. The numbers are real ones for an untrained diver in the cold water of northwest Vancouver Island:

| | Story | Survival | Real |
|---|---|---|---|
| Urge full at rest | 90 s | 60 s | 55 s |
| Oxygen at rest | 120 s | 90 s | 150 s, to a blackout in the brain |
| Swimming flat out | x1.5 | x2 | x2.5 |
| Urge halves after surfacing | 1.5 s | 5 s | 8 s |
| Ears | clear themselves | lock at 3 m, hurt past 3.5, burst at 6 | lock at 1.5 m, hurt past 2, burst at 3.5 |
| Cold | half | full | full |
| Core cooling with Survival | Survival's pace | Survival's pace | the charts' times |

```csharp
if (Diving.TryReadLocal(out var body) && body.Squeeze > 1f) Hint();
Diving.Equalize();                                   // what the keybind does; returns an EqualizeResult
var celsius = Diving.WaterTemperature(water);        // the water at a reading, by season, depth and kind
```

- The urge is the carbon dioxide and is what the player sees: the game's air ring and its low-air warning show it, and
  contractions start as it passes 0.6. The oxygen is hidden until it runs low: the view greys, narrows and darkens and a
  heartbeat comes through the pad. Under Story and Survival the struggle starts when the oxygen is gone. Under Real the
  oxygen is a partial pressure: depth raises it 10 % a metre, the brain follows it 6 s late, and a diver who stayed down
  too long blacks out on the way up, at about 0.04 bar. A blackout is the struggle with the swimming gone: the diver
  drifts up above 10 m and sinks below, and surfacing or a rescue ends it with a few seconds of coming to.
- Surfacing doesn't fill the lungs at once: the urge halves every half-life (the ring refills over that time), the game
  gasps once and the diver keeps breathing hard while it fades.
- Water temperatures: the sea is Kains Island's seasonal surface mean (9.3 °C spring, 13.2 summer, 11.6 fall, 8.1
  winter), cooling below 5 m towards 8.5 by 30 m; lakes are Great Central Lake's (7.9, 19, 13.3, 4.5) over 4 °C deep
  water and 0.5 °C colder for each 100 m above 82 m; creeks 6, 10, 8 and 3; caves 8. The season is the game's own.
- Cold shock peaks on entering water under 25 °C and passes over about a minute; while it lasts the urge runs up to five
  times faster. The limbs numb over 280 / (26 - °C) minutes (about 20 at 12 °C, 13 at 4 °C), and numb limbs swim up
  to the level's `swimLoss` slower and can't sprint. Out of water they warm again over a few minutes.
- The ears squeeze by the metres descended since they last cleared and vent on the way up. They hurt from 0.8 m, clear
  only up to the lock (less while descending fast), take damage past the damage line and burst past the rupture line or
  after enough damage: health is lost, the view spins for a few seconds, and the drum heals over the level's game days.
- **Equalize** is a Loader keybind, `modstoke.water.equalize`: N, and the left bumper on a controller (the game's
  swimming uses neither bumper). It is registered, and rebindable under Mods, from the first time a level with ears is
  on in a world. `water.diver equalize` on the console does the same.
- **Wetsuits**: a mod's items count as neoprene with a `water.suit` definition (`items`, `millimetres` 0 to 15). The
  thickest worn piece counts; it softens the shock, slows the limbs' cooling (less as depth squeezes it, half by 15 m)
  and, with Survival, keeps the core warm. Survival's `survival.itemTraits` entry gives the same items their insulation.
- **Masks and fins**: a mod's items become dive gear with `water.mask` (`items`) and `water.fins` (`items`, `swim` 1 to
  2, `walk` 0.1 to 1) definitions. `Diving.TryWear(item, on)` puts on or takes off a carried piece (what an inventory
  click does): one mask, one pair of fins and one suit at a time, and a piece no longer carried comes off. `LocalGear`,
  `TryReadGear(player, out gear)` and `GearChanged` read it. The authority keeps each player's gear in the world save
  and lists it with the entity the others see (`WornGear`, a World value `modstoke/water.gear`), so their games can
  draw it. Fins multiply the swim speed by `swim` (in `PlayerSwim.Allowed` too) and slow walking and running to `walk`,
  with no sprint or jump on land; the body works as it would at the speed over `swim`, since fins cut the cost of
  swimming by about 40 % at the same speed (Zamparo et al. 2002, J Exp Biol 205:2665). Without a mask the eye can't
  focus in water: Modstoke Sea blurs the view while any mask is defined (`HasMasks`) and none is worn, and draws the
  frame from `SetMaskFrame(item, texture, fieldOfView, aspect)`: the frame in the eye's angles, drawn for that vertical
  view and shape (70 degrees at 16:9 without them), which Sea scales to the camera. A suit can't be put on or taken off
  in the water. A mask put on with the head under water goes on flooded (`MaskFlooded`): the view stays blurred until
  `TryClearMask()`, or the nose keybind held 0.6 s, blows it clear through the nose, which takes the mask's water at the
  depth's pressure off the lungs (a joined diver's on the server's clock, intent `water.mask.clear`); out of the water it
  drains in a second. Worn gear counts as clothing for the server's warmth and the suit's neoprene. `water.diver` on the
  console shows the gear.
- **Tuning**: a `water.diver` definition (schema 1) with `level` and any of `holdSeconds`, `urgeSeconds`, `effort`,
  `recoveryHalfLife`, `blackout`, `cold`, `swimLoss`, `coreRate`, `ears`, `autoEqualize`, `earLock`, `earDamage`, `earRupture`,
  `ruptureDamage`, `healDays`, `struggleSeconds`, `struggleDamage`, `rescueAir` and `priority` replaces that level's
  numbers; the highest priority wins.
- **Without Modstoke Survival** the cold is the shock and the numb limbs only: the body's core cooling is an hour-scale
  effect that belongs to a body model, and the game's own warmth would read the water as air. With Survival on, its body
  heat takes the water's temperature while the player is in it (`Diving.TryReadWaterTemperature`).
- **Joined players**: the server's breathing clock steps the same body for each following player from the server's view
  of his depth, speed, water and suit, and sends it with the lungs. His machine keeps the server's oxygen, cold and ear
  damage, takes the urge where it differs past the slack, and takes health for a burst drum when the server's count
  rises. An equalize is an intent (`water.equalize`) the server checks against its own squeeze with 1 m of slack. A
  vanilla player keeps the game's own lungs.
- The body speaks through the view (one HDRP volume: vignette, saturation, exposure, chromatic aberration and lens
  distortion, off when nothing shows), the pad (heartbeat, contractions, shivers, squeeze, the pop of a clear), the
  game's own gasp and breath sounds, small camera shakes (none with Reduce motion) and two badges: Ears and Cold water or
  Numb limbs.
- `water.diver` on the console: `status`, `equalize`, `trace on|off` (a line a second to the log), `water <°C>|auto`,
  `season spring|summer|fall|winter|auto` and `set urge|oxygen|chill|hurt <value>` for tests.

`PlayerSwim.Override(source, tuning)` tunes this machine's player's swimming until the handle is disposed; the newest
override wins. `SwimTuning` holds the swim speed (the game's 3 m/s), the sprint speed off the bottom (left unset it
stays the game's, the swim speed x 1.2), the fastest dive or climb (6.5), and three the game doesn't have: buoyancy in m/s², drag (the share
of speed lost a second is 1 - e^-drag) and a depth limit for the head. The game's slows still scale the tuned speeds.

On a server the tuning in force there, from its mods' overrides and `water.tune` on its console, is the one every joined
Modstoke player swims with (a World value, `modstoke/water.swim`) and the one its movement checks may accept.
`PlayerSwim.Allowed(player)` gives it with the player's SwimSpeed effects from the server, and the host service
`PlayerSwim.LimitService` (`modstoke.water.swim-limit.v1`, a `Func<ulong, Tuple<float, float>>` from a Steam ID to the
fastest swim across and up or down) offers it to checks in other mods. A player's own overrides change only his own
swimming and never widen it.

`WaterActions.Allow(action, id, source)` lets something work in water that the game refuses, until the handle is
disposed: `PickUp` an item while swimming (the pickup's block-while-swimming flag), `Place` a structure recipe under
water (the recipe's block-placement-underwater flag, put back as shipped after) and `Hold` an item in hand while
swimming and diving. The game keeps only its lighter (413) and flashlight (471) in hand on the surface and puts both
hands away for a dive. Ids are the ones in hand: in single player an Armory weapon replaces its donor, so the
tactical axe in hand is 2010, not 379.

## Standing

`StandingProviders` shows what a mod keeps for each player, such as Kelvin's trust, on Character > Standing and anywhere
else that reads it. A provider reads a player's value on the authority; each Modstoke player is sent their own entries:

```csharp
StandingProviders.TryRegister(new StandingProvider("author.mymod:camp", "author.mymod", "standing.camp", 300,
    player => Trusted(player) is { } value ? new StandingReading(value, 0, 100, Band(value), StandingScope.Player) : null,
    Nudge: (player, delta, source) => TryNudgeOnce(player, delta, source)));
StandingProviders.MarkChanged(player);                                  // read at the next tick, sent if it changed
StandingProviders.TryNudge(player, "author.mymod:camp", 10, "author.othermod:gift");   // authority, logged
var entries = new List<StandingEntry>();
StandingProviders.CopyLocal(entries);                                   // this machine's player, any side
```

- The authority reads every provider for every player in the world once a second, and at the next tick for a player a
  provider marked changed. A player is sent their entries (an Owner value, at most 1 KB) only when one changed, so steady
  standings cost no traffic. Vanilla players are read but receive nothing.
- `Read` returns null when there is nothing to show; a throwing provider is left out until it registers again. A
  `SharedWorld` reading is one value everyone shares, such as Virginia's native sentiment, and the sheet says so.
- `Nudge` applies a source once; asking again with the same source is harmless. Progression's Contractor background
  nudges `modstoke.companions:kelvin` by 10 this way.
- Name and band keys are in the provider mod's text; `StandingProviders.Name(entry)` and `Band(entry)` read them, and a
  mod without text falls back to the Loader's `standing.<key>`.
- `gameplay.standing [steamId]` lists the providers and a player's readings as the authority reads them now; a client
  shows what the server sent.

Wave 4's perks added channels to `PlayerModifiers`: `TreeCutDamage` writes `_treeCutDamageMultiplier` like a rating (a
chop-boost item's own add stays the base), `SwingStaminaCost` scales the stamina `PlayerStats.OnSwingWeapon` charges, and
`LiftStrengthGain` scales the strength a lift gives, only inside `GainStrengthFromLiftingItem`. Both scale what the game
passes in, so the game still makes its one call. `CompanionQueueSlots` (additive, base 0) and `CompanionTrustLoss`
(multiplier, base 1) have no game field: the authority reads them with `Effects.Evaluate`. The concealment floor counts
the `StealthRating` a player's effects grant inside the game's camouflage clamp, so a stealth perk never reads as a
forged crouch.

## Item condition

`ItemCondition` keeps the condition and quality of the tools and weapons players carry: a share of new from 0 to 1, the
most mending can bring it back to, and a quality (Crude, Standard, Fine, Masterwork). Bands follow from the condition:
Sound down to half, Worn to a quarter, Damaged until nothing is left, then Broken. One mod keeps the ledger and decides
what wear and mending mean; Modstoke Workshop does.

```csharp
ItemCondition.TryOpen("author.mymod", () => conditionOn, out var problem);   // every side, at mod start
ItemCondition.TryTrack(356);                                                // items that carry condition
if (ItemCondition.TryRead(player, 356, out var state) && state.Band == ConditionBand.Damaged) ...   // authority
ItemCondition.TryWear(player, 356, 0.0025f, "wear", out var after);         // authority
ItemCondition.TryReadLocal(356, out var mine);                              // this machine's player, any side
```

- The game's items carry nothing a save could keep a value on, and a player carries one of each tool, so a record
  belongs to an account and an item id. Wherever a player's axe goes, its condition stays with the account: dropping it
  and picking it up, or storing it and taking it back, never resets it. Many identical items circulating would share
  records, so track unique tools only.
- On a server the record goes with the item to another account when the server sees it go: stored by one joined player
  and taken from that storage by another, or dropped by one and picked up from that drop by another. A storage move
  counts only when the server's own slot backs it. Places hold for one run of the world; after a restart a stored or
  dropped item's record stays its owner's. A listen host's own hands and anything the server can't see leave the
  record with the account.
- Records live in the world save under the keeping mod's id and budget. A joined player gets only their own, from the
  server, when they join and as they change (at most once a second, at once on a band change). On a client `IsKept`
  says whether the server keeps condition for it; `TryReadLocal` then reads the server's last word.
- While the predicate given to `TryOpen` says no, nothing is read, written or sent: no records, no views.
- `Changed` reports every change on the authority and the player's own on a client. `PlateText` gives the line under
  the inventory's item info for a tracked item, with a bar, the quality as pips and a band word on a chip; null shows
  none.

## Hits on NPCs: one damage formula, the server's rules, the confirm

These live in `Modstoke.Sons.Combat` (`src/Modstoke.Loader/Sons/Combat`), with `ModChannel` in `Modstoke.Sons.Gameplay`.
Nothing here changes a hit until a mod adds a factor, a rule or zone tables; Modstoke Combat is the first user.

`ModChannel` names the player values mods may modify, each with one owner that writes it into the game. Values are fixed
and new ones are appended. `MeleeDamage` belongs to `CombatMath`; ratings and regen to `PlayerModifiers`.

`CombatMath` is the damage formula both sides of a hit use. `Melee` is the game's weapon damage (swing, ground smash or
charge) x plating x strength (1 + 0.01 per level) x mod factors x the node's multiplier; `Projectile` is ammunition damage
x zone x energy x factors. A mod adds a factor to `MeleeDamage` on every side:

```csharp
CombatMath.AddFactor(ModChannel.MeleeDamage, "author.mymod.edge", (in CombatContext c) =>
    c.Side == CombatSide.Attacker ? LocalEdge(c.ItemId) : ServerEdge(c.Attacker, c.ItemId));
```

- The attacker's game multiplies its own melee hits by the product of every factor where the game builds them
  (`weaponInfo.GetMeleeImpactData`), so the hit it sends already carries it. The authority asks the same factors with
  `CombatSide.Authority` and its own records. A factor is called on every hit: no allocation, 1 for no opinion. One that
  throws or returns NaN is removed and logged. The product is kept within 0-4.
- `Clamp(claimed, expected)` is what a remote claim may deal: at most `Tolerance` (2 %) over the expected damage.

`ServerCombatRules` judges every player hit on an NPC at `VailActor.ServerProcessImpact` on its authority: single
player, a listen host's own hits and remote VailHitEvents, vanilla clients included. Traps, hits between NPCs and hits
nobody can be named for pass through. Each hit gets `CombatMath`'s expected damage first: for a local hit from the
attacker's own figures in the same impact. A remote hit always gets a finite ceiling from the server's own tables: the
highest damage of the round's ammunition type (scaled by the weapon in the replicated right hand) times the node's
multiplier as the game picks it (blunt for non-lethal rounds, the larger of projectile and sharp for spears), with the
zone's factor only for a sender `DamageZones` knows applies the zones; for melee the right-hand weapon, or the game's
hardest swing when there is none, with the most strength and plating, which the server can't see; the actor's largest
multiplier when the client names a node the actor doesn't have; a share for an intact armour plate in front of the node;
twice a grenade's damage for explosions and a small fixed figure for impact types no player's weapon makes. So an honest
claim, vanilla or not, is never cut. Then the rules run in order:

```csharp
ServerCombatRules.Add(new MyRule(), order: 100);
sealed class MyRule : ICombatRule
{
    public void Judge(CombatHit hit) { if (hit.Zone == DamageZone.Leg) hit.Limp = 6f; }
}
```

- A rule sets `Damage` (a remote hit never above its claim plus the tolerance), `Knockdown` (the game's critical
  knockdown), `Stagger` (scale on what stagger locations count), `Limp` (seconds of Injured), `KnockDownStatus` and
  `PopArmour` (the plate the hit met breaks off). The last three happen once the game has applied the hit.
- With `ClampClaims` on, a remote claim over the allowed damage is cut to it before the game applies it, the event's own
  damage included, and logged: the first cut per player in full, then a summary at most once a minute. The hit still
  lands and nothing counts against the player. Off, the expected value is only reported.
- `Judged` reports each hit once the game applied it: attacker, connection, trust, actor type, zone, claimed, expected
  and applied damage, whether it was cut, and health before and after. Admin and evidence tools compare these.

`DamageZones` says which damage node is which zone (Head, Neck, UpperTorso, LowerTorso, Arm, Leg, Armour) per actor type
and what each zone does (`ZoneEffect`), from tables a mod sets with `TrySet`. A zone's projectile figure is a factor on
the node's own multiplier, so tables are tuned against the survey. Armour plates are the Armour zone whatever their name;
nodes no table names, zones a table names but doesn't describe, and actor types no table covers keep the game's
multipliers. While `Enabled`, this machine's own shots take the zone's factor. The owning mod turns it on from its world
rule, and on a joined player only after the server agreed the player's tables match; the server marks such a player with
`SetRemote(connection, true)` and prices only their shots with the zones. `ClearRemote` withdraws everyone, with a few
seconds' grace for shots already on their way. `combat.zones survey` writes every actor type's damage nodes with their
multipliers, armour, stagger locations and the zone each gets to `UserData/combat-zones-survey.txt`.

Players are one actor type, `DamageZones.PlayerActor` (-1). Their nodes say nothing: another player's copy has a single
Body capsule from the hips to the crown at multiplier 1 (a player's own body adds two leg capsules), so a player's zone
comes from the round. `ProjectileImpactObject.ProcessReceivers` gives where it struck and its velocity, and the zone is
the first limb of the copy's own animated skeleton that the round's path enters: the game's generic third-person rig
(avatar `playerTactiRenderRigAvatar`, bones Hips, Spine1, Neck, Head, arms and legs) as capsules, the head between its bone
and the crown, the torso split at Spine1 and stopping at the neck. A round that enters no limb takes one it passed within
4 cm of, or else keeps the game's damage, as melee and explosions always do. The game prices a hit on another player on
the shooter's machine (`BoltPlayerSetup.SendPlayerHit` sends the node-multiplied damage as `HitPlayer.Damage`, halved by
the world's Reduced PvP setting), so the factor applies there under the same table agreement; the server can reject a
`HitPlayer` but not reprice it. `combat.zones body` lists each player body this machine holds, limb by limb, and the zone
that level rounds from the front, off centre, the side and above would read at each height.

`CombatFeedback` tells the local player about hits:

- `Confirmed` is the authority's word: in single player and for a listen host's own hits in the frame of the impact. A
  joined player gets the frame's confirms (8 bytes each) in one packet from its server at the end of that frame, only for
  its own hits and only after its game asked with `Listen()` (call it while showing confirms; it asks until the server
  answers, waiting longer each time). Vanilla players and servers never see a packet.
- `Predicted` comes at once on a joined player's machine from its own impact, for a marker the confirm then completes.
  A kill only ever comes with the confirm.
- `Hurt` reports hits on the local player with where the attacker stood.

## NPCs: who notices whom

These live in `Modstoke.Sons.Npc` (`src/Modstoke.Loader/Sons/Npc`), with `PlayerConcealment` in `Modstoke.Sons.Gameplay`.
The pieces in this section only read the game's AI. `NpcThoughtPolicy` and `NpcActions`, which do change what an NPC
does, are described in [the SDK notes](sdk.md#npc-thought-policy-and-actions).

`NpcDirectory` names NPCs by the world simulation's `UniqueId`, the one id that survives pooling, activation and saves.
On the authority it follows the full actors near players (`Activated`, `Deactivated`, `TryGet`, `CopyActive`), reports
deaths with the killer when it saw the killing hit, up to a minute of dying before it (`Died`), and reads the whole
simulation in pages (`ReadWorld`).
`KindOf(typeId)` and `TypeName(typeId)` work on any side. Around them, also on the authority, are `NpcFights` (the hits
one NPC lands on another), `NpcFire` (what caught fire and whose fire it was) and `NpcBodies` (bodies carried, dropped,
burned or gone, and read or set burning where they lie); `HeldTools` classes a held item on any side (see [the SDK notes](sdk.md#npcfights-npcfire-npcbodies-and-heldtools-what-happens-around-the-npcs)).

`NpcFamilies` tells families apart across world loads. The game saves each NPC with its family's number and keeps it
when the world loads again, so the number is the family. A village is only where a family lives: the game names as a
village's family the last family whose people it adds to the village's zone, so when the world simulation adds another
family's people there (as when the village's spawner brings it a new family) the village is theirs, and the family that
lived there goes on beside it with its number. A world load does not do this: the extra families once seen after a load
were a second population, spawned when Modstoke's loading let the save load before the world's spawners had started
(see `LoadingPerformance` in runtime.md). What a mod keeps for a family it keeps under
`TryGetKey(familyId, out var key)`: the number and the family's newest member then (`family 231 1762`), since a number
whose people are all gone from the save can be given to a new family. `key.ToString()` is what to save and
`FamilyKey.TryParse` reads it back. `FamilyOf(key)` is the number again while the game still lists any of the people the
key was made from, 0 once it lists none, and `Revision` changes when a world loads, which is when to bind again.
Authority only. `ai.families [family]` shows whose each village is now and the keys made so far.

`NpcAwareness` says how aware each NPC is of each player: `Unaware`, `Curious` (it saw or heard something and is
watching), `Searching` (it was alerted and lost you), `Alerted`, and `Engaged` (fighting you). The authority reads it five
times a second from what the game's actors keep anyway, for actors within 60 m of a player: whom each one saw and when,
whether it is alerted or in combat, and what it is going for. Levels rise at once and fall a step at a time.

```csharp
NpcAwareness.Enable();                                    // every side, at mod start
NpcAwareness.LocalChanged += marks => Draw(marks);        // the local player's marks, highest first
NpcAwareness.Changed += change => Note(change);           // authority: every NPC and player change
```

- Nothing runs until a mod calls `Enable`. Each player receives only the NPCs aware of them (at most 16): id, type,
  level and a bearing in 15-degree steps, never a distance, as an Owner value of the module `modstoke.awareness`. A
  player nobody notices is sent nothing, and vanilla players and clients that didn't call `Enable` never are.
- A member whose family passes over a player (`NpcTruce.PassesOver`) is Curious at most toward them, unless that player
  really is its target: alerted by something else and having seen them lately is not hunting them.
- On the authority, `Level(npcId, player)` reads one NPC's level toward a player, and `TryReadSeen(npcId, player, out
  seconds)` how long before the last pass it last had that player in sight, from the game's own list of what it saw
  lately (false when it is not within 60 m of them or has no sight of them in that list).
- Modstoke Wilds draws them as marks around the crosshair.

`PlayerConcealment` keeps a joined player's game from making them harder to see than the game allows. Each player's game
computes its own visibility and stimuli flags, and the host's AI uses whatever it sends. The authority checks every
report from a remote player:

- Visibility against the lowest value the game's own formula gives in the pose they claim with the stealth armour they
  wear (leaf and deer hide), assuming the best tree and bush cover and no light, less anything the server granted them
  (`Grant(player, amount, source)`). That is 0.4 standing and 0.06 crouched without stealth armour.
- The Invisible flag, which only the world's cheats or a grant of 1 or more allow.
- A missing Alive flag while the server sees the player alive (not dying or dead), once it lasts over two seconds.
  Downed or tied up without the server seeing it is noted in the log and never acted on.

- `Mode` is `Clamp` (the AI gets the honest value instead, the moment the report arrives) or `EvidenceOnly` (logged
  only). Wilds sets it from its world rule `wilds.concealment`; without Wilds it stays `Clamp`.
- Impossible reports are logged once per player and then summed up at most once a minute, and raised as `Reported` for
  admin tools; what is left is logged when the player leaves or the world ends. It is evidence only: no strike, no kick.
  Honest players, vanilla ones included, never report anything impossible.
- The single player and a listen host's own player are computed on the authority and never checked.
- `LocalVisibility` is the local player's own number, for HUDs.

`AiTelemetry` has the game's own AI tick times, the full actors by kind, and the SDK's NPC cost per frame over the last
10 seconds, on average and in the worst frame.

`NpcWeapons` puts a mod's weapon in an NPC's hand in place of the game's bone club. A mod registers it on every side at
start (`TryRegister("mymod.club", new NpcWeapon(itemId, damage, weight, grip))`) and arms an NPC on the authority by his
durable id (`TryHold(npc, id)`, null for his own back), which lasts offscreen and back until he dies (his body then
shows the rig's own, on clients too) or the world closes (the title or the loading screen comes in; the inventory, a
book or the pause menu take only the player's view out of the world). An actor still standing then gets his own
back, the heavy his club.
The weapon is an entry added to the game's weapon chooser on the male rigs' left hand, showing the item's model through
a copy of the renderable the game hangs its AI torch from, placed by the grip in the frame the bone clubs sit in; the
game's own re-dressing (the night torch, a wake from the offscreen simulation) keeps it, and the torch still goes
through. His club's collider deals the weapon's damage, before the world's enemy damage setting, and its weight: over 4
knocks a player down unless he blocks, over 5 through a block too, and a holder who has knocked a player down hits with
his own weight for the next 10 s. Modstoke clients learn who holds what by network entity from the world value
`modstoke/npc.weapons` and arm their copies the same way, since a joined player's game works out the blows that land
on him; a vanilla player sees the bone club and takes the game's own blow. The outfit index the game sends and saves
stays its own, so a save loaded without the mod shows the bone club too. `Struck` reports each blow on the authority
with what his own club would have dealt, and `HeldNear(place, metres)` names the weapon held nearest a place on any
side. A weapon can show a model of the mod's own instead of an item's (`NpcWeaponModel`: the mod's assembly, a bundle
file beside it, the prefab's code, its texture set and its scale on the node, drawn as `ItemArt` draws it), and only
such a weapon goes in the heavy's right hand: he has no chooser, so his club's own renderer draws the model's LOD0 at
the grip while he holds it (his LODs keep turning it on and off, and the boat engine still hides it) and his
`RightClubMelee` blows deal its numbers; he gets his club back as any holder gets his own. `TryHold` is false for a
rig that can't hold the weapon (the women, Frank; the heavy for an item's), which keeps its own and says so once in
the log; `CanHold(npc, weapon)` tells it of an NPC near a player beforehand (`CanHold(npc)` asks only for the chooser),
and one armed offscreen whose rig turns out unable is let go as he wakes. While the world loads each item's model is
found, the chooser hooked and a first arming rehearsed on a copy of a pooled male's hand, so the first NPC armed in
play pays no more than the next; the mods' own models are made and rehearsed once the world's scenes are in
(`GameRuntime.IsWorldStarting`), since a synchronous bundle read while they load lets them all in at once.
`ai.loadout hand <npc|nearest>` reads the hand a weapon goes in, in its pose now (the node's place and scale, the bones
above it and the meshes under it in its frame, its blows), for fitting a model there.

`NpcTrees` and `NpcLogs` set NPCs to work on the authority with the game's own walks, and say when the work ends. Both
kinds of work walk there as the game's bush search does (`InvestigateBush`: walk up, align to the spot, crouch), aimed
at a spot kept facing the place from where the NPC stands at every step within reach, since the walk turns it the
spot's way. The walk often leaves a felling man facing away from the trunk, so he is turned to it with the game's
own turn (`MoveState.SnapToFaceDirection`: an actor's move state sets his transform every frame, so turning the
transform does nothing) as the knock starts, and again whenever he is more than 15 degrees off it while he swings. A man fells a tree (`NpcTrees.Chop(npc, tree, feller)`, the tree from `WorldTrees.Find`, reserved
by the caller): once he stands at the trunk, facing it within 12 degrees, he is put in the door knock's slot (`DoorKnock`, a slot a mod's
swing can take over through `NpcClips`) by its parameter, which the game sends on to every client, and at six blows by
the slot's beat, one entry of the knock, the tree falls the game's way through `WorldTrees.Fell` (trunk, logs, stump
and regrowth are the game's). `WorldTrees.Fell` fells a tree only where a player can see it (within 150 m, the ground
and walls clear between his eyes and the trunk), one fall at a time for each family; a loaded tree no player sees
stands until its place unloads and is made its stump then (`TreeFellResult.Waits`, and `NpcWorkEnded.Waits` on the
felling's end: count it when `WorldTrees.Felled` tells the stump, and look for no logs there), recorded as a stump in any
save made while it waits; one whose place is not loaded becomes its stump at once.
`NpcTrees.Pick(npc, place)` sends one to crouch for one search, at a berry bush from `FindBushes` or wherever something
is laid down. `NpcLogs.Drag(woman, log, home, metres)` runs the game's log drag (`StealLog`, women and Elise) at a
loose log from `NpcLogs.Find`, which gives only logs she can take now (the game counts them valid for the drag, and no
section still joined to a fallen trunk; `Skipped` says what it passed over; `Find(centre, radius, into, wanted)` reads
only the logs a filter takes by id and place, so those a mod has no use for, lying home or passed over, never fill the
span). She is sent only for a log the women's navigation reaches from home (`NoTarget` for one cut off by water or
rock, or well off the ground they walk on), and with a copy of the game's drag whose walk may end 1.5 m off the log
and leave her village's bounds (made while the world comes up, from the women's rigs in the game's actor pools): the game's own walks her only by a path ending within 0.2 m of the log and inside
those bounds, and for many logs of a family's fell she never set off. The game pulls a log out through the end
she takes hold of, so as she is sent and each time she has set it down it is turned on the ground until its pull points
home, and she takes hold again whenever she sets it down short. A log turned across a slope rolls, so where it would
lie across a fall of more than 10 degrees, on ground steeper than 30, where a turned end would meet a rise, or where
its core would lie in a rock, a wall or another log, it is left as it lies, and `Drag` answers `NoTarget` for one pulled away from home there: send her for another. A log
that goes more than a metre under the terrain is put back where it last lay still and the haul ends; in play that
was as she took hold of a log on a slope, the game's drag joining its end to her hand. A log is asked for and turned
again only once the game's drag has let go of it. The game's own wanders are held while it works;
the work ends (`Ended`, with the blows, seconds and why) when it is done, and when the NPC dies, leaves the full
simulation, is alerted to a player, fights (the line names the game's group and its target, and whether that is a
player the family holds to a truce), is hurt or never gets there, and a haul also when the log has come no nearer
home for a minute, she has come no nearer it for half a minute on her way or she never took hold of it
(`NpcHaulEnded.Stuck`, as is a log gone under the ground a second time: sent again, she fares the same). However a
haul ends, a drag of hers still running is stopped and she lets go of the log where it is: left to run, it carried
logs brought to 15 m on through home. A log let go on a slope may still roll. A felling's end line gives his facing
as each blow landed. Regular males, Frank, Henry, Igor and Eddy fell and pick; what they wear and hold while at it
is the mod's (`NpcClips.TryWear`, `NpcWeapons.TryHold`). A set of clips taken off a living NPC goes at once, since its
slots are states the game plays too (the felling swing is the door knock); one taken off a body stays on until the
body sleeps in its pool: the game's own controller back cost an awake animator 1.8 to 5.9 ms, a sleeping one 0.01 ms.

The game's sit by a village fire (`WorldSitByFire`) takes a free seat of the fire at random. `NpcVillages.CopyFireSeats(family,
span)` gives where the seats lie, and `NpcActions.HoldSeat(npc, place)` holds the seat nearest a place (within a metre)
for him the way the game holds the one it picks, so his next sit by that fire takes him there; the hold lasts until
that sit ends, and is refused while someone else holds the seat. `NpcGatherings.GiveSeat(gathering, npc, group,
seconds, place)` gives a part at the fire that holds the seat before each ask; one already sitting there at another
seat is stood up first, and while someone else holds his he is asked again a few seconds later. Wilds' club maker
sits at the seat his family's work spot is laid round.

## Companion commands

`CompanionCommands` (`Modstoke.Sons`, `src/Modstoke.Loader/Sons/Companions/Commands`) gives Kelvin every order of the
game's own notepad (`CompanionOrder` is `Robby.OrderType`) from any side, and checks every order, the notepad's
included, with one chain on the authority.

```csharp
CompanionCommands.TrySend(new CompanionCommand(CompanionOrder.Get, logs, (int)CompanionDropMode.FillHolder,
    CompanionLane.Now, CompanionTarget.Holder, aimed), out var id, out var problem);
CompanionCommands.Answered += answer => ShowWhy(answer.ReasonKey);      // "mod:key", text from Strings.For(mod)
CompanionCommands.TryReadNearest(position, 15f, out var kelvin, out var state);   // wherever Kelvin is loaded
CompanionCommands.TryReadMenu(kelvin, out var menu, out _);            // enabled sub-orders, with the game's names
using var policy = CompanionCommands.AddPolicy(new MyPolicy(), 100);   // authority; first refusal wins
CompanionCommands.Finished += done => Credit(done.Player);             // authority; an order ended, with its giver
CompanionCommands.HelpedUp += (player, kelvin) => Thank(player);       // authority; the game's ServerHelpUp
```

- **Where orders come from.** A client's order is the intent `modstoke/companions.order` (one small packet per order,
  none idle); on the authority it runs inside `TrySend`. A joined player's notepad order is checked from
  `ServerCompanions.Receiving`; single player and a listen host's own notepad call `Robby.ServerGiveOrders` directly
  from `LocalPlayerGiveOrdersFromTactipad`, and that call is checked while the local notepad closes (Equip a step
  earlier, so a refused Equip opens no grab bag).
- **Checks, in order.** The player is bound and alive; at most two orders a second each; Kelvin is known and within
  40 m; not injured; not held by another player at his notepad; the order and sub-order indices are enabled in his
  own `_orderData` (the game's `IsAllowed` predicates are never run); Queue is for Get only. Then the policies: a
  policy is bounded, makes no native calls, and sees `Modstoke` false for a vanilla player's notepad, which it may
  leave alone. A policy that throws is logged once and skipped. Refusal keys are the Loader's `companions.*` (range,
  injured, busy, order, rate, bound, none, queue) or the policy's own.
- **Lanes.** Now goes to `Robby.ServerGiveOrders`. Queue adds a Get to the player's `CompanionJobs` queue on that
  Kelvin, which the game receives when he is idle; a player may have 3 waiting, plus their `CompanionQueueSlots`
  effect and the policies' bonus, never more than 8.
- **Kelvin's refusal.** A policy refusal plays the game's own (`ServerStopTakingOrders`, `ClearOrderStimuli`,
  `OnOrderRefused`, the head shake), except while he works on or follows another player's order, so nobody can cancel a
  friend's order by being refused. A joined Modstoke player hears why through the Owner key
  `modstoke/companions.notice`; a vanilla player's dropped order is only logged.
- **Finished** comes from the game's completion callback, for the player who gave the order (our own call, the
  local notepad, a joined player's notepad in the same dispatch, or a queue's job). An order ending within 5 s of its
  start, or ended by a refusal, has `Completed` false. Single player, host and wheel orders also publish
  `CompanionOrderCompleted` (LocalAuthority, or ServerObserved for a joined player's wheel order); a joined player's
  notepad orders are RemoteFeeders'.
- **Single player** runs without Bolt, so there a companion's id is his component's native address, never sent;
  `ServerCompanions` observations and `CompanionJobs` work on any authority.
- Console: `companions.sdk` lists the policies, the companions loaded here, who gave their orders and open queues.

The game's own `FillHolder` and `FillLogSled` pick the valid holder nearest Kelvin, so a holder the player aims at
chooses the order, not the exact holder.

## Input arbitration

`InputContexts.OnFoot` answers while walking the world: `Hud.Context` is InWorld (not aiming, a vehicle, a menu or a
dialog), the game's own controls are on, and nobody is building (the game's Construction or StructureCrafting input,
the multitool, tent placement). `InputContexts.Aiming` answers while a ranged weapon is aimed, and
`InputContexts.Construction` while building or placing.

A one-button controller bind that shares its button with a chord waits for it: when the button goes down while a
chord on it could answer now, the single waits up to `InputBindings.ChordWindowSeconds` (120 ms). If the chord
completes, the single stays quiet until its button is let go; if not, it fires late, its hold timed from the real
press. Binds that share no button with a chord never wait, and a chord whose context is closed holds nothing up.

```csharp
using var rotate = InputAllocations.Declare("My mod", new PadBinding(GamepadButton.DpadLeft),
    InputContexts.GameControlsOff, () => text["device.page"]);         // a button read outside keybinds
```

- `InputAllocations` lists uses of pad buttons that aren't keybinds. The Loader declares the game's Rotate on both
  bumpers in Construction, read only while building, with the multitool and placing a tent.
- `GetConflicts` treats walking, aiming, building and driving as moments of their own, so an OnFoot chord, an Aiming
  bind and Construction's Rotate never clash; allocations show as clashes where their moments meet a keybind's.
- The Keys and buttons screen notes a button's allocations under its details ("Also: Rotate while building").
- Console: `input.arbitration` lists the chords and the binds that wait for them, how often they waited, the contexts
  now and the allocations.

## Console

| Command | What it does |
|---|---|
| `gameplay.events tail [n]` | The newest events with their frame |
| `gameplay.gate` | What holds gameplay still for the local player and the world |
| `gameplay.records dump [mod]` / `budget` | Records as they would be saved now, with a hash per document; budgets and how each document is split |
| `gameplay.records compact <mod> <game hours>` | Summarize now the players unseen that long, as an over-budget save would (server or desktop console, for test worlds) |
| `gameplay.remote` | The joined players a server samples, with their last move and gate |
| `gameplay.claims [forge]` | Claim kinds taken here and per-player counts; `forge` sends claims the server must refuse (a joined client's console) |
| `gameplay.defs [reload]` | Definition kinds, problems and the digest |
| `gameplay.net` | NetState keys and the Modstoke players they reach |
| `gameplay.codex [steamId]` | A player's codex entries with counts, trust and notes reached (this machine's player by default) |
| `gameplay.codex unlock <mod:entry> [steamId]` | Unlock an entry on the authority, for testing; logged |
| `gameplay.hud [profile <name> \| toast <text>]` | The HUD's context, profile, widgets, dial badges and recent mod toasts; set the profile for the session or post a test toast |
| `gameplay.effects list [steamId]` | A player's effects with their time left (this machine's player by default) |
| `gameplay.effects apply <mod:effect> [steamId]` / `apply <Channel> <value> [game minutes] [steamId]` | Apply a defined effect, or one by hand for checking a channel; authority only, logged |
| `gameplay.effects clear [steamId]` | End a player's effects; authority only, logged |
| `gameplay.modifiers` | This machine's player's modified channels with their game fields and the game's own values, thermal providers, stats and sampled environments |
| `water.status` | The water around this machine's player and every joined one, the breathing rule, profile and lungs, the server's breathing clock per joined player, swim tuning and water actions |
| `water.tune swim\|sprint\|dive\|buoyancy\|drag\|depth <value> ... \| allow pickup\|place\|hold <id> \| clear` | Try swim tuning (a swim speed alone keeps sprint at x 1.2) and water actions on this machine's player; on a server also the tuning joined players swim with and its movement checks may accept; single player or server, logged |
| `water.rescue <steam id> [metres]` | Pull a struggling player up as a rescuer that far above him would (2 m by default), through the rescue's checks; single player or server, logged |
| `water.probe [at <x y z> \| breath\|swim [seconds] \| result]` | What the underwater work stands on: HDRP's water, fog and custom passes, Crest, FMOD, the terrain under sea level, the world's bounds and three GPU calls; `at` reads the water at a point; `breath` and `swim` sample lungs, tank, stamina and health four times a second and `result` prints the rates and a series |
| `rules.list` | Every rule with its value, and the preset |
| `rules.set <rule> <value>` | Change a rule; on a client this asks the server |
| `rules.preset <name>` | Apply a preset |
| `ai.inspect [n]` | Awareness, concealment and cost now: each player's visibility and the n NPCs nearest them, with what each saw, its state and thought, its level and how far it sees that player |
| `ai.groups` | Writes every AI group and thought per actor type to `UserData/ai-groups.txt` |
| `ai.spawn <type>[,<type>...] [count] [metres]` | For tests: spawns that many actors of the game's types (Danny, Eddy, HeavyMale and so on, taken in turn, so `GoldMask,Danny,Eddy 6` is a family of six with a leader; with none named it lists the cannibal types) in a ring that far round this machine's player, as a family of their own, which has no home to go to |
| `ai.truce [hold\|release <family> [steam id] \| exempt\|include <npc id> \| clear]` | The families passing over a player as a target, and the hook's counts; hold and release act on this machine's player or the one named; authority only |
| `ai.villages [family \| zone <id> \| hide\|show\|native <zone> <index> [owner] \| grow <zone> <index> <day> [...] \| population <zone> <max\|native>]` | The cannibal villages the game has placed, with zone key, scene name and people; with a family or zone, each seat of its camp fire and who holds it, and each piece with its shown flag, hold and growth fields; the rest hold pieces for tests; authority only |
| `ai.act <action> [nearest \| <npc id> \| family <id>] ...` | Asks an NPC action (flee, withdraw, stepback, home, frighten, enrage, calm, stash, unstash, approach, watch, rearm, torch, notorch, light, nolight, search, throw, throwat, cover, sight, surround, run, borrow, bash, climb, prayspot, pray, mourn, ignite, fire, ring, party) and prints the answer; throw and throwat end with load to throw with other numbers; authority only |
| `ai.fights [n]`, `ai.fires [n]`, `ai.bodies [n]` | The last hits between NPCs, the last fires and whose they were, the last bodies carried, dropped, burned or gone; authority only |
| `ai.throws [n \| npc <id>]` | The last throws actions started, what they carried, how far, how deep the thrower stood, what they hit and where each came down; `npc` shows that NPC's projectile, aim and how long it flies; authority only |
| `ai.structures [n \| log \| quiet]` | The last structures built or destroyed and by whom; `log` writes each change and each planting's end to the log; authority only |
| `ai.build list \| effigy \| palisade \| post \| sharpen \| fire \| shelter \| destroy \| ring \| plant \| cancel ...` | The game's NPC build calls and the played planting; `ring` lays a test palisade round you; authority only |
| `ai.trees [radius] \| fell <nearest\|n> [npc <id>] [stump] \| reserve <n> \| tally \| regrow \| bushes [m] \| logs [m]` | Standing trees near you and a fell for an NPC; `tally` is the island's count of trees players cut; the NPCs at work at trees, bushes and logs (`NpcTrees`, `NpcLogs`); `regrow` runs the game's own regrowth of cut trees now, the pass it makes when a player sleeps; `bushes` and `logs` list the berry bushes and loose logs near you; authority only |
| `ai.climb add [here] [width length] \| remove <id\|all> \| list` | Climb places for the game's climbers; authority only |
| `ai.barrier [nearest \| <npc id>]` | What stands between that NPC and you, its height and climb place, and what the NPC's rig can do; authority only |
| `ai.build ground [here\|x y z] [clear] [away]` | What `NpcBuild.TryPlace` finds at a place: clear ground, or why it refuses (anything built within `away` metres is named); authority only |
| `ai.build import \| export \| gate \| refresh \| clear ...` | Structure fixtures in the game's own save format, loaded the way a save loads them (player walls, palisades and their supports), written out from what stands near you, a gate set into a palisade of five posts the game's way (`NpcBuild.Gate`: the palisade goes, the gate stands with its log across), taken down; authority only |
| `ai.build spikes \| ladder \| bridge \| recipes \| blueprint \| stock \| holds \| warm \| near \| graphs ...` | The placings past Kelvin's calls: a defence spike, a ladder on a log wall, a rope bridge between two beams, a blueprint of the game's book put down and filled an item a frame, items hung on a finished rack's hooks a hook a frame (or put on another holder) and what those near a place hold; `warm [recipe id ...]` names blueprints whose first ghost each world's warm puts down under its loading screen (`NpcBuild.WarmBlueprint`); the time of one structure read near a place; which kinds of NPC walk a bridge's or base's walkway, and the node nearest its middle; authority only |
| `ai.rig where \| stand \| light \| viewer ... \| face ... \| aim ... [seconds] \| target ... \| foe ... \| kill ... \| hurt ...` | The test rig: the player's place, look and stance, standing him up, the molotov or torch in his hand set alight (the lighter key does not start it here), test viewers that count as a player's eyes, how far to turn the view onto an NPC and, with seconds, the view held on it so a test shot is still the mouse's, a fixed target (you at a distance from a tied mutant, or an NPC held in front of you), a tied mutant the game counts as an enemy to throw at, a death with nobody's hand in it, or a cannibal left dying; authority only |
| `ai.anim [apply [metres] \| sets [metres] \| wear <npc id> <set\|default> \| set <npc id\|nearest> <parameter> <true\|false\|number> \| play <npc id\|nearest> <state> \| state [npc id\|nearest] [state]]` | The clips mods bring for NPC rigs (`NpcClips`), what each replaces and what it cost; `apply` gives the NPC animators within metres of this machine's player (100 unless given, every one on a dedicated server) the set each should wear; `sets` lists those NPCs by network entity with the set each wears here and should wear and the clip it plays, on any side, so the server's and each client's lists compare; `wear` puts an NPC in a named set of clips, or back in the default, on the server, which tells Modstoke clients; `set` sets an NPC's animator parameter so its controller takes its own transition, which every client is sent; `play` crossfades an NPC into a state by its full path, seen on this machine only; `state` reads what an NPC's base layer plays here, its clips and whether it is the state named. Only the server sets parameters and starts states |
| `ai.loadout [metres \| hold <npc id\|nearest> <weapon\|own> \| grip <weapon> <x y z> <pitch yaw roll> \| hand <npc id\|nearest>]` | The weapons mods give NPCs (`NpcWeapons`) and the NPCs this machine runs within metres of its player (30 unless given, every one on a dedicated server): what each shows here and should hold, and his club's damage and weight against his own; `hold` arms an NPC on the server, which tells Modstoke clients; `grip` moves a weapon's model in the hand on this machine, and `hand` reads the hand it goes in (node, bones, meshes, blows), for fitting it |
| `ai.policy [hold <group> [seconds] [scope] \| watch <group> \| release \| bench [seconds]]` | The thought policy's subscriptions and counts; hold or count a group's thoughts, or time the hook |
| `combat.zones [list \| survey \| body \| armour <npc id> [tier 0-4]]` | The zone tables; `survey` writes every actor type's damage nodes and their zones, player bodies included, to `UserData/combat-zones-survey.txt`; `body` lists each player body's limbs and the zone test rounds read on it; `armour` dresses a creature in one of the game's armour tiers on the authority, and without a tier lists the plates it wears |
| `combat.melee [status \| trace on\|off \| break [seconds] \| stop [ms] \| stamina <share> \| npcguard <npc id> on\|off]` | The melee guard (`MeleeGuard`, [SDK](sdk.md#melee-guard)): parry windows, parries, attackers reeled, blocks, breaks, charged swings, blocks broken through and hit-stops; `trace` logs each window, parry, block and hit with its damage; `break` breaks the held guard, `stop` holds the player's animator for a moment; for tests, `stamina` sets the player's stamina and `npcguard` holds a creature's block up |
| `combat.rules [status \| trace on\|off]` | Hit rules, hits judged, claims cut and the cost per hit; `trace` logs each judged hit with claimed, expected and applied damage |
| `combat.rules forge allow on\|off` | The server lets joined clients send forged test hits (off by default, and for this world only) |
| `combat.rules forge <factor> [hits]` | A joined client's next shots or swings go out with their damage raised, so the server's cut can be checked; only while the server allows it and cuts claims |

Mods > Diagnostics > Sons runtime > Sons Gameplay shows the same state, with definition problems by file.

## Cost

The foundations tick at 10 Hz and do their own work at 4 Hz (gate, clock) or 1 Hz (movement, and on a server each joined
player's life, pose and movement). An event costs one copy into the ring until someone subscribes. A client sends claims
at most every two seconds, and only while the server takes some. In performance captures they appear as `Sons.Gameplay`, `Sons.GameplayEvents`,
`Gameplay.CombatEvidence` and `Gameplay.Net`. The NPC pieces work five times a second and appear as `Npc.Awareness` and
`Npc.Concealment`; `ai.inspect` shows their own stopwatch figures. The awareness pass is spread over frames by the
clock: a slice of actors stops after 0.3 ms (never before three actors), the actors that left are let go on a frame of
their own, and each player's view is sent on a frame of its own. Its parts appear as `Npc.Awareness.Players`,
`.Actors`, `.Leavers` and `.Views`, and what subscribers do with a change as `Npc.Awareness.Changed` and
`Npc.Awareness.LocalView`. `GameplayAuthority.TryGetLocalKey` asks Steam for the account once a run and keeps it
(`Gameplay.LocalKey.Steam` in a capture); asked on every call it stalled for 3 to 50 ms at a time. Thought policy handlers appear
as `Npc.Policy`, NPC actions as `Npc.Actions` (a load's copy, made once a world, as `Npc.Actions.Load`), sight reads as `Npc.Sight` and gatherings as `Npc.Gatherings`; the policy hook itself costs one test
per thought the game tries while nothing is subscribed.

A log line costs its caller the formatting and a place in a queue, about 0.02 ms; the Loader's writer thread does the
file and the consoles (see [the SDK notes](sdk.md#log-writes-off-the-game-thread)). A mod need not queue its own lines.

The codex checks at most six locked entries four times a second against the save and does nothing without entries; its
views go out at most once a second per player and claims at most twice a second. HUD widgets run inside `Sons.Hud`.

The thermal hooks go on with the first provider, body model or modifier and cost nothing before. Each frame they then
apply the modified fields and ask the providers once for the local player; effects tick four times a second on the
authority. A server samples each simulated player's surroundings at most twice a second, its rooms once a second.

Water reads the local player once a frame as `Sons.Gameplay.Water`: 2.6 µs a frame on average over 263 s of swimming,
diving and drowning, the worst frame 1.1 ms. Its ray to the bottom runs at most five times a second after a 0.5 m move,
else once a second. The breathing, swim and water-action hooks go on with the first rule, multiplier, tuning or
allowance and cost nothing before.

Item condition costs a dictionary read per hit and nothing while idle. Its plate looks at the inventory ten times a second
and, only while the inventory is open, reads the hovered item each frame; it redraws only when the item or its state
changes. It appears as `Gameplay.Condition`.

The hit hooks go on with the first factor, rule, zone table or feedback handler, and cost nothing before. Each judged hit
is table lookups and two health reads; `combat.rules` shows the average and worst microseconds of our own part over the
last 200 hits, without the game's handling of the hit.
