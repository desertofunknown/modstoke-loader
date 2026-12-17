# Modstoke SDK

Developer: Alex Cooper

Modstoke SDK by OpenACAI is the modding surface for Sons Of The Forest.
It uses RedLoader/SonsSdk as a compatibility reference, but it should not become
a direct copy or a permanent dependency on SonsSdk internals.

The SDK is part of the broader Modstoke Loader runtime rewrite described in
`runtime.md`. New mods should be able to target Modstoke SDK APIs
without referencing BepInEx, RedLoader, or SonsSdk directly.

The public mod platform direction is captured in
`mod-platform.md`. Modstoke Admin is a first-party
consumer of the SDK, not the reason the public UI and SDK exist.

For Bolt packet policies, event payload reads, and stream, state, command and
entity lifecycle observations, see [Bolt networking](BOLT_NETWORKING.md).
The [event policy reference](BOLT_EVENT_POLICY.md) covers pre-routing event decisions.
Gameplay mods build on the [Gameplay SDK](gameplay-sdk.md): player keys, the gameplay
gate and clock, gameplay events, world records, definitions, world rules,
replicated state, and the water, breathing and swimming around a player.

## Direction

- Own startup and execution in Modstoke Loader, retaining legacy assembly and
  API identities where existing mods need them. Modstoke builds its own BepInEx,
  RedLoader and SonsSdk compatibility assemblies. Retained third-party libraries
  are listed in the explicit dependency inventory; neither original loader is
  a build requirement.
- Reimplement Sons-specific modding APIs under OpenACAI-owned namespaces.
- Keep UI/config/action services useful to third-party mods even when the
  private admin panel is not installed.
- Use SonsSdk source and docs to understand useful feature areas, then rewrite
  those features with safer lifecycle, clearer state, and narrower dependencies.
- Preserve upstream credits and licenses when behavior is informed by upstream
  work.

## Dedicated-server initialization

Accepted `Server` and `Universal` SDK mods receive `OnSdkInitialized`, followed
by `OnSdkLateInitialized`, after shared services and SDK event wiring are ready.
Successful `OnSdkInitializationCompleted` follows those callbacks. Reentrant
event-setup calls do not repeat initialization or report completion midway
through the callback list. Reported startup failure prevents a success result;
individual mod callback exceptions retain the existing event-dispatch handling.

Dedicated startup skips the loading overlay, client settings and manager menus,
client title-scene initialization, input polling and pause-menu waiting. The
client lifecycle is unchanged. `OnAfterSpawn` and `OnInWorldUpdate` remain player
events; SDK initialization does not mean a server world is loaded or accepting
players. Mod authors must avoid client-only services in server callbacks.

The package builder accepts a `GameRoot` containing either `SonsOfTheForest.exe`
or `SonsOfTheForestDS.exe`. `GameInteropRoot` remains a separate build-reference
directory, defaulting to `BepInEx/interop` under that root. Compilation against
existing wrappers does not qualify their native behavior on a dedicated server;
the runtime generates interop for the installation it actually starts in.

These startup paths still require dedicated-server runtime acceptance, including
callback order, service readiness and supported mod behavior. They do not
establish a higher player limit or an authenticated player identity.

## Population observations and dedicated validation

On the game thread, `ServerWorld.TryReadPopulation` copies the current
server's runtime maximum, replicated maximum and reported player count, together
with the lengths of its client, color, Steam ID and role arrays. It requires a
live, attached, server-owned information entity and checks that its binding and
the observed fields remain unchanged during the read. No array contents or
player identities are returned. Missing, changing or unreadable state returns
an explicit read status instead of an estimated total.

The result distinguishes dedicated and listen servers. `ServerInfoNetworkId`
belongs only to the current world; it is not a save identity. `ObservedAt` is
the read completion time. Reported player counts are not authenticated session
counts, and array lengths and configured maxima are not qualified capacity.
Mismatches are retained for callers to inspect.

`ServerWorld.PlayerLimitPatch` separately reports the last observation
of the existing dedicated configuration validation bypass. The patch recognizes
one instruction-aligned upper/lower guard pair with a shared error destination,
retains the lower bound, verifies its write and verifies repeated calls without
writing again. Unsupported instructions are not patched. Failed attempts are
not retried automatically; unrelated dedicated bootstrap hooks still register.
The compatibility fallback uses the same implementation. Reading the status
does not inspect memory again; `Applied` records the last successful check.

This preserves the existing validation behavior without selecting a new count
or changing a configuration file. It does not patch hosted lobby capacity,
admission, array indexing, saves or client interfaces. The 8/16/32-player stages
remain unqualified until the corresponding multiplayer behavior is observed.

## Native mod dependencies

Native manifests can opt into required executable mod IDs and exact versions
through `modstokeDependencies`. The Loader checks the graph before startup,
orders callbacks by dependency, and stops dependent runtime callbacks after a
prerequisite fails. Existing manifests and compatibility plugin dependency rules
retain their behavior. See [Mod dependencies](mod-dependencies.md) for
the format, authoring limits and distribution requirements.

## Unity types the game stripped

Some Unity types are stripped from the game's native image. The Preloader
resolves the game's own `Class::Init` (the GameAssembly and its code are pinned
by hash; of Il2CppInterop it takes only the `InjectorHelpers.ClassInit` field,
checked by its shape) and with it publishes their native declarations before
`MonoManager` starts: `AudioType`, `NavMeshData` with `NavMeshBuilder`'s sources
and settings, the internal video playback types and UI Toolkit's
`EventDebugger` traces. Mods can use them. `MovieTexture` and
`StylePropertyAnimationSystem.ValuesEnum` are published as well, but their
method bodies are not restored and they throw `NotSupportedException`. A
GameAssembly that does not match, as the dedicated server's does not, keeps
Il2CppInterop's own resolver; the types are then not published and using one
throws `InvalidOperationException`.

## Offsets far from the origin

World positions are single floats, so far from the map's centre they are
rounded: to 0.06 mm past 512 m and 0.12 mm past 1 km. Two world positions a
few centimetres apart then differ by up to a tenth of a millimetre from frame
to frame, which turns a held item or a sight line by a few hundredths of a
degree. `Modstoke.Sons.LocalOffsets` works through the transforms' local
places instead: `Between` gives the offset from one transform to another in
world axes, `Into` turns a world offset into a transform's own space, and
`Move` shifts a transform by a world offset through its local position, so
nothing is written back as a rounded world position.

## Client command replies

`ClientCommands.Submit` sends a slash-prefixed command to registered
server commands through the existing private command channel. It does not require
managed admission. The server still applies chat policy and the registered
command's authorization. Retain the returned request handle and read its immutable
`State`, or observe `Completed`; a sequence is unique only within one connection.

`SupportsReplies` reports whether the current handshake negotiated inline replies.
For those peers, a `ServerReported` state can include `Reply` and
`ReplyTruncated`. Text is limited to `MaxReplyBytes` (512 UTF-8 bytes), and the
complete frame remains within 1024 bytes. Escaping may require a shorter prefix.
Truncation preserves Unicode scalar boundaries; an empty shortened prefix is
possible. Treat reply text as untrusted display content. A null reply means no
inline text was reported, not that another reply channel delivered successfully.

On the game thread, `TryGetCurrentSession(out Guid sessionId)` returns a cache
identity while the negotiated command connection is live. It changes with each
handshake and exposes no native handle or token. Clear cached views when this
read becomes unavailable or returns a different identity. It is neither a world
identity nor proof of membership or integrity. A previously received reply can
become stale while the same connection remains live; request current information
explicitly and never treat cached text as permission to perform an operation.

The optional hello/ack capability is `CommandReplyVersion = 1`. The existing
protocol and command versions remain 1. Peers without the capability continue
receiving outcomes without inline text; existing game-chat and HUD reply behavior
is preserved for every peer. Unnegotiated inline replies are rejected before a
pending request is removed. Connection, recipient, token, sequence, timeout and
pending-request checks remain in force.

`Queued` and `SendUncertain` do not prove execution. A server-reported outcome is
the command handler's report, not proof of world state or persistence. Timeouts
must not trigger automatic retries of operations that might already have run.
Listen hosts continue using their native command route; this client API targets
a remote server.

## Transient menu forms

Menu providers may implement `IMenuInputProvider` alongside content and
commands. `GetInputs()` returns an immutable `MenuInputSnapshot` with a
nonempty scope ID and up to eight single-line fields. Each field has a character
limit and an enabled state. These drafts are held by the provider; the menu does
not write them to configuration files or publish them in the loader service.

`TrySetInput` must recheck the scope and field under the provider's own lock.
Replace the scope when a connection, form or other owning context changes, and
clear private drafts when that context ends. A stale field callback must not
modify the replacement form. Captured actions need the same protection; providers
can include their scope in command IDs and validate it before queueing work.

The native and fallback menus display content alongside commands and periodically
refresh the open provider. UI callbacks should change managed drafts or queue
intent; game operations still belong on the game thread. Input limits do not
replace domain validation, server authorization or transport byte limits.

## Provider settings

`IMenuSettingsProvider` adds editable rows to a provider's own page, above its
forms, content and commands. `GetSettings()` returns a `MenuSettingsSnapshot` with
a nonempty scope and up to 32 `MenuSettingSnapshot` rows with unique keys. Each row
has a section, key, label, kind (`ConfigValueKinds`: text, boolean, integer, number
or choice), current value, description and whether it can be edited. Choices carry
one to 32 options; integers and numbers may carry a minimum, maximum and step. The
snapshot constructors reject rows whose value does not fit their kind, and a page
whose `GetSettings()` throws hides its settings and logs the exception type once.

The menu renders booleans as a toggle and choices with previous and next buttons.
An integer or number with both a minimum and a maximum gets a slider in the native
menu; other numbers, and every number in the fallback menu, get a field with APPLY,
plus - and + buttons when the row declares a step. Text gets a field with APPLY.
Before calling `TrySetSetting(scope, key, value, origin, out result)`
the registry checks that the scope matches a fresh snapshot, the row is editable and
the value fits its kind: exactly `true` or `false`, one of the options, an invariant
number within the limits, or at most 256 characters without control characters. The
mods menu passes `CommandOrigin.ModsMenu`; other mods can call
`MenuRegistry.TrySetProviderSetting` and arrive as `OtherMod`. Recheck the scope and
authorization in the provider.

Unlike `IConfigProvider` values, settings are never published to a service, written
to the Loader state or logged, so a page can show player IDs or roles. Result
details appear in the menu's status line, which is published, so keep private values
out of them. A dedicated server has no menu; edit server-side state from a client or
listen host through your own command path, or through the console.

## Menu page owners and refresh

A menu provider can implement `IMenuProviderPresentation` to say where its page
belongs. `OwnerModId` names the mod that owns the page, using the ID the mod
inventory lists for it, and `Group` is a short label that keeps related pages from
the same owner together. Both default to null. `MenuProviderDescriptor` accepts them
as init-only properties, and `IConfigProvider` has its own `OwnerModId`, which its
`openacai.config.<id>` page carries. The registry trims both values and treats blank
ones as unset. `MenuProviderSnapshot` reports them, together with `HasInputs` beside
`HasContent`, `HasCommands` and `HasSettings`. The menus nest a page under its
owning mod in the MODS group of the nav and show `Group` beside its name, with
pages of the same group kept together. A page without an owner, or whose mod the
current filter hides, is listed under MOD PAGES instead.

`MenuRegistry.NotifyContentChanged(providerId)` tells the menus that a provider's
content, commands, forms or settings changed. A menu showing that page refreshes it
on its next frame instead of at the next periodic refresh, although the native menu
still waits while the pointer is scrolling, dragging or held down. The call returns
false for an unknown ID, can be made from any thread and never calls back into the
provider; the menu reads fresh snapshots on the game thread as usual. Periodic
refresh continues for every provider, so calling it is optional.

A content row can run one of its provider's commands: build it with
`new MenuRowSnapshot(label, value, status, detail, commandId)`. Every Mods menu
renderer then shows it as a command row and runs `commandId` when it is chosen. The
provider must also implement `ICommandProvider`, but the command need not be in its
`GetCommands()` list, so a page can make each row of a list actionable without a
second list of actions under it.

## Keybinds and controller bindings

An `InputBindings` keybind has a key and a controller side, either of which can be
empty. Register one with:

```csharp
InputBindings.TryRegisterKeybind(id, displayName, category, key, pad, context,
    suppressWhenModstokeUiVisible, tooltip, holdSeconds: 0);
```

`pad` is a `PadBinding`: one `GamepadButton`, two held together as a chord
(`new PadBinding(GamepadButton.LeftShoulder, GamepadButton.RightShoulder)`), or
`PadBinding.None`. `KeyCode.None` leaves the keyboard side empty. A hold of up to
`MaximumHoldSeconds` (10) applies to both devices. The older overloads still
register keyboard-only keybinds, and mods built against them keep working.

Reading:

- `IsPressed`, `IsHeld` and `IsReleased` cover both devices and keep their gates:
  input focus, Modstoke UI suppression and context. For a hold keybind, `IsHeld` is
  true from the first moment and `HoldProgress(id)` runs from 0 to 1, for a
  countdown prompt; `IsPressed` fires once, when the hold completes.
- `ReadState(id)` returns an `InputBindingState` with no focus, context or UI gate.
  It is for a seat or full-screen device that holds input focus itself, and for
  safety actions that must work under any focus. It also reports each device on its
  own (`KeyHeld`, `PadPressed` and so on) for controls that behave differently on
  each. A disabled keybind reads as nothing, and so does every keybind while the
  Mods menu waits for a key to bind.
- Edges are tracked every frame by the runtime driver. A key or button held before a
  keybind was registered, or before your page opened, does nothing until it is let
  go.
- Only buttons are keybinds. Read sticks and triggers from `Gamepad.current`.

Two contexts join the existing ones. `InputContexts.GameControlsOn` is the world on
foot, with the game's own controls live. `InputContexts.GameControlsOff` is the world
while a seat or full-screen device holds the game's input in its Console state.
`InputContexts.Inventory` is the player's roll bag open, with no menu or dialog over
it. The game reads only its inventory map and item hotkeys then, so these keybinds are
checked against those keys and against keybinds that still answer there (`InWorld`,
`GameScene` and `GameControlsOn`). The Loader's page keys use it: Q and E, or the
bumpers.

For prompts, `InputBindings.CurrentDevice` follows the game's own keyboard or
controller flag. `InputGlyphs.Name` names a key in the player's layout and language,
and a button as the pad in hand prints it ("A" or "Cross", "LB + RB" for a chord).
`InputGlyphs.Name(id, device)` names one side of a keybind, and
`InputGlyphs.TryGetIcon(button, out texture)` returns the game's own Xbox or
PlayStation icon. `InputBindings.Revision` changes with every registration and
rebind, so cache prompt text by it. `TryGetKeybind(id, out keybind)` reads one
keybind without copying the registry the way `Snapshot()` does.

Players change keybinds on the Mods menu's Input Bindings page, in the Loader's
group. Modstoke's Options > Controls > Mod keys and buttons opens the same page, so a
controller reaches it from the title and the pause menu. It lists every keybind by
category with both of its sides. Choosing one waits five seconds for a key or
controller button:

- The first key pressed binds the keyboard side.
- A button binds when it is let go, or as a chord when a second button is pressed
  while it is held.
- Tapping Esc or Start cancels. Holding either clears that device's side, although
  the Mods menu toggle and Back always keep a key.

While the page waits, everything else is quiet: keybinds, Modstoke's screens, the
Mods menu's navigation and the game's own action maps (through its InputBinding
state). Keybinds stay quiet until the press is let go, for a second at most. Reset all bindings puts every
keybind back to its default. From code, `SetKey`, `SetPad` and `ResetToDefault` do
the same.

The player's choice is saved in `UserData/openacai-loader.settings.cfg` as
`keybind.<id>.key = F7` and `keybind.<id>.pad = LeftShoulder+RightShoulder`, and is
applied when the keybind registers:

- A line is kept only while the binding differs from the registered default; an
  empty value means the default.
- `SetKey` and `SetPad` save too, so a mod that mirrors a key in its own settings
  stays in step. A mod that registers with its own saved key as the default still
  gets the player's Loader choice on top. Read `KeybindSnapshot.Key` and `Pad`, not
  your own copy.
- Older Loaders ignore these lines, and `modsMenuHotkeyEnabled` and
  `backHotkeyEnabled` keep their meaning.
- A keybind ID containing `=` is not saved, only kept for the session.

`KeybindSnapshot` adds `Pad`, `PadName`, `DefaultKey`, `DefaultPad`, `HoldSeconds`,
`IsDefault` and `SharedGameActions`.

`GetConflicts(id)` returns the `InputBindingConflict`s of a keybind's sides:

- The game's default controller map for the keybind's context. In the world on foot
  that is RT primary, LT aim, Select tertiary, West reload, place and build, South
  take, interact and use, East back, drop and save, North jump, the left stick run,
  the right stick crouch, the D-pad book, inventory, lighter and utility, the
  bumpers rotate and Start pause. While aiming only the bumpers and Select are idle.
  Outside the world it is the menus' buttons.
- The game's current keyboard bindings, once the title has read them.
- Other keybinds whose contexts can answer at the same moment.

A keybind that deliberately acts as one of the game's own controls on the mod's own
objects can say so. For example, a ship's door works like anything else the game's
Interact works on:

```csharp
InputBindings.ShareGameActions(id, "Take", "Interact", "Use");
```

The names are the game's input actions (the South button's are Take, Interact and
Use) or the rows of its Keys and buttons screen. Neither `GetConflicts` nor the
game's Keys and buttons screen reports a clash between the keybind and those
actions. Clashes with every other game action and keybind are still reported, so
moving Jump onto the same key is still warned about. The list is in
`KeybindSnapshot.SharedGameActions`. Calling again replaces it, and no names clears
it.

A keybind can have its controller button to itself for a while, when the other
keybinds on that button have nothing to do then: a bumper another mod holds for
inspecting a weapon, say, taken while the player swims and the game has put the
weapon away.

```csharp
var handle = InputBindings.TakePadButton(id);   // dispose to hand the button back
```

Until the handle is disposed, keybinds bound to that button alone don't see it
pressed; chords on it still do, and keys are untouched. It follows the keybind's
current button.

Holding both bumpers turns the game's rotate both ways, which cancels, so that chord
is clean in the world. A chord clashes with a keybind on one of its buttons, but not
with another chord that only shares a button. `GameControlsOff` keybinds clash with
nothing of the game's, and with another mod's `GameControlsOff` keybinds only in the
same category, since one seat or device holds the input at a time. The Input
Bindings page marks a clash CHECK and names it. The game's Keys and buttons screen
also warns a controller binding off a keybind's single button.

To move a mod's own controller handling over:

1. Add the pad side to the existing registration call.
2. Replace raw `Gamepad.current[button]` reads with `IsPressed`, or with `ReadState`
   when the mod holds focus.
3. Build prompts from `InputGlyphs` and rebuild them when `Revision` changes.
4. Drop the mod's own key and button settings. Carry a player's saved values over
   once with `SetKey` or `SetPad`, while the keybind is still at its default.

## Console commands and origins

Every provider command is also listed in the console as `<providerId>/<commandId>`.
A console provider can declare a short `ConsolePrefix`, such as `admin` for
`admin/status`. It is used only while no other provider claims the same prefix or
has it as its id. The console views list the short name; the server console and the
pipe also accept the full name.
A provider that implements `IConsoleCommandProvider` receives
`TryInvokeCommand(commandId, invocation, out result)` instead of the argument-free
call. `invocation.Arguments` is the untrusted, trimmed text typed after the command
name (one line, at most 1024 characters), and `invocation.Confirmed` reports an
explicit confirmation for a command that requires one. The registry checks the
provider's current `CommandSnapshot` before every call and refuses an unconfirmed
command that sets `RequiresConfirmation`, so a provider never receives one. The public
`MenuRegistry.TryInvokeProviderCommand` carries no confirmation and can't run those
commands. Arguments sent to a provider without the interface are refused. The Loader's own views invoke on the game
thread, at most four console commands per frame. Results may span several lines;
keep them short.

`invocation.Origin` names the surface the command came from:

| Origin | Who |
|---|---|
| `OtherMod` | another mod, through the public `MenuRegistry.TryInvokeProviderCommand`; also the default value |
| `ModsMenu` | a RUN button in the mods menu, used by this process's local player |
| `InGameConsole` | the in-game console overlay, used by this process's local player |
| `DesktopConsole` | the desktop console or Manager pipe, which admits only the Windows user running the process |
| `ServerConsole` | a dedicated server's own console input |

The local player is the host on a listen server and a client otherwise, so a
provider that runs operator actions should relay client-side requests to the host
and authorize them there. The origin is a label for that policy, not a boundary
against other code in the process, which can do anything a provider can.

On a dedicated server the game's console window and output stay as they are. The
Loader also reads lines from the server's standard input, typed in its window or
written by a hosting panel, and runs them as `ServerConsole` commands. Results print
through the server log: in the server's console window and `LogOutput.log`, but not
on a redirected standard output, so a panel that only captures stdout sees them in
the log file. `help` lists the commands there, and `confirm <command>`
runs one that asks for confirmation. Each game or server process also publishes its
console pipe in `Modstoke/UserData/console-endpoint.json` (`Schema`, `Pipe`,
`ProcessId`, `StartedUtc`) so the Manager or a desktop console can attach; check
that the process is still running before trusting a leftover file. Only the
Windows user who started the game can open the pipe. Other local users can still
write in the game folder, though, so before sending anything a client asks Windows
which process serves the pipe (`GetNamedPipeServerProcessId`) and goes on only if
it is the `ProcessId` the pipe is named for; `ConsoleWire` and the Manager both do.
The pipe uses the same length-prefixed JSON exchange as `ConsoleWire`.

For test runs, a player's game also takes these from the desktop console only:

| Command | Does |
|---|---|
| `game continue [latest\|<slot>]` | From the title screen, continues a single player save (the newest by default). |
| `game new <Normal\|Hard\|HardSurvival\|Peaceful\|Creative\|Custom>` | From the title screen, starts a new single player game. |
| `game inventory open\|close` | Opens or closes the local player's inventory. |
| `game gearpage on\|off\|<page>` | Turns the open inventory to the mod gear page or back, or to a page by number: 0 the game's, 1 mod gear, 2 and up the weapons pages. |
| `game equip <item id>` | Toggles an item in the right hand; an item with a held model goes through `HeldItems.TryEquip`. |
| `game toggle <item id>` | Toggles an item in its own hand, through `HeldItems.TryToggle` for items with a held model. |
| `game unequip left\|right` | Puts away what that hand holds, through `HeldItems.TryPutAway` for items with a held model. |
| `game held` | One line on both hands (current, next and previous item, held instance and its parent, the instance's lossy scale and its pose from the hand bone in metres), the hands' animator item ids, the held items' animator variables, layer 5's weight and activators, the equip state, the items held items will give back and held item counts. |
| `game held animator` | The local animator's non-zero parameters, each layer's weight and state hash, and the components of the held instances, for comparing a held item with its donor. |
| `game give <item id> [count]` | Adds items to the inventory without equipping them; host and single player only. |
| `game remove <item id>` | Removes one of an item from the inventory. |
| `game quit` | Quits without saving. |
| `crafting stock <mod:key>` | Adds a mod recipe's missing ingredients, with the inventory closed. |
| `crafting lay <mod:key>` | With the inventory open, lays the ingredients on the mat as a click does. |
| `crafting try <mod:key>` | As `lay`, then turns the cog. |
| `crafting mat` | What lies on the mat: each item with its count and instance, and the rows of each place. |

`crafting check` works from any console: it asks the mat which recipe each mod
recipe's ingredients would make, and whether its result fits.

`wakeup` also works from any console: where a first death here would wake the
player (the game's own pick and the nearest marker of each kind), the wake-up
groups loaded, and while a wake-up runs, whether it waits for the break-out and
which input and hold time that takes. The game waits for its Open action held
(E or the pad's south button by default) and draws its prompt inside the dark
wake-up scene, so the Loader shows its own on the HUD; when the game finds no
marker at all, the Loader uses the nearest one rather than leave the player in
the death view.

`Modstoke/UserData/held-selftest-next-launch.flag` makes the next launch register
three client-local boxes for testing held models, and is then deleted: 60001
with the GPS tracker's left-hand pose using both hands, 60002 with the radio's,
and 60003, 60001's twin whose hand definition is withheld so that its equips
are refused. `content-catalog-next-launch.flag` adds `heldDonors` to the content
catalog: every equippable item's hand, animator variables, held controller,
render layer and the local player's hand locator for it, with `mapHeldItems`.

`perf.gc [slice <ms> | probe <seconds>]` reads the game's own collector (IL2CPP's):
whether it is incremental, its time slice, its heap and the collections so far.
`slice` sets that slice for the session (0.5 to 50 ms; the game ships 3 ms).
`probe`, while a performance capture runs, leaves a quarter of a megabyte of garbage
on the game's heap each frame for 1 to 300 s under the scope `Perf.GcProbe`, so the
collections it brings on show in the capture. A collection starts with a stop of up
to one slice in whichever call next allocates on that heap, the game's or a mod's,
so it shows in that call's scope. Captures carry `gameHeap` (collections finished,
heap and used bytes, and the change in use) per window and per hitch, beside
`managedDotnet` for the mod runtime.

Captures time a received gameplay packet under `Gameplay.Net` and its kind
(`Gameplay.Net.Hello`, `.Welcome`, `.Value`, `.Ack`, `.Intent`, `.Answer`), a
server's handling of each request as `Gameplay.Net.Intent.<mod>/<name>`, and
each listener of `NpcAwareness.Changed` inside `Npc.Awareness.Changed` as
`Npc.Awareness.Changed.<its class>`.

## Patches that keep throwing

A call into a patched game method whose patch throws gives the game a default value (zero, null or false) in place of
the method's result; the game's own code for that call doesn't run. When a mod's patch on one method has failed 20
times in a run, the Loader takes that mod's patches off that method only and logs which mod, which method and the last
error; the mod's other patches and callbacks carry on. A dedicated server also sends a `patch-removed` event. The
interop logs each method's first five failed calls, then the tenth, hundredth and so on.

The patch is found from the error's stack: the patch method itself, or else the outermost frame from an assembly with
a patch on that method. A transpiler's code runs inside the patched method and can't be told apart, so it stays.

## Log writes off the game thread

A log call never waits on a file or a console. `ManualLogSource.Log*` still formats its line on the calling thread
(where a logged object's `ToString` is safe) and hands it to the Loader's listeners there, but the Loader's own outputs
only queue it: the log file (`LogOutput.log`), the Windows console and the console history the desktop window, the
in-game console and the pipe read. One thread, "Modstoke log writer", writes all three in the order the lines were
queued, so a slow disk, the file's timed flush, a pipe reader holding the history or a console window held by a text
selection stalls only that thread. `ConsoleHub.Append` is queued the same way; a `Read` straight after an append may not
show it yet.

- Nothing is dropped from the queue. A caller waits only when 65,536 lines are still queued. A fatal line is in the file
  before its call returns (the caller waits up to half a second).
- The file keeps itself in bounds; the console and its history still get every line.
  - **Repeats:** a warning or error repeated word for word is written ten times, then at 100, 1000 and so on with its
    count. Unity's own diagnostics stop after three.
  - **Size:** past `[Logging.Disk] MaxFileSizeMB` (64 by default, 0 for no cap) the file's content moves to
    `LogOutput.earlier.log`, replacing the one before, and the log starts again with a line saying so. The next fresh
    start moves that file to `LogOutput.previous.earlier.log`, beside `LogOutput.previous.log`.
- Queued lines are written before the file closes: on quit (the last step of `OnApplicationQuit`), at process exit, on
  an unhandled exception (before the crash report reads the history) and before the Loader ends the process itself.
- `ILogListener`s that mods add still receive every event on the calling thread, as BepInEx promises; one that writes
  to disk or a socket should queue too.
- `log.bench [lines] [per frame] [split]` writes test lines on the game thread and reports what each call cost the
  caller; `split` calls and times each listener on its own. It also prints the writer's counts: lines queued and
  written, writes over 1 ms, the longest write, the deepest queue and how often a caller had to wait. The preloader's
  state file (`logging.writer`) records the same counts when it is written.

On the rig, where the desktop console's executable is missing and every line also goes to the Windows console, one
line a frame cost 0.234 ms on average, 1.37 ms at the 99th percentile and up to 7.2 ms (eight calls over 1 ms in 600)
before; 0.027, 0.097 and 0.29 ms after. Twenty lines a frame: 0.115 ms a line before, 0.002 after. The console write
was the cost (0.22 ms a line, up to 1 ms; the file 0.011, the history 0.003); the writer has since absorbed single
writes of up to 42 ms. Allocation on the caller went from 1138 to 1046 bytes a line.

## Player attachment handles

`ServerWorld.TryCapturePlayerBinding(session, out binding, out status)`
captures the current player attachment for an exact remote session.
`TryCaptureLocalPlayerBinding(out binding, out status)` captures the actual
listen host's local player. Both require the SDK's game thread and a running
server. Dedicated servers have no local-player binding.

Retain the `PlayerHandle` and call
`TryReadPlayerBinding(binding, out snapshot, out status)` for subsequent reads.
The handle retains the native attachment and checks it against the current
player, session and network ID. Normal detach/reattach creates a new attachment,
including when the game reuses a component or network ID. A read retires the
handle and returns `BindingChanged` only when the attachment has provably ended:
the player component was destroyed, Bolt detached or replaced its entity, the
player's session closed, the session or host now resolves to a different attached
player, or Bolt stopped. Later reads cannot rebind a retired handle, and
`binding.IsRetired` stays true; after Bolt stops, reads report `NotServer`. Other
failures, such as a missing player lookup, unavailable session tracking or a
native read exception, return their own status and leave the handle valid; keep it
and read again rather than capturing a new one. Release unused handles so their
retained native objects can be collected.

These APIs add no hooks or gameplay policy. They do not establish permissions,
trusted positions, health or life state. Death, revival or respawn within the
same attachment needs separate handling by the consuming mod. Existing world
snapshot APIs and their behavior are unchanged.

`TryReadPlayerLife(binding, out life, out status)` reads the native `Dying`
field for that same local or remote attachment. It validates the retained
attachment before and after the read and checks that the native player state
has not been replaced. `life.Binding` is the exact input handle;
`RawDyingState` preserves the native value and `LifeState` is `Alive`, `Dying`,
`Dead`, or null for an unknown value. `ObservedAt` is the UTC read completion
time. This additive API requires SDK build 0106.

The observation does not establish health authority or a life-generation token.
A player can die and revive between observations. Travel integrations should
retain the same attachment, check current permissions and life state before
dispatch, and cancel tracking when their world, session or attachment changes.
Later position observations do not acknowledge a native movement request or
prove destination safety. `QueueSpawnAssignment` retains its existing queued
and uncertain-send semantics; this API adds no teleport or retry behavior.
`QueueRelocation` (below) is the variant that watches for arrival.

## Session status and joined players

`ServerSession.Status` is `Current`, `Paused` or `Closed`. Session tracking
suspends itself for a frame or two when one of its callbacks fails, then
recovers; during that window open handles read `Paused` and `IsCurrent` is
false. Treat only `Closed` as the player having left: hold leases, seats and
pilots while `Paused`. A client that disconnects during a pause closes its handle
at once, and a tracking failure that repeats until the next server start reads
`Closed` too. `ServerSessions.Sessions` is empty while tracking is unavailable,
as before. Each recovery logs how long tracking was paused, how many paused
sessions it kept and how many it closed because they left meanwhile.

`ServerSessions.PlayerJoined` is queued once per session when the client's
character first attaches on the host, after `Opened` and the client's world
load (often 10 to 15 seconds). On a host that checks clients, the enrollment
gate holds a client's game traffic until it is admitted, so the character cannot
attach earlier. `PlayerLeft` is queued just before `Closed` for a joined session.
`ServerSessions.Players` lists joined clients in join order, and
`ServerSession.Player` is that client's `ServerPlayer` once joined. A
`ServerPlayer` carries the `Session`, `JoinedAt`, `JoinDelay` (session open to
attach) and `Binding`, the latest `PlayerHandle`; if the game replaces the
character the host captures the new attachment within about a second. The
listen host's own player is not included. Subscribe, then read `Players` for
clients that joined before the mod loaded. Keep loss-tolerant handshakes
retrying on their own; the event replaces polling for the binding, not a
client's hello. The host log gets `Player joined on connection N, X s after
connecting` and `Player left from connection N after X s`.

## Connection quality

`ConnectionQuality` reads how each Bolt connection is doing, on the game thread.
A `LinkQuality` carries `RoundTripMs` (the transport's smoothed round trip),
`Loss` (the share of sent packets Bolt reported lost over the last five seconds,
0 until at least 20 went out) and `QuietMs` (time since anything arrived).
`Poor` is true at 250 ms or more, 5% loss or more, or a second of silence.

- `TryReadServer` is a client's own link to its server; `TryRead(ServerSession)`
  is a client's link as the host sees it.
- `TryReadShared(steamId)` is another player's link as a Modstoke host last
  shared it, a few seconds old at most, with `QuietMs` 0. Clients ask for it in
  their notice hello (`PingVersion` 1); the host answers in its ack and then sends
  a small `pings` frame only when the list changed, at most every 3 s. Older
  hosts and clients never write or ask for it, and vanilla clients never get one.
- `Health` is the client's verdict on its link: `Offline`, `Good`, `HighPing`,
  `PacketLoss` or `Interrupted`. Each holds with hysteresis: high ping after 3 s
  at 250 ms or more, cleared after 5 s at 200 ms or less; packet loss after 2 s
  at 5% or more, cleared after 5 s at 2% or less; interrupted once nothing has
  arrived for a second, cleared after 1.5 s of steady traffic.
  `HealthChanged` runs when it changes. The HUD's connection warning follows it.

The dedicated server's `players` command reports `lossPct` and `quietMs` beside
`pingMs`.

## Game sounds

`GameSounds` reads the game's own FMOD on the game thread: the events in the
banks loaded now, and which of them are playing within earshot. It calls the
game's `fmodstudio.dll` directly, so a poll makes no garbage and costs a few
native calls for each event with a sound playing.

- `Events` lists every event as a `GameSoundEvent`: its `Path` (such as
  `event:/SotF Events/Virginia Foots/virginia_foots_grass_walk`), `Is3D`,
  `OneShot` and `MaximumDistance`. `Version` goes up when the banks change, so
  a mod picks its events again.
- `Listen(events, heard, floor)` adds a `HeardSound` (event, instance,
  position, `Audibility`) for each playing instance above `floor`, 0.01 by
  default. Silent, virtual and stopping instances are left out. `Listener()` is
  where the player hears from: the camera, which carries the game's listener.
- `TryPlay(path, position)` plays one of the game's events once at a place in
  the world, on this machine only; false (with one warning in the log) when the
  event can't be played. `TryPlay(path, position, volume)` plays it at a level
  from 0 to 1 of its own: the game's one-shot takes a volume and never sets it,
  so this one starts the event's instance itself.
- `Available` is false when the game's FMOD can't be read; `Problem` says why.
- `SetOutput(mono, balance)` sets the game's output mix through its master
  channel group, which mixes in 7.1.4 (12 channels) whatever the speakers are
  and is folded to them afterwards. Mono gives each left and right pair their
  average; the balance (-1 left to 1 right) folds the centre into the front
  pair and turns one side down, and the LFE drops to the two sides' mean. The
  layout's width is read off the group's meter, as the game sets no matrix
  there; FMOD's own is put back when both are off, and the mix is checked once
  a second in case FMOD starts over. `OutputAvailable` says whether it can be
  reached.
- `Travel` lets distant sounds reach the player as late as sound in air would
  (343 m/s): a shot 170 m away is heard half a second after its flash, thunder
  seconds after the lightning. Every placed one-shot the game plays on this
  machine goes through `FMOD_StudioSystem.PlayOneShot`, after the copy for
  other players has been sent; a postfix there starts each 3D event more than
  30 m from the listener (and within its reach) paused, and lets it go once
  distance / 343 s of game time has passed, at most 15 s. The game keeps its
  handle, so it can still stop or read the sound; a paused or slowed world
  holds its sounds with it. Other players hear each sound by their own
  distance. Off until a mod turns it on; `TravelAvailable` is false when the
  hook failed. `Listen` leaves paused instances out, so captions arrive with
  the sound. Distant footsteps are held too (about 0.13 s at 45 m), as they
  would be.

The game's gun reports already change with distance: each fire event has an
FMOD distance parameter (`Pistol Distance` 0-180 m, `RifleDistance` and
`Revolver Distance` 0-150 m, the shotgun's `Distance` 0-120 m) that blends its
close, mid and far layers. What they lacked was the travel time.

The console's `sounds` lists the banks. `sounds events [text]` writes every
path to `UserData\Diagnostics`, and `sounds heard [seconds]` records each new
sound heard, with its distance and bearing, to `game-sounds-heard.txt` there.
`sounds about <text>` prints the matching events' reach, length, parameters
(name, kind, range) and user properties. `sounds output [mono|stereo
[balance]]` sets the mix and prints the speaker mode, the matrix and each
channel's level from the master's meter; `sounds output record [seconds]`
writes each channel's level 20 times a second to `game-sounds-levels.txt`,
with a mark line where `sounds travel test` plays. `sounds travel [on | off |
trace on|off | test <text> [metres]]` shows the counts (seen, held, let go,
waiting, the longest), switches it until a setting sets it again, logs each
hold and release, or plays the first matching placed one-shot straight ahead.
Measured with the recorder: a rifle report 100 m ahead reached the speakers
0.13 s after the call with travel off and 0.37 s with it on, for a 0.29 s
hold sampled every 0.05 s.

Modstoke Combat turns `Travel` on with its Sound travel option (Combat
feedback, on by default).

Modstoke Accessibility builds its sound captions and direction marks on it,
and its Mono audio and Balance settings on `SetOutput`. Its
`SoundRules` table maps parts of a path to a caption, a tone and how long the
caption holds; the first match wins. It listens 10 times a second, at about
0.3 ms a listen beside a cannibal village in testing.

## Controller haptics

`Haptics` (namespace `Modstoke.Sons`) owns the pad's two motors. It takes over the game's
`InputSystem.Rumble`, both the named profiles and the flat levels, so every rumble the game asks
for (gunfire, hits, death, camera shakes) and every one a mod plays goes through one mixer instead
of the game's one-at-a-time worker, which cut each rumble off with the next.

- `Play(pulse, scale, delay, name)` plays a `HapticPulse(Low, High, Seconds, Hold)`: Low is the
  heavy motor, felt as weight, High the light quick one, felt as a crack. Each holds its level for
  `Hold` seconds and eases out to nothing by `Seconds`.
- `PlayGame(profile, stretch, low, high, delay)` plays one of the game's profiles by name, its time
  stretched and each motor scaled; false when there is none. `TryDescribe` gives a profile's length
  and each motor's peak. The game has seven: `Test`, `FireGun` (0.3 s), `FireShotgun` (0.5 s),
  `PlayerHitSmall`, `PlayerHitMed`, `PlayerHitLarge` and `PlayerDeath`.
- `GameRumbleRequested` is raised with a `GameRumble` (`Id`, `Kind`, `Handled`) before each rumble
  the game asks for plays. `Kind` is `Fire` for the held gun's fire rumble. A handler that plays its
  own sets `Handled` and the game's is dropped.
- The mixer takes each motor's highest pulse every frame and sets the motors only on a change.
  `Strength` (0 to 1) scales everything, the game's rumbles included; Modstoke Accessibility sets it
  from its Controller vibration slider. The game's own Rumble setting off stops everything, and so
  does a game in the background or input from the keyboard and mouse. `Felt` says whether a pulse
  would be felt now; `Stop()` ends them all.
- If the mixer fails it stops the motors, logs once and hands rumble back to the game.

Modstoke Combat gives each gun class its own fire: a light crack and the slide's knock for a
pistol, one heavy buck from a revolver, a deep shove from the shotgun, a strong push from a rifle,
a snap from the crossbow and a twang from a bow, scaled by the kick the attachments leave. Each
round or magazine seated ticks, a trigger that fires nothing clicks (`WeaponHandling.DryFired`),
a pump or bolt slides and knocks in the hand that works it (`WeaponHandling.ActionWorked`), and a
held breath is felt as a heartbeat that quickens as the breath runs out.

The `input.rumble` console command reads it: `status`, `profiles`, `curve <profile>` (sampled),
`trace on|off` (each rumble and each motor level in the log), `play <profile> [stretch]`,
`pulse <low> <high> <seconds> [hold]` and `stop`. `pad on` is a test switch that reads the input as
a pad's and keeps mixing with the game in the background, where Unity holds a pad's motors still.

## Movement grants

`ServerMovementGrants` records which host mod is moving or carrying a player,
so movement checks read the reason by player instead of guessing from
positions. Only host code opens grants, on the SDK's game thread:

```csharp
var status = ServerMovementGrants.TryOpen(binding, MovementGrantKind.Seat, "Spacecraft", "crew seat",
    TimeSpan.FromSeconds(5), out var grant, anchor: () => SeatPosition(seat), anchorTolerance: 2.5f);
// every second while seated
grant.Renew(TimeSpan.FromSeconds(5));
// on leaving the seat
grant.Close();
```

Kinds are `Seat` (the anchor is the seat on a moving carrier), `Flight`,
`Teleport` (the anchor is the destination) and `RegionChange` (orbit, a station
or another place the island's ground and water rules do not describe). The
anchor is called on the game thread when a check needs it and returns where the
player should be now, or null when unknown; `MaxSpeed` is an optional envelope
in metres per second. Renew with a lifetime of a few seconds every second rather
than reopening: a long host frame then never ends a ride, and a mod that stops
renewing has its grant end as `Expired`. Grants also end as `PlayerLeft`,
`PlayerReplaced` (the handle retired) or `ServerStopped`. At most eight grants
are open per player.

`TryRead(binding, out grant)` returns the most recent open grant for that player,
otherwise the latest one closed within `SettleTime` (five seconds), without
allocating, and `Read(binding)` returns them all in a new list. A player can
hold a seat and a relocation at once, so a check that needs every reason reads
them all. `grant.Check(position)` compares a host-side position with the anchor
and answers `Inside`, `Outside` or `Unknown`. What the answer means depends on
the kind:

- `Seat`, `Flight` and `RegionChange`: treat the open grant as the movement
  mode and the settle window as a reason to re-baseline. An `Outside` or
  `Unknown` answer is uncertain evidence and never a violation.
- `Teleport`: the grant explains only an `Inside` sample, the arrival at the
  destination, open or settling. Any other sample gets the usual rules, so a
  client that ignores a relocation gains no exemption from it.

Positions are host-side. The host's copy of a remote player, which
`ServerWorld` pose reads return, comes from position replication and carries
height in a band from about -1024 to 1073 m, so a player above it (in orbit,
say) shows up with the height wrapped into the band. `Check` compares
directly, so pass it a position in the frame the anchor uses; a check that
reads the host's copy should compare an anchor above the band modulo its
2097.152 m span. Relocation arrival compares the host's copy with the
destination directly, so relocate only to destinations inside the band.

Expiry and the settle window run on the monotonic clock; `OpenedAt`,
`ExpiresAt` and `ClosedAt` are for display. `Opened` and `Closed` are raised on
the game thread, and the host log records each open and end with owner, kind,
reason and duration.

`ServerPlayerSpawns.QueueRelocation(binding, position, rotation, owner, reason,
out relocation)` queues the same spawn assignment as `QueueSpawnAssignment`
under a `Teleport` grant. The grant ends as `Arrived` once the host's own copy
of the player is within `arrivalRadius` (five metres by default) of the
destination, or as `TimedOut` after `timeout` (15 seconds by default). Arrival
comes from position replication, so it works for vanilla clients and trusts the
client no further than replication does. Until the player arrives, movement
checks keep judging them as usual. A `TimedOut` relocation is context, not
proof: the client may be slow or may have ignored the move, so it never adds a
strike by itself, and a later violation may queue a new correction. The log
reads `Relocating connection N to (x, y, z) ...`, then `Relocation of
connection N arrived X s after it was sent, D m from the destination` or a
warning that it was not seen to arrive, with the last distance. A
`SendUncertain` assignment keeps its grant.

## Session content sharing

`ContentAgreement.Sharing` tells a mod how far this process's networked content
(items in a reserved networked range, their pickups and weapon mods) reaches in
the current session. Read it on the game thread:

- `Offline`: no multiplayer session.
- `Shared`: the mod check runs and the server refuses players who don't take
  part, so every player has this content. `PeersShareContent` is true.
- `Checking`: joining, and the check with the server has not finished.
- `VanillaAllowed`: the server checks Modstoke players but lets in players
  without mods (`allowVanillaClients`).
- `ServerLacksContent`: the joined server declared no mod content, a vanilla
  server among them.
- `Unchecked`: no check runs in this session, or it failed.

`CanUseNetworkedContent` is true for `Offline` and `Shared`. Anything else means
a peer may lack the items, so a mod should keep them on this machine: refuse a
drop, a craft or an attachment others would see, and say why with
`DescribeSharing()`, a localized line for the player ("" when sharing is fine).
The SDK already applies the policy to held mod items, the weapon mod hashes in
a held weapon's state and mod loot in the container tables.

A joining client can receive the host's world before its own networked items
exist: the game loads its world outside Bolt's scene loading, so nothing holds
replication back. Register networked items as soon as
`RuntimeRegistrationReady` is true and retry on `*-not-ready` a few times a
second, so they are there as early as the game allows.

## Held weapon mods

A weapon's mods reach other players through the owner's player state
(`HeldItemsWeaponMods`), which the game writes only when the weapon goes into
the hand. `WeaponAttachments.TryAttach` and `TryDetach` on the weapon in hand
now write it at once, and every Loader redraws another player's rifle when that
list stops matching what it shows: after such a change, and after a mod reaches
its catalog later than the rifle was drawn (each registration looks up rifles
already drawn). Mod hashes stay out of the list
while `PeersShareContent` is false, so a vanilla peer never gets a mod it
can't resolve. The owner logs `Other players now see item N with weapon mods
...`, a viewer `Another player's item N now shows ...`.

`ServerWorld.TryReadHeldWeaponMods(binding, weaponItemId, out held, out
modHashes, out status)` copies that list on the server game thread for one
player and weapon item: `held` says whether the item is in the player's
`HeldItems`, and the hashes compare with `WeaponAttachments.HashOf(modId,
key)`. It works on dedicated servers, which draw no rifles. The owner's game
writes the list, so treat it as what other players are shown, not proof.

## SDK packets in multiplayer

- A client whose server negotiates holds its SDK packets until that server
  admits it, up to 32 (the oldest are dropped first), and sends them on
  admission: `Sent N SDK packets held until the server admitted this client,
  X ms after the first`. A host therefore no longer drops a joining client's
  hellos. `ClientEnrollment.SendsHeld` is true while this happens, so a mod
  that gives up on a silent host can leave held requests out of its count.
- The host sends SDK packets, broadcast and targeted alike, only to clients
  that have shown a loader: enrollment, a notices hello or an SDK packet of
  their own. Until then it keeps that client's latest 32 and sends them once it
  shows one, which a Modstoke client does within a second or so of connecting
  (`Holding SDK packets for connection N until it shows a Modstoke Loader`,
  then `Connection N showed a Modstoke Loader X ms after its first held SDK
  packet; sent it K held`). After 30 silent seconds it drops them and sends
  that client nothing more until it sends an SDK packet itself. A RedLoader
  client whose mods only listen to the host therefore gets no host packets.
- A `NetEvent` in a Modstoke mod that does not override `AllowClientRelay` is
  no longer relayed from one client to others through the host. The host still
  reads such a packet sent to `Everyone` or `Others` itself, as before; one sent
  to `AllClients` or a single client is dropped. RedLoader and SonsSdk mods keep
  the old default. The host logs the first relay it refuses for that reason per
  event.
- The host gives each client 600 SDK packets a second with bursts of 1200 and
  drops the rest before any mod reads them, logging at most every 10 seconds
  per connection. `ClientTrafficSignals.OverBudgetSdkPackets` counts the drops
  as evidence only. A packet the host relays costs the sending client one more
  for each client it goes to. A relay the remaining allowance can't cover goes
  to no one and counts as one drop, so every recipient sees the same relays.
- A relayed packet reaches the other clients from the host's connection, so on
  its own it reads like one the host sent. While a `NetEvent`'s `Read` runs on a
  client, `Packets.RelayedFrom` holds the Steam ID of the player whose packet
  the host relayed, and 0 for one the host sent itself. A Modstoke host names
  the sender only to Modstoke clients it admitted (enrollment capability bit
  17); RedLoader clients and older Loaders get the packet unchanged, and any
  other host relays without saying, so there 0 proves nothing. On the host it
  is always 0: `fromConnection` is the sender.
- `PacketPayloads.Read` throws `EndOfStreamException` when the packet holds
  fewer bytes past its position than asked for, instead of filling the rest
  from whatever an earlier packet left in the buffer.
- An SDK packet must fit one datagram: the socket's datagram size less the
  transport's own header. Sending a larger one throws an `ArgumentException`
  naming both sizes, and nothing is sent, instead of failing inside the native
  transport.

Server SDK failures (a policy handler that throws, a read or a send that fails)
now go through the same reporter as the networking layer: the first failure of
each kind is logged with its stack, later ones are counted and summed up at most
once a minute.

## Current Locator Records

`Modstoke.Sons.LocatorRecordReads.TryBeginObserving` returns an
`LocatorRecordObserver` lease. Acquire it on the loader's game thread
and retain it while observations are needed. Disposing one lease does not stop
other observers. Disposal is allowed from any thread; activation and reads are
game-thread operations.

The shared index advances by at most 256 group/record steps per update while a
lease is active. It visits grouped, world-ID ungrouped and ordinary ungrouped
records, deduplicates repeated group objects, and preserves matching records at
different indexes. It retains managed keys and numeric addresses, not native
wrappers. Scene/world changes, unavailable managers/caches, and observed root or
list changes discard the index. These are observable invalidations, not an
exhaustive native mutation or lifetime certificate.

`observer.TryRead(locatorId, out page, out status, maxRecords: 1)` reads a bounded
page without scanning the world. `maxRecords` accepts 1 through 16 and defaults
to 8. Follow `page.NextCursor` with `TryReadNext` to inspect additional indexed
matches, preferably across updates when many matches are present. `Changed`
means the cursor's generation or roots changed; restart with `TryRead`. Empty
building pages are normal. A completed pass remains available during the next
incremental pass, but every returned record is reacquired and checked again.

Keys preserve the native 12 bytes, represented as a GUID with its final four
bytes zeroed. Each record reports its own observation time and status. Reads
check current membership, key bytes, list bounds, stored pose and data-slot
references. Missing or misaligned lists remain unavailable; detected mutations
return changed records without stale pose or candidate values. Stored root pose
is not an active object's or falling tree's world pose.

`CurrentCacheSlotOnly` provenance means exactly that: the data reference was in
the current cache slot. It does not establish what was originally serialized or
used when the record was initialized. `IsTree` follows the native `Trees`
classification; `SmallTree` is separate. Each LOD's prefab observation follows
its current root swapper, cut prefab, descendant managers and fractured-object
Bolt entity. Traversal inspects at most 128 transform nodes per LOD, using the
first manager component on each object. Candidate IDs are raw prefab IDs, before
sender-side wire transformations. Missing paths, limits, failures and changed
references have explicit issue flags. No prefabs are instantiated or modified.

All snapshots are managed copies. `CoverageIsAuthoritative` is always false.
`PassCompleted`, `IndexedMatchCount`, apparent uniqueness, an empty candidate set
or a mismatch cannot establish absence, historical identity, legitimate cutting
or a reason to reject a player. Referenced objects can change without updating
list versions; these reads are not atomic. The service adds no enforcement and
requires no client extension. Runtime behavior and frame cost remain unverified.

## Map Layers

`Modstoke.Sons.MapLayers` lets a Modstoke mod publish what it puts in the world
for the hosting panel's 3D island map. The mod is named by its manifest ID and
must have started; the layer carries that manifest's version.

- `TryRegisterModel(modId, modelId, root, out status)` exports the meshes under a
  `GameObject` in its local space, merged into one primitive per material. A
  `Mesh` with its materials, or a list of `MapSurface` built by the mod, also
  works. Unity objects are read on the game thread; surfaces on any thread.
- `TryRegisterSavedModel(modId, modelId, out status)` reuses a model this mod
  version exported in an earlier session, so the mod can skip building it.
- `TrySetPlacement(modId, placement, out status)` and `RemovePlacement` place a
  registered model in Unity world space.
- `TrySetTerrainPatch(modId, patchId, surfaces, out status)` and
  `RemoveTerrainPatch` replace edited ground with a world-space mesh.
- `RemoveLayer(modId)` withdraws everything at shutdown.

Expected rejections return false with a `MapLayerStatus`. IDs use lowercase
letters, digits, `_`, `-` and `.`, as the panel serves them. Only meshes and
textures created at runtime are exported: Unity gives objects loaded from game
or bundle files positive instance IDs, and those are skipped, so the game's own
assets never leave the server. Base-colour textures are kept when readable and
at most 2048 px.

Files go under the loader's `UserData/map/` (`Modstoke/UserData`, or
`OpenACAI/UserData` until Bootstrap has moved an older install). Nothing is
written per frame. A world load schedules a write after 20 s, a world save one
straight away and a change one after 10 s; writes run on a worker thread, stay
30 s apart and replace every file atomically, layers.json last. Multiplayer
clients never write. With nothing registered, layers.json still appears with an
empty `layers` array.

```json
{
  "version": 1,
  "written": "2026-11-08T14:20:31.512Z",
  "layers": [
    {
      "mod": "modstoke.client",
      "version": "0.2.31",
      "models": [
        { "id": "drone", "file": "models/modstoke.client/drone.glb",
          "bounds": [-0.31, -0.225, -0.29, 0.31, 0.06, 0.27] }
      ],
      "placements": "placements/modstoke.client.json",
      "terrain": []
    }
  ]
}
```

Folders use the lowercased manifest ID. Models are binary glTF 2.0 in metres:
positions, normals, optional UVs, vertex colours and base-colour textures, and
indices, 16-bit where possible, with exact duplicate vertices merged. Each
material has a linear `baseColorFactor`, metallic and roughness. Unity's
left-handed space is converted to glTF's right-handed one by negating Z and
reversing the winding. A model is written once per mod version. `bounds` are
`[minX, minY, minZ, maxX, maxY, maxZ]` in the GLB's own glTF space.

Placements stay in Unity world space; the panel applies the conversion, so a
position `(x, y, z)` becomes `(x, y, -z)` and a rotation `(x, y, z, w)` becomes
`(-x, -y, z, w)`:

```json
[
  { "id": "drone-3f2a9c0d4b1e4f6a8c7d2e1f0a9b8c7d", "model": "drone",
    "position": [512.4, 38.2, -1204.7], "rotation": [0, 0.3827, 0, 0.9239],
    "scale": [1, 1, 1], "label": "Survey drone", "kind": "drone" }
]
```

A placement that moved less than 10 cm and turned less than about two degrees
is not rewritten. Terrain patches are world-space GLBs plus a footprint PNG:
8-bit greyscale, 1 m per pixel over the patch's X and Z bounds, column 0 at the
west edge and row 0 at the north edge (lowest glTF Z). White pixels are those
whose centre the patch covers seen from above; the panel hides the base terrain
there. Patches may be at most 1024 m on a side. Placements and patches belong to
the current world and are cleared when another world loads; models stay
registered.

## Structure Activation And Debug Commands

`ServerInteractions` exposes three synchronous server callbacks:
`ActivatingItemPlatingStructure`, `ActivatingArtifactStructure` and
`ExecutingDebugCommand`. They precede the corresponding `CoopServerCallbacks`
receivers. `State.ItemPlatingStatus`, `ArtifactStatus` and `DebugCommandStatus`
report hook registration independently, with details, under
`openacai.sons.serverInteractions`. No client extension is required.

Requests inherit `InteractionRequest`: immediate source connection
ID, exact source-session handle when available, event-time registered Steam ID,
receipt time and callback-only `Reject()`. These observations do not establish
permission or successful execution. No native event, connection or entity is
retained by the request; the session handle retains its existing live semantics.

Both activation requests provide the raw `RequestedTargetNetworkId`, including
zero, and a non-null `TargetDescription`. The description independently records
the original getter, type-name and unmodified text outcomes. A readable managed
null differs from a failed getter; type/text failures remain unknown. Descriptions
are not entity identity or ownership. Artifact `RequestedActivate` is nullable:
the game reads it only after finding a live component, so an observation failure
does not become a new prerequisite for native handling.

Debug requests copy `Input` and `Input2` without normalization, each with a
separate read-success flag. Null can be a successful read. The raw lowercase
`target` network ID is optional and does not resolve a live entity. Native code
reads no payload when its console is absent; failed optional reads therefore
remain observations rather than an SDK command rule. Native method dispatch and
component behavior are unchanged when the request is allowed.

No subscribers means no payload reads or policy decisions. Client receivers and
already skipped originals remain untouched. A subscribed wrong-thread call,
required context failure or handler exception skips this receiver. `Reject()`
is irreversible and returns false after dispatch or on another thread. It does
not undo prior actions, refund resources, suppress unrelated listeners or prove
that a requested effect occurred. The SDK supplies no command allowlist, role,
range, resource or ownership policy. Live handling remains unverified.

## Zipline And Glider Policy

`ServerTransports.AttachingZiplineItem` and `HandlingGlider` run
synchronously before the server's `CoopServerCallbacks.OnEvent` receivers for
`AttachItemToZiplineEvent` and `PickupGlider`. `State.ZiplineStatus` and
`State.GliderStatus` independently report registration under
`openacai.sons.serverTransports`; they do not prove handling or enforcement.
No client extension is required.

Both requests inherit `TransportRequest`: immediate connection ID,
source-session handle when available, event-time game-registered Steam ID,
receipt time and callback-only `Reject()`. No native event or entity is retained.
These copies do not establish permission, ownership or a completed world change.

`ZiplineItemRequest` contains the raw `RequestedZiplineNetworkId`,
including zero, without resolving an entity or component. `RequestedItemId`,
`RequestedPosition` and `RequestedDirection` are nullable observations: null
means the individual read failed, not zero. Native handling reads those fields
only after finding a zipline component, so failed observations do not add an SDK
rejection rule. Values are not validated or normalized.

`GliderRequest.IsDrop` selects the native branch. Drop requires
`RequestedPrefabId`, `RequestedDropPosition` and `RequestedDropRotation`; pickup
requires `RequestedTargetNetworkId`. Those properties are nullable because reads
on the other branch are optional. `RequestedTargetVelocity` is always optional:
native drop reads it after instantiation and passes it to `AddForce`, then uses
its magnitude to select temporary drag. It is not measured velocity or a direct
velocity assignment. Pickup's native live/attached/local-owner checks remain
downstream; local ownership is not proof that the sender owns the entity.

`PrefabDescription` and `TargetEntityDescription` are non-null managed snapshots.
Each has `ValueReadSucceeded`, `IsNull`, `TypeName`, `TypeNameReadSucceeded`,
`Text` and `TextReadSucceeded`. A successful getter returning managed null is
distinct from an unreadable getter; `IsNull` is meaningful only when
`ValueReadSucceeded`. Type and unmodified `ToString` results are captured
independently. Text may successfully be null. Description failures remain
unknown and do not by themselves reject a request; neither text nor a raw
prefab ID establishes an item identity.

Without subscribers, native handling is unchanged. Client receivers and an
already skipped original are left alone. A subscribed wrong-thread callback,
required capture failure or handler exception skips only this receiver.
`Reject()` is irreversible and returns false after dispatch or on another
thread. It does not roll back prior actions, refund items, free event storage or
skip downstream validation when a request is allowed. The SDK adds no distance,
prefab, item or force limits. Live callback and gameplay acceptance remain open.

## World-Placement Policy

`ServerWorldPlacements.PlacingDryingFood` and `DroppingActor` run
synchronously before the server's `CoopServerCallbacks.OnEvent(PlaceDryingFood)`
and `OnEvent(DropVailActorEvent)` bodies. They provide typed
`DryingFoodPlacementRequest` and `ActorDropRequest`
copies. `State.DryingFoodStatus` and `State.ActorDropStatus` independently report
registration, not successful handling or enforcement. The state is also published
under `openacai.sons.serverWorldPlacements`. No client extension is required.

Both requests inherit `WorldPlacementRequest`: immediate transport
ID, exact source-session handle when available, event-time game-registered Steam
ID, requested position and rotation, receipt time and a synchronous `Reject()`
decision. Coordinates and rotations are not validated or normalized. These
observations do not establish ownership, permission or a completed world change.

Drying-food requests include the raw `RequestedPrefabId` and independently read
`RequestedPrefabIdTypeName` and `RequestedPrefabIdText`, each with its own
`ReadSucceeded` flag. These preserve the boxed prefab value's managed type name
and native `ToString` result for diagnostics; they are not item identity evidence.
Optional `RequestedParentNetworkId` is copied from the serialized ID without
resolving a live entity, and `RequestedDecayState` is the raw integer. Null means
that optional read failed; a zero parent ID remains zero. The inspected native
receiver uses prefab and pose only, ignoring parent and decay. Description or
optional-field failures remain unknown and do not by themselves reject a request.

Actor-drop requests include raw integer `RequestedTypeId`, `RequestedVariationId`,
`RequestedState` and `RequestedAreaMask`. The SDK adds no accepted-value lists or
distance limits. When allowed, the original receiver still performs its native
three-metre source-position check, type check and actor-spawn logic. Subscriber
approval is not a way to bypass those downstream checks.

Without subscribers, native handling is unchanged. Client handling and callbacks
already skipped by another prefix are left alone. A subscribed server callback
on the wrong thread, a required capture failure or a handler exception skips
only this receiver. `Reject()` is irreversible and returns false after dispatch
or on another thread. It does not undo earlier world or inventory changes, refund
items, free native event storage or suppress other listeners. No event or entity
wrapper is retained in these request copies.

## Actor-Item Policy

`ServerActorItems.Giving` and `Requesting` run synchronously before
the server's `CoopServerCallbacks.OnEvent(PlayerGiveActorItem)` and
`OnEvent(PlayerRequestActorItem)` bodies. Both expose an
`ActorItemRequest`; `Operation` distinguishes `Give` from `Request`.
`State.GiveStatus` and `State.RequestStatus` independently report hook
registration, not successful enforcement. Without subscribers, native handling
is unchanged. Client receivers are not subject to these policies.

The request copies the immediate transport source, source session,
game-registered Steam ID, raw `RequestedActorNetworkId`, `RequestedItemId` and
`RequestedAmount`. Zero and unresolved actor IDs are retained. These fields do
not establish ownership, distance, original authorship across relays or a
completed inventory transfer. `RequestedAmount` is the unmodified payload, not
a verified returned quantity. The mapped request-back receiver ignores that
amount and replies with one item. Its reply retains the request's raw item ID
but carries the returned item's token, so outfit replies can have different
raw and token item IDs. Neither field alone proves a successful transfer.

Give requests also include `HasItemInstanceToken`, nullable
`RequestedInstanceItemId`, and `RequestedItemInstanceTypeName` /
`RequestedItemInstanceText`, each description with its own `ReadSucceeded`
flag. Descriptions refer to the protocol wrapper, not its nested item instance.
Their managed-null and independent type/text semantics match item-grant
diagnostics below. The token getter and contained item-ID reads are required;
optional description failures remain unknown and do not reject a request.
Request-back events have no token field, so these properties remain false or
null. No native event, entity or token wrapper is retained by the request.

`Reject()` skips only this receiver, including its actor changes and replies.
It does not refund an item, undo earlier client inventory changes or suppress
other listeners. Native dispatch retains event-storage ownership. Decisions
are sticky and valid only during the synchronous callback on its dispatch
thread. With a subscriber, required context-read failures and handler
exceptions reject the callback. The SDK imposes no quantity, distance or
permission rule, and it requires no client extension. Live multiplayer
behavior remains unverified.

## Pickup And Loot Policy

`ServerPickups.Destroying` and `Disabling` run synchronously before
the server's `CoopPlayerCallbacks.OnEvent(DestroyPickUp)` and
`OnEvent(DisablePickup)` bodies. Their separate `State.DestroyStatus` and
`State.DisableStatus` values report hook registration, not successful enforcement.
Without subscribers, native handling is unchanged. Client receivers are not
subject to these policies.

Both typed requests copy the immediate transport source, source session,
game-registered Steam ID and raw `RequestedPickupNetworkId`, including zero or
unresolved IDs. `PickupDestroyRequest` also exposes
`ClaimedPlayerNetworkId`, `RequestedItemId`, `RequestedSiblingId` and
`RequestedFakeDrop`. `RequestedSiblingId` copies the game's `SibblingId` field.
`PickupDisableRequest.RequestedNum` is a sibling index, not quantity;
that event has no player field. These are unvalidated payload values, not proof
of ownership, distance or original authorship across forwarding.

Destroy requests copy pickup and claimed-player type names and text through
`RequestedPickupEntityTypeName` / `RequestedPickupEntityText` and
`ClaimedPlayerEntityTypeName` / `ClaimedPlayerEntityText`, each with its own
`ReadSucceeded` flag. Their managed-null and independent type/text semantics
match the item-drop diagnostics below. Optional description failures remain
unknown and do not reject a request.

Pickup `Reject()` skips only that receiver's body, including its cleanup or
forwarding. It does not undo earlier local inventory grants or stop other
listeners. Native dispatch retains event-storage ownership. Forwarded destroy
events can omit the claimed player and other original fields; missing values
alone do not establish spoofing.

`ServerLootSpawns.Receiving` instead runs before Bolt dispatch can
forward an exact native `SpawnLootItemEvent`. Its managed snapshot includes
source context, raw routing mode and destination IDs, plus `RequestedItemId`,
`RequestedPosition`, `RequestedRotation` and `RequestedDynamic`. There is no
quantity or spawned-object identity field. Server-local sends are included with
a null source and are allowed by default; no host-only rule is imposed by the
SDK. Rejection stops this dispatch and releases its unforwarded storage once.
It cannot undo a host-local spawn that preceded replication.

For both services, `Reject()` is sticky and only valid during the synchronous
callback on its dispatch thread. With an active subscriber, required context
read failures or handler exceptions reject the operation. Requests retain no
native payload wrappers; session metadata may change later. Live multiplayer
behavior remains unverified.

## Item-Grant Diagnostics

For `Operation.Add`, `ServerInventory.Receiving` requests include
`RequestedItemInstanceTypeName` / `RequestedItemInstanceText` and
`RequestedPlayerTypeName` / `RequestedPlayerText`, each with a corresponding
`ReadSucceeded` flag. The item description refers to the `PlayerAddItem`
protocol token, not its nested item instance. The player description refers to
the payload's resolved player wrapper, not the transport source.

Descriptions follow the managed-null and independent type/text semantics below.
Optional description failures do not reject dispatch. The existing required
`ItemInstance` getter, token identity and item-ID reads remain required; token
descriptions reuse that wrapper. The additional `Player` getter is optional.
For `Operation.Remove`, all four strings are null and their flags are false
because those fields do not apply.

These copied strings are unmodified and untrusted. They establish neither
ownership nor authenticated identity, and no native wrapper is retained.
Existing routing, rejection and storage-release behavior is unchanged.

## Item-Drop Diagnostics

`ServerItemDrops.Receiving` exposes copied request data before the
native server callback runs. `Handled` exposes a separate entry snapshot and
correlated factory results. Neither hook proves inventory ownership, successful
replication or permission to remove an entity.

Both `ItemDropRequest` and `ItemDropSource` include:

- `RequestedItemInstanceTypeName` and `RequestedItemInstanceText`
- `RequestedPreSpawnedTypeName` and `RequestedPreSpawnedText`

Each string has a corresponding `ReadSucceeded` property. A successfully read
managed-null object produces null strings with true flags. A failed ItemInstance
getter produces null strings with false flags. For nonnull objects, managed
`GetType().FullName ?? Name` and `ToString()` are captured independently;
a failed read does not discard the other value. A successful `ToString()`
returning null still has a true flag. Failed or unavailable diagnostics should
remain unknown when matching saved descriptions.

These are unmodified diagnostic strings, not item IDs or ownership evidence.
The SDK does not combine, normalize or truncate them, retain their native
objects, or reject a request because a diagnostic read failed. PreSpawned
diagnostics reuse the wrapper already read for the existing network-ID field;
required payload and network-ID read failures retain their existing behavior.
Observation `HasReadFailures` covers required context and result reads, not
these optional diagnostics. Policy decisions still close after synchronous
dispatch, and rejection does not refund inventory or delete an existing entity.

## Free-Form Request Context

`ServerFreeForm.Receiving` keeps its existing server-side dispatch
through the shared base proxy. `FreeFormRequest.IsServerReceiver`
reports whether the actual callback instance was a live native
`FreeFormSystemNetworkProxyServer` when captured. Check `ReceiverReadSucceeded`
first: false means unavailable classification, not a known client receiver.
A live nonserver proxy produces false with a successful read.

`RequestedPickupEntityTypeName` / `RequestedPickupEntityText` and
`ClaimedPlayerEntityTypeName` / `ClaimedPlayerEntityText` copy the request's
`PickupEntity` and `SendingPlayerEntity` descriptions. Each has a corresponding
`ReadSucceeded` flag, with the same managed-null and independent type/text
semantics as item-drop diagnostics. No native entity is retained for these
descriptions. They are unmodified, untrusted text, not item ownership or
authenticated player identity.

Optional receiver or description failures do not abort dispatch. Existing
required payload reads, geometry resolution, decision lifetime and explicit
native-feedback behavior are unchanged. The mapped game's `FromSelf` check is
equivalent to a null `RaisedBy`; the existing null source-connection context
continues to represent that case.

## Source Files

Use the [Core source guide](../src/Modstoke.Loader/README.md) to
find an implementation. The main entry points include:

| Area | Source |
| --- | --- |
| Loader state | [Modding.cs](../src/Modstoke.Loader/Hosting/Modding.cs) |
| Game lifecycle | [Sons.cs](../src/Modstoke.Loader/Sons/Runtime/Sons.cs) |
| Assets | [Assets.cs](../src/Modstoke.Loader/Sons/Runtime/Assets.cs) |
| Building | [Building.cs](../src/Modstoke.Loader/Sons/Building/Building.cs) |
| Crafting | [Crafting.cs](../src/Modstoke.Loader/Sons/Crafting/Crafting.cs) |
| Inventory | [Inventory.cs](../src/Modstoke.Loader/Sons/Inventory/Inventory.cs) |
| Item registration | [ItemRegistration.cs](../src/Modstoke.Loader/Sons/Inventory/ItemRegistration.cs) |
| Items | [Items.cs](../src/Modstoke.Loader/Sons/Inventory/Items.cs) |
| Networking | [Networking.cs](../src/Modstoke.Loader/Sons/Networking/Networking.cs) |
| Save data | [SaveData.cs](../src/Modstoke.Loader/Sons/Saves/SaveData.cs) |
| Save lifecycle | [SaveLifecycle.cs](../src/Modstoke.Loader/Sons/Saves/SaveLifecycle.cs) |
| Save registration | [SaveRegistry.cs](../src/Modstoke.Loader/Sons/Saves/SaveRegistry.cs) |
| Save history | [SaveHistory.cs](../src/Modstoke.Loader/Sons/Saves/SaveHistory.cs) |
| Map layers | [MapLayers.cs](../src/Modstoke.Loader/Sons/World/MapLayers.cs) |
| Local offsets | [LocalOffsets.cs](../src/Modstoke.Loader/Sons/Runtime/LocalOffsets.cs) |

`Modstoke.Loader.Modding` exposes loader state:

- loader version and API version
- startup readiness and failure status
- BepInEx, RedLoader, and SonsSdk compatibility shim health
- Modstoke-native versus legacy compatibility source-family data in mod
  inventory snapshots
- OpenACAI-owned keybind registration and context gating through `InputBindings`,
  with a key and a controller side per keybind (a button, a chord or a hold),
  pressed/held/released polling across both devices, live and saved `SetKey` and
  `SetPad`, conflict checks, `InputGlyphs` prompt names and icons, and
  `TryUnregisterKeybind` (see Keybinds and controller bindings);
  Options > Controls > Keys and buttons holds input focus while it waits for a
  key, so keybinds and SDK `ModKeybind`s stay quiet then, and it names them when a
  game binding would land on the same key
- file-backed config parsing and saving helpers through `LoaderConfig`
- structured OpenACAI config providers through `IConfigProvider`
- renderer-side editing for structured config providers in the native and
  fallback Mods menu paths
- mods menu/config UI surface state through `UiState`
- public menu provider registry state through `MenuRegistry`
- safe command providers through `ICommandProvider`
- hosted RedLoader mod count
- safe runtime paths
- mod inventory snapshots
- loader lifecycle, scene, inventory, and startup warning events
- a small service registry for OpenACAI-provided runtime services

`Modstoke.Sons.GameRuntime` exposes Sons-specific state:

- current scene name, build index, and scene kind
- title/loading/game scene classification
- in-world state from `TheForest.Utils.LocalPlayer.IsInWorld`
- scene initialization on a later Unity frame, cancelled if that scene unloads;
  the initial-scene probe is skipped when a load event already arrived. The
  scene snapshot tracks the newest load, so delayed initialization or unload
  notifications for other scenes do not replace it. World presence is observed
  independently rather than inferred from title-scene events.
- pause menu known/open state
- lifecycle, scene, world, and pause menu event counters plus the last
  lifecycle event name, with a DIAGNOSTICS status provider and optional
  `sons-runtime-state` policy row
- OpenACAI-owned environment paths for game root, Unity data, persistent data,
  save data, native Modstoke folders, and legacy compatibility folders, with a
  DIAGNOSTICS status provider and optional `sons-environment` policy row
- per-mod save-data paths under `Modstoke/UserData/Saves/Mods`
  through `SaveData`, with a DIAGNOSTICS status provider and
  optional `sons-save-data` policy row
- OpenACAI-owned save/load lifecycle events from `SaveGameManager.Load` and
  `SaveGameManager.Save` through `SaveLifecycle`, with a
  DIAGNOSTICS status provider and optional `sons-save-lifecycle` policy row
- per-mod custom sidecar JSON save registration through
  `SaveRegistry`, with a DIAGNOSTICS status provider and
  optional `sons-save-registry` policy row
- serializer storage intent through
  `SaveStorageMode.SidecarJson`, `EmbeddedPreferred`, and
  `EmbeddedRequired`, plus `RegisterEmbeddedJson<T>` and the optional
  `sons-save-serializer-routing` policy row
- per-mod asset and audio paths under `Modstoke/UserData` through
  `Assets`, including supported-file discovery plus safe
  AssetBundle load/unload helpers and non-blocking AudioClip load/unload
  helpers, with per-request failure isolation and retained registrations when
  unloading fails (runtime operations belong on the Unity lifecycle thread)
- owned synchronous FMOD bank metadata loading, optional strings-bank ownership,
  immutable event GUID/path enumeration, balanced sample preloading with explicit
  readiness queries, and unloading through
  `AudioBanks`; runtime acceptance remains pending
- owned one-shot and retained event playback, explicit stop/release, volume,
  pitch, parameter and spatial-attribute controls; successful command submission
  is not in-game audio acceptance
- OpenACAI-owned blueprint roots, custom blueprint registration, and building
  placement planning through `Building`
- read-only item metadata snapshots through `Items`; native capture
  and uncached ID lookup require the initialized Unity lifecycle thread, while
  cached lookup/search/filter operations use managed snapshots only
- custom item definition planning and registration intent through
  `ItemRegistration`
- LocalPlayer/inventory readiness and inventory action planning through
  `Inventory`
- live item quantity, ownership and equipped queries through
  `TryGetItemCount`, `TryHasItem` and `TryIsItemEquipped`, on the initialized
  Unity lifecycle thread with an in-world LocalPlayer inventory
- crafting plan validation and execution gating through
  `Crafting`
- declared game-recipe metadata through
  `Crafting.TryFindRecipesForResult`, on the initialized Unity
  lifecycle thread with an in-world local player; runtime acceptance pending
- multiplayer/session readiness and message-channel planning through
  `Networking`
- Sons lifecycle, scene, world, and pause menu events

The live Sons state, environment, item catalog, item-registration gate,
inventory readiness, crafting, building, networking, save-data, save lifecycle,
and save registry services are also registered as:

```text
openacai.sons.state
openacai.sons.environment
openacai.sons.assets
openacai.sons.building
openacai.sons.items
openacai.sons.itemRegistration
openacai.sons.inventory
openacai.sons.crafting
openacai.sons.networking
openacai.sons.saveData
openacai.sons.saveLifecycle
openacai.sons.saveRegistry
```

## Remote companion requests

`ServerCompanions.Receiving` runs before server dispatch of remote
`RobbyOrderEvent` requests. Its copied fields describe Kelvin interaction attempts,
including opening or closing the order pad, giving orders and helping him up.
Server-created notifications and direct local calls retain native handling.

During the synchronous callback, `Reject()` skips this dispatch. Calling
`RequireValidNativeRequest()` also requires an exact current source/player binding,
a live server-owned Kelvin target, server-only routing, a supported event kind
and valid order selection. Invalid requests are rejected. Required checks repeat
after subscribers return, retaining the same player and target attachments.
`RejectInvalidNativeRequest()` runs the same checks but rejects only an invalid
verdict (`CompanionRequest.IsInvalidVerdict`): a player mismatch, a target the
server does not own, or invalid routing, event, order or subtype. Unavailable,
changed or failed reads leave native handling, which suits servers where some
reads are not qualified. Routing, event, order-type and drop-location ranges are
checked from the copied request before any read, so an unavailable read never
hides them; the player, target and order-index verdicts need those reads.
`CheckNativeRequest()` returns the status without deciding anything.
No subscribers, or subscribers that request neither check nor rejection, leave
native handling unchanged. Keep handlers bounded; reentrant remote dispatch and
handler exceptions are denied. Decisions close when the callback ends.

Order checks use the target's live order lists before native cleanup. Get also
checks the drop-location enum; MaintainBase checks entry zero, which the native
handler selects regardless of subtype. Empty or unavailable lists cannot pass.
The SDK does not change ignored subtype fields or call native refusal methods.

These checks establish request structure and connection binding, not Steam
authentication, proximity, interaction ownership, resource delivery or job
completion. Injuries and native action arbitration still belong to the game.
This request API has no job queue or cancellation API, and makes no claim of
protection against direct component calls. Hook registration and compilation do not
establish listen-host or dedicated multiplayer acceptance.

## Companion activity observations

`ServerCompanions.Observed` reports copied state before and after native
Kelvin order selection, order execution setup, Follow, completion and refusal
methods return. `ObservationState` reports this hook group's registration separately
from remote request protection. Observers cannot reject a transition. Exceptions
are contained, and transitions caused inside an observer are not published again.

Each observation retains its original server-owned entity attachment. If that
context disappears during the method, `After` is null and `AfterStatus` explains
the failed read. This differs from a successful snapshot whose `ActiveOrder` is
null. Native method exceptions and calls skipped by another prefix produce no
return observation. Missing observations do not establish continued execution.

Order references can be compared with `RefersToSameOrder` without exposing native
objects or pointer values. They identify a captured lifetime, not a persistent job
ID or current authority. Snapshots include the stored order, completion-callback
flag, raw injury state and observed override references. They do not invoke native
admission queries, change actions or poll every frame.

Native completion can follow missing holders, unavailable work or expiry. Rest
preserves an order, Follow can retain an older order, and a completion callback
can precede the terminal transition. Consumers must not promote these observations
to successful delivery, cancellation or safe automatic admission of another job.
They cover the listed method boundaries, not every death, interruption, direct
field write or world transition. Native behavior remains subject to multiplayer
qualification.

## Companion job queues

`CompanionJobs` is a separate transient server API for queuing enabled
native Kelvin Get orders. It binds each queue to a current player, world and
companion lifetime, waits for a native idle boundary and preserves native action
arbitration. Existing request and observation APIs remain unchanged.

Queues allow eight pending jobs, four open queues per server and 32 retained
receipts per queue. Waiting jobs expire after one hour. Rest/restart can retain a
submitted job indefinitely; a successor waits. `NativeEnded` means only that the
tracked native order ended, with delivery and success unknown. Cancellation only
removes waiting entries; closing or retiring a queue does not cancel running work.
There is no persistence, automatic objective progress or economy reward.

See [Companion job queues](COMPANION_JOBS.md) for the API, authorization callbacks,
exact lifetime boundaries, receipt meanings and pending runtime qualification.
The SDK supports current remote player bindings as well as host
bindings; Admin's command is currently listen-host only.

## Server printer requests

`ServerPrinters.Receiving` offers synchronous rejection at three
native boundaries: recipe/start event dispatch, local laptop `StartPrint(true)`,
and the local recipe-cycle callback. Event dispatch is gated before forwarding
and local handling. Local laptop calls are gated before their effects. A handler
exception also denies the invocation. `Reject()` is sticky and works only on the
callback thread before the decision window closes. Unsubscribe at shutdown.

The copied request exposes its operation, origin, target network ID, optional
recipe ID, optional routing targets and observation time. These are request
claims, not validated printer state or an operation receipt. `SourceSession`
binds a remote event to its exact current connection. Server-local dispatches
and laptop invocations have no authenticated player identity; neither a null
source nor `updateNetwork=true` establishes that the host initiated an operation.
Use current transport identity and server policy when granting account access.

Local recipe cycles expose no proposed recipe ID: native code computes it after
the hook. Local starts can also produce a later server-local dispatch; these are
separate decisions, not two completed jobs. Reentrant printer operations from a
policy handler are denied. Keep handlers bounded and avoid native printer calls.

Vanilla clients select and start locally before sending these events. Rejecting
the server route cannot undo that prediction, refund resources or cancel a job
already started. The hooks do not cover `StartPrint(false)` invoked directly,
the printer's float overload, general recipe setters, resin transfers, plate
pickups or completion. Native save/network restoration uses those separate paths
and remains unchanged. Do not infer a completed production transaction from an
accepted request.

`State.Status == Installed` means every hook registered. Partial installation
stays inactive. Native behavior is unchanged without subscribers, on clients,
and during offline play. Dedicated scene objects and callback registration require
qualification; compilation does not establish multiplayer enforcement.

## Named world-state requests

`ServerNamedStates.Changing` observes `ChangeIdObjectState` at server
dispatch before forwarding or native application. It exposes the raw index,
requested value and routing targets, the registered name resolved at that index,
and the exact current source session when remote. A synchronous `Reject()` skips
that event. Local dispatch has no authenticated player identity. A remote
request whose session cannot be resolved, such as while session tracking
recovers, reaches subscribers with a null `SourceSession` instead of being
refused silently; a policy that needs the player's identity rejects it.

The requesting client applies the change to its own copy of the state before
sending it. When a remote request is refused, the host resends its replicated
value for that index, so the requester's copy, vanilla clients included, goes
back to the host's value through the game's own sync. Effects a client script
already started from its local change are not undone.

`TryReadRegistry` returns a bounded, copied list of current native indices and
names on the server game thread. Persist names when defining policies; indices
are temporary mappings. Registered names include doors and other world state.
Neither a name nor an accepted request proves a live door, valid state
transition, keycard ownership or successful native completion.

See [Named world-state access](NAMED_STATE_ACCESS.md) for callback lifetime,
registry limits, native coverage and the limits of vanilla-client enforcement.

## Refusal reasons

`NamedStateRequest`, `VehicleRequest` and `TransportRequest` also offer
`Reject(string reason)`. It rejects like `Reject()`, keeps the first reason in
`RejectReason`, and shows it to the player as a notice when their client
negotiated Modstoke notices; vanilla clients see nothing. Each notice is a
reliable event, so a player gets at most three per five seconds, whatever the
reasons, and the same reason at most once in that time.

The host logs the first refusal for each connection and reason in a
five-second window, for example `Refused a named-state change Door = 1
(resent the host's 0) from connection 3: Restricted to the station crew (told
the player).` The rest are counted per connection and written when the window
ends: `Refused 9 more requests in the last 5 s (connection 3: 9); 6 refusal
notices to players held back.` Vehicle and transport refusals send no native
correction.

## Server voice routing

`ServerVoice.Routing` exposes a synchronous decision for each native
voice recipient, including the listen host's local playback. A handler can call
`Reject()` to withhold that delivery; a handler exception also denies it. The
request contains player attachment handles, positional/radio mode, payload size
and receive time. It contains no audio bytes and is not a delivery receipt.

Subscribing activates the server routing path. Incoming voice must use the
registered Voice channel, have a canonical envelope and name the actual player
attached to the exact source connection. Current producer frames are limited to
1180 compressed bytes. This check runs before the native voice allocation, but
cannot prevent allocations already made by the underlying UDP stream reader.

The SDK reuses the game's proximity/area enumerator and radio player collection,
captures at most 256 candidates, and checks each exact recipient immediately
before native sending. An oversized candidate set is dropped before voice sends.
This replaces the native forwarding loop's unconditional local-player lookup,
allowing the code path to operate without a dedicated server's local player.
Native talking-monitor callbacks remain in place. Listen-host playback has a
separate policy boundary before decoding; denying a network send alone would
not suppress that local playback. Already queued audio cannot be recalled.

```csharp
// Register once during initialization and remove the same handler at shutdown.
ServerVoice.Routing += BlockRadio;

static void BlockRadio(VoiceDeliveryRequest request)
{
    if (!request.IsPositional)
        request.Reject();
}
```

The participant's `Session` identifies an exact remote connection lifetime;
`LocalPlayer` represents the actual listen host. Neither grants permissions or
proves client integrity. Use supported transport identity and current server
policy for account-based permissions. Do not infer the host from a null remote
source, a claimed account or a network identifier alone.

`State.Status == Installed` reports registration, not observed multiplayer
success. A partially installed group stays inactive. Without subscribers the
SDK leaves native behavior unchanged. The normal client capture, push-to-talk,
native decoding and local debug recording paths remain native. This controls
the inspected server relay and its playback, not other applications or arbitrary
networking installed by peers. Private channels, proximity behavior and dedicated
operation still require multiplayer qualification before relying on them.

## Voice presence

`PlayerVoice.IsTalking(entity)`, or the same with the entity's packed network ID,
is true while that player's voice is reaching this PC, with a short hold over the
gaps between Steam's voice bursts. It reads false for a player muted on this PC,
and for one the game plays silent because it can't tell who they are. A listen
host plays every client wherever they are, so it counts positional voice only
inside the game's voice range, as a client would hear it. On a dedicated server
it follows the voice the server relays, through the game's own talking monitor,
which lets go about a second after someone stops. The local player reads
`Transmitting`.

`PlayerVoice.MicOpen` is true while the game is recording the local microphone
in a world: push to talk held, the always-on microphone, or a radio in hand. It
records whether or not anyone is near. `Transmitting` is true while that voice
is going out to another player. The game sends nothing while nobody is in voice
range, so an open microphone with nobody near reads false. The Loader logs the
first time the microphone opens and closes in each world, and warns once if
always-on is chosen but the game isn't recording it.

```csharp
// A walkie-talkie screen that lights while its holder talks.
screen.SetActive(PlayerVoice.IsTalking(holder));
```

Read these on the game thread. They drive presentation, as the Loader's own
voice marks do (bars beside a talking player's name tag and in the Players list,
and the microphone on the HUD); a client decides what it sends, so they are never
evidence about a player.

## Incoming Chat Policy

`ServerChat.Receiving` handles game chat and negotiated client
commands. Check `State.RoutingStatus` before relying on game-chat rejection
before forwarding. `Installed` means the dispatcher hook registered, not that
muting has been verified with connected clients. `State.Status` continues to
describe the callback hook; callback-only policy cannot cover every native
forwarding route. `RoutingDetail` explains registration failures.

When routing is installed, remote `ChatEvent` policy runs before the dispatcher
routes the event. Rejection or a consumed SDK command stops that dispatch and
releases its storage. Approved events retain native routing and validation;
their server callback does not execute policy or commands again. Server-local
chat retains callback handling. A native rebroadcast is not attributed to a
remote player using its claimed Sender field.

Negotiated protocol frames stay with the notice dispatcher. A negotiated command
still enters policy as `ClientCommand`, with its existing session identity and
private reply path. Rejection is synchronous and irreversible; it does not remove
messages already displayed or forwarded before this server received the event.

## Server Tree Requests

`ServerTreeSpawns.Receiving` runs synchronously before
`CoopServerCallbacks.OnEvent(SpawnCutTree)`. A policy handler can call `Reject()`
to skip that callback. Rejection is irreversible and only accepted on the
dispatch thread before dispatch finishes. A handler exception also rejects
the request. With no subscribers, the hook leaves the callback unchanged.

`TreeSpawnRequest` contains copied position, rotation, force, force
position, cut-prefab ID and uniform scale, plus the source connection/session,
event-time registered Steam ID and receipt time. These are observations, not
proof of authentication, tree existence, permitted placement or legitimate damage.
The request retains no native event object. Its `SourceSession` remains a live
connection-lifetime handle, not an event-time identity snapshot.

`RequestedRawGuid` is the native GUID string when readable.
`RequestedGuidReadSucceeded` distinguishes native read failure from a returned
value; `RequestedGuidParsed` separately reports managed parsing.
`RequestedGuid` is canonical `D` format when parsed, otherwise null.
An all-zero GUID is a valid parsed value, not a read failure.

`State.Status` (`TreeSpawnHookStatus`) and the
`openacai.sons.serverTreeSpawns` service report hook installation. `Installed`
does not establish that a request has been observed or blocked in a live session.
Rejection does not undo prior locator updates, restore a tree, refund a client
or reverse another callback's effects. A destroyed locator is not sufficient
evidence of an invalid spawn: normal felling can update locator state before
sending this event. Admin policy and sanctions belong to the consuming mod.

## Example

```csharp
using Modstoke.Loader;
using Modstoke.Sons;

Modding.Lifecycle += evt =>
{
    // LoaderReady, LoaderFailed, etc.
};

GameRuntime.WorldChanged += evt =>
{
    if (evt.IsInWorld)
    {
        // Safe place for world-aware logic.
    }
};

InputBindings.TryRegisterKeybind(
    "example.mod.quickAction",
    "Example Quick Action",
    "Example Mod",
    UnityEngine.KeyCode.F8,
    new PadBinding(GamepadButton.LeftShoulder, GamepadButton.RightShoulder),
    InputContexts.InWorld,
    suppressWhenModstokeUiVisible: true,
    "Run an Example Mod action only while the player is in world.");

if (InputBindings.IsPressed("example.mod.quickAction"))
{
    // F8 or both bumpers; in-world and UI-suppression gates have already been checked.
}

// "F8" or "LB + RB", whichever the player is using, as they have bound it.
var prompt = InputGlyphs.Name("example.mod.quickAction", InputBindings.CurrentDevice);

if (Modding.TryGetService("openacai.sons.state", out State state)
    && state.IsInWorld)
{
    // The player is currently in the world.
}

var env = GameRuntime.Environment;
var gameSaveRoot = env.SaveDataDirectory;
// Settings files go in ModstokeConfigDirectory (BepInEx's config folder), data in ModstokeUserDataDirectory. Both
// are in the Modstoke home, which is the game folder only for an installed copy: never build them from
// GameRootDirectory.
var settingsPath = Path.Combine(env.ModstokeConfigDirectory, "example.mod.json");
var itemCatalog = ItemCatalog.Catalog;
if (ItemCatalog.TryFindItem(618, out var printedArrow))
{
    // Read-only metadata: id/name/type/UI title/spawn flags/tags.
}

var arrows = ItemCatalog.SearchItems("arrow", maxResults: 16);
var hotkeyableWeapons = ItemCatalog.FindItems(new ItemQuery
{
    Type = "Weapon",
    CanBeHotKeyed = true,
    MaxResults = 24
});

var customItemPlan = ItemRegistration.PlanCustomItemRegistration(
    "ExampleMod",
    itemId: 900001,
    itemKey: "example-token",
    displayName: "Example Token");
if (!customItemPlan.CanRegisterNow)
{
    // Custom item definitions are validated and tracked by OpenACAI now; item
    // database mutation remains gated until the runtime registration path is
    // verified.
    var reason = customItemPlan.ReasonCode;
}

ItemRegistration.TryRegisterItemDefinition(
    "ExampleMod",
    itemId: 900001,
    itemKey: "example-token",
    displayName: "Example Token",
    out var exampleItemDefinition);

// Call from a Unity lifecycle callback. A failed read is distinct from count=0.
if (Inventory.TryGetItemCount(507, out var arrowCount, out var inventoryStatus))
    Console.WriteLine($"Arrows: {arrowCount}");
else
    Console.WriteLine(inventoryStatus);

var addArrowsPlan = Inventory.PlanAddItem(507, quantity: 5);
if (!addArrowsPlan.CanExecuteNow)
{
    // Current builds validate the item/action intent and report why execution
    // is deferred instead of mutating inventory before the path is verified.
    var reason = addArrowsPlan.ReasonCode;
}

// Reads declared results, not current craftability or generated output.
if (Crafting.TryFindRecipesForResult(507, out var recipes, out var recipeStatus))
{
    foreach (var recipe in recipes)
        Console.WriteLine($"{recipe.Name}: {recipe.Ingredients.Count} ingredient entries");
}
else
    Console.WriteLine(recipeStatus);

var craftPlan = Crafting.PlanRecipe(
    "example.arrow.bundle",
    resultItemId: 507,
    quantity: 5,
    new CraftingIngredient(618, quantity: 5));
if (!craftPlan.CanExecuteNow)
{
    // Crafting plans validate result/ingredient ids now; execution remains
    // gated until the in-world crafting path is verified.
    var reason = craftPlan.ReasonCode;
}

if (Networking.TryRegisterMessageChannel(
    "ExampleMod",
    "sync",
    "Example Mod state sync channel.",
    out var syncChannel))
{
    var networkPlan = Networking.PlanMessage(
        "ExampleMod",
        "sync",
        NetworkTarget.Everyone,
        payloadBytes: 128);
    if (!networkPlan.CanSendNow)
    {
        // Message intent is validated now; transport remains disabled until
        // the OpenACAI Bolt packet path is verified.
        var reason = networkPlan.ReasonCode;
    }
}

var exampleBlueprintRoot = Building.EnsureModBlueprintDirectory("ExampleMod");
var vanillaBlueprintPlan = Building.PlanBlueprintItem(638);
if (!vanillaBlueprintPlan.CanPlaceNow)
{
    // Blueprint item and custom blueprint intent can be validated now; runtime
    // placement/book mutation remains gated until the construction path is
    // verified.
    var reason = vanillaBlueprintPlan.ReasonCode;
}

if (Building.TryRegisterBlueprint(
    "ExampleMod",
    "demo-cabin",
    recipeId: 900001,
    displayName: "Demo Cabin",
    sourceRelativePath: "demo-cabin.glb",
    out var demoBlueprint))
{
    var buildingPlan = Building.PlanCustomBlueprint(
        "ExampleMod",
        demoBlueprint.BlueprintId);
}

var exampleDataRoot = SaveData.EnsureModDirectory("ExampleMod");
var exampleSaveFile = SaveData.GetModFilePath("ExampleMod", "state.json");
var exampleAssetRoot = Assets.EnsureModAssetDirectory("ExampleMod");
var exampleBundle = Assets.GetModAssetFilePath("ExampleMod", "bundles/example.bundle");
var exampleAudioRoot = Assets.EnsureModAudioDirectory("ExampleMod");
var exampleClip = Assets.GetModAudioFilePath("ExampleMod", "clips/example.ogg");
if (Assets.TryLoadAssetBundle(
    "ExampleMod",
    "bundles/example.bundle",
    out UnityEngine.AssetBundle loadedBundle,
    out AssetLoadResult loadResult))
{
    // Use loadedBundle, then unload through OpenACAI when the mod is done.
    Assets.TryUnloadAssetBundle(
        "ExampleMod",
        "bundles/example.bundle",
        unloadAllLoadedObjects: false,
        out _);
}

if (Assets.TryBeginLoadAudioClip(
    "ExampleMod",
    "clips/example.ogg",
    out var audioLoad))
{
    // The request is pumped by the OpenACAI runtime driver. Poll later, then
    // play through your own AudioSource or other Unity audio flow.
    if (Assets.TryGetLoadedAudioClip(
        "ExampleMod",
        "clips/example.ogg",
        out UnityEngine.AudioClip loadedClip,
        out _))
    {
        Assets.TryUnloadAudioClip("ExampleMod", "clips/example.ogg", out _);
    }
}

SaveLifecycle.Lifecycle += evt =>
{
    if (evt.Operation == "Save" && evt.Phase == "After")
    {
        // Save-entrypoint postfix notification, not proof of durable game-save IO.
    }
};

var registration = SaveRegistry.RegisterJson(
    "ExampleMod",
    "settings",
    () => new ExampleSaveData { Enabled = true },
    data =>
    {
        // Restore sidecar data only after the native load returned true.
    });

var embeddedPreferredRegistration = SaveRegistry.RegisterEmbeddedJson(
    "ExampleMod",
    "world-state",
    () => new ExampleSaveData { Enabled = true },
    data =>
    {
        // Embedded intent is declared, but current builds safely fall back to
        // OpenACAI sidecar JSON until the Sons save-file hook is verified.
    });

MenuRegistry.RegisterOrUpdateProvider(new MenuProviderDescriptor(
    "example.mod.settings",
    "Example Settings",
    MenuProviderKinds.Settings,
    500,
    "Example Mod",
    "Expose Example Mod settings through the Modstoke Mods menu.",
    false,
    true));
```

`SaveLifecycleEvent.Success` is populated only after a native load returns.
`true` means the native load accepted its input; it does not establish that every
subscriber restored successfully. The registry skips restoration when the native
load returns `false`. Save notifications have no success verdict because the
native save entry point returns no result.

Sidecar writes flush a temporary file before replacing the previous file. This
protects an individual sidecar from a partial overwrite, but does not make the
native save and Modstoke records one transaction.

For a slot the game names `Saves/<profile>/<kind>/<slot>`, a mod's sidecars go
under `Slots/<profile>/<kind>/<slot>/` in its save-data folder, with `world.sha256`:
the hash of the slot's SaveData.zip when they were last written. Earlier Loaders
used `Slots/<slot>/`, which slots of two kinds or profiles could share; that folder
is read until the slot's own one exists, and the first save copies its files over.
When a load finds another copy of the world than the one a mod's sidecars were
written with (Steam Cloud or one of the game's backups put it back), it reads the
sidecars Save History kept with that copy. If Save History kept none, it reads
the mod's own sidecars as they are and logs a warning. The existing registry also does
not establish durable world identity; new ownership systems need an explicit
world binding before using it for permissions or resources.

`WorldRecords` provides a separate native world-save path. On the
game thread of single player or the server, acquire a context with `TryGetCurrent`, then use `ReadJson`,
`WriteJson` or `Remove` with a stable owner/name pair. A successful write changes
memory only. The native `ModstokeWorld` serializer captures records in the same
world archive as the game's serializers; `LastSaveStatus.Serialized` does not
prove that the archive reached disk successfully. Player-only saves exclude it.

The embedded versioned envelope carries a persistent world GUID. Loading a save
creates a new live context, even if its GUID matches a previous load; old handles
are rejected. Saving a copy of a world retains its GUID and records. New worlds
receive a fresh GUID. Scene changes, world exit and save-manager replacement
invalidate the live context. A joined client is refused (`NotServer`); its world
belongs to the server. Gameplay mods use these records through `GameplayStore`
([Gameplay SDK](gameplay-sdk.md)) rather than directly.

Records are UTF-8 JSON, at most 512 KiB each, with 128 records and a 4 MiB encoded
envelope limit. Owner and name accept lowercase ASCII letters, digits, `.`, `_`
and `-`, up to 96 characters each. Mods own payload schema validation and player
permissions; this API is not a security boundary between in-process mods.

A successful native load alone does not prove that a custom entry was read.
When the callback is absent, the SDK also inspects the ZIP and loose-file
fallbacks before treating a world as having no records. Unreadable or ambiguous
input stays unavailable. Inspection of the shared main envelope is bounded at
64 MiB. Unknown inner record formats are retained unchanged; a world save is
refused if existing records cannot be retained safely. `LastProblem` explains
the unavailable state without exposing record contents.

Records the load didn't hand over (a file another program held during the check,
an entry the game skipped or one that wouldn't parse) are read again straight
from the save the world loaded from: right after the load, then before each
save. Records that decode come back, with a new live context for mods waiting on
`TryGetCurrent`; bytes that don't are kept and saved back unchanged; a save
proven to hold none starts empty. Two inputs for the entry stay unavailable.
The player is told on screen when saving is paused at load, when a world or
player save is refused, and when saving works again.

This does not migrate or replace the older sidecar registry or the legacy
`Mod` serializer. Back up and restore the complete native world save, including
its Modstoke entry. The native registration and serialization path has source
evidence and compile coverage; listen-host/dedicated save, reload and recovery
behavior still requires gameplay acceptance.

Structured config providers can publish typed settings without depending on
RedLoader's config system. Registered providers are surfaced in
`openacai.loader.config` and mirrored into the Mods menu nav through the
OpenACAI menu provider model:

```csharp
public sealed class ExampleConfigProvider : IConfigProvider
{
    public string Id => "example.config";
    public string DisplayName => "Example Config";
    public string Source => "Example Mod";
    public int Priority => 500;
    public bool Enabled => true;

    public IReadOnlyList<ConfigValueSnapshot> GetSettings()
    {
        return new[]
        {
            new ConfigValueSnapshot(
                "General",
                "enabled",
                "Enabled",
                ConfigValueKinds.Boolean,
                "true",
                "true",
                "Enable this feature.",
                true,
                false)
        };
    }

    public bool TrySetValue(string key, string value, out string status)
    {
        status = "Applied.";
        return true;
    }
}

LoaderConfig.RegisterOrUpdateProvider(new ExampleConfigProvider());
```

The native and fallback Mods menu renderers list config-backed providers in the
nav, under the owning mod, under LOADER for the loader's own, or else under MOD
PAGES, and render editable controls for booleans, choices, text, and numeric
values. User edits call the provider's `TrySetValue` method through
`LoaderConfig.TrySetRegisteredValue`; renderers do not own provider
persistence. The built-in `Runtime Preferences` provider is the live loader
smoke-test surface for this path and stores OpenACAI-owned preferences under
`Modstoke/UserData`.

Providers that need an in-game detail page can implement
`IMenuContentProvider`. The content model is deliberately Unity-free so
mods can publish status/settings rows without binding to the current renderer:

```csharp
using Modstoke.Loader;

public sealed class ExampleStatusProvider : IMenuContentProvider
{
    public string Id => "example.mod.status";
    public string DisplayName => "Example Status";
    public string Kind => MenuProviderKinds.Status;
    public int Priority => 520;
    public string Source => "Example Mod";
    public string Description => "Shows Example Mod runtime status.";
    public bool RequiresAuthorization => false;
    public bool Enabled => true;

    public MenuContentSnapshot CreateContent()
    {
        return new MenuContentSnapshot(
            DisplayName,
            Description,
            new[]
            {
                new MenuSectionSnapshot(
                    "Runtime",
                    new[]
                    {
                        new MenuRowSnapshot("Loaded", "Yes", "READY", "Plugin startup completed."),
                        new MenuRowSnapshot("Mode", "Client", "INFO", "Current Example Mod mode.")
                    })
            });
    }
}
```

Safe menu actions can be exposed without binding to Unity UI by implementing
`ICommandProvider`. The native and fallback Mods menu renderers show
command rows and invoke enabled commands that do not require confirmation:

```csharp
public sealed class ExampleCommandProvider : ICommandProvider
{
    public string Id => "example.mod.commands";
    public string DisplayName => "Example Commands";
    public string Kind => MenuProviderKinds.CommandGroup;
    public int Priority => 530;
    public string Source => "Example Mod";
    public string Description => "Runs safe Example Mod actions.";
    public bool RequiresAuthorization => false;
    public bool Enabled => true;

    public IReadOnlyList<CommandSnapshot> GetCommands()
    {
        return new[]
        {
            new CommandSnapshot(
                "refresh",
                "Refresh",
                "Refresh Example Mod runtime state.",
                "READY",
                true,
                false)
        };
    }

    public bool TryInvokeCommand(string commandId, out CommandResultSnapshot result)
    {
        result = CommandResultSnapshot.Success("Example Mod refreshed.");
        return true;
    }
}
```

## Build Note

The current preview branch should be built with:

```powershell
dotnet build src\Modstoke.Loader\Modstoke.Loader.csproj --configuration Release --framework net11.0
```

The compatibility bridge targets `net11.0` on `openacai-net11-preview`. Use
`openacai-net10-port` for the current LTS runtime line, and archived legacy
packages/branches if a .NET 6 comparison build is needed for diagnostics.

## Target Framework Policy

Sons Of The Forest reports Unity `2022.2.16f1`. Microsoft's .NET Standard table
maps `netstandard2.0` to Unity `2018.1` and `netstandard2.1` to Unity `2021.2`,
so `netstandard2.1` is the better compatibility target for Sons-specific
Modstoke SDK abstractions.

- Use `net11.0` on the preview branch and `net10.0` on the LTS branch for
  OpenACAI-owned runtime implementation assemblies.
- Use `netstandard2.1` for public Sons SDK abstraction packages that should feel
  native to modern Unity/Sons mod development.
- Keep `netstandard2.0` only for deliberate backward compatibility shims or
  upstream BepInEx compatibility surfaces.
- Do not add new OpenACAI-owned code to `net35` or `net481`. `net481` is still
  .NET Framework, while the Modstoke Loader implementation runs on the
  modern `.NET 10/11` CoreCLR runtime started through hostfxr.

## Rewrite Roadmap

Good next modules to reimplement from the SonsSdk feature map:

1. Done: input and keybind registration with explicit scene/world/UI gating.
2. Done: sidecar JSON save registry and lifecycle status providers.
3. Done: environment, runtime-state, and save-data status providers.
4. In progress: `WorldRecords` adds a world-bound native serializer;
   observed save, reload and recovery acceptance remains pending. Existing
   sidecar registrations retain their original storage behavior.
5. In progress: item, inventory, and crafting helpers. Item catalog/query and
   inventory readiness are available, along with live count/ownership/equipped
   reads (runtime acceptance pending). Catalog capture now uses typed bindings
   and bounded IL2CPP enumeration, including native tag enumerator disposal;
   off-thread refreshes return a failed result without replacing the catalog.
   Custom item definition planning now
   validates registration intent and catalog collisions, inventory action
   planning validates common item operations, and crafting plan validation
   checks result/ingredient item ids. Crafting recipe reads return all matches
   for declared result item IDs, preserving ingredient counts/reusable flags
   and result entries without predicting actual output or craftability.
   Runtime mutation/execution remains disabled until the in-world paths are
   verified; the new recipe reads also await runtime acceptance.
6. In progress: sound and asset loading helpers with deterministic paths and
   cleanup. AssetBundle load/unload and non-blocking AudioClip load/unload
   helpers are available through OpenACAI. Owned synchronous bank loading,
   strings-bank lifetime and event metadata enumeration are implemented; actual
   FMOD bank behavior remains unverified. One-shot/retained event playback and
   instance controls are implemented but require in-game acceptance. Explicit
   sample preload/release and readiness queries are implemented; accepted requests
   and last-observed loading state are tracked separately, not treated as proof
   of audibility or current readiness.
7. In progress: multiplayer-safe networking helpers that do not require
   RedLoader globals. Networking readiness, channel registration, and message
   intent planning are available; packet/chat transport remains disabled until
   the Bolt path is verified.
8. In progress: building/blueprint helpers. OpenACAI-owned blueprint roots,
   mod blueprint directories, custom blueprint registration, blueprint file
   discovery, and placement plan validation are available; runtime placement
   and blueprint book mutation remain disabled until the in-world construction
   path is verified.

Avoid per-frame heavy scans, broad Harmony patches at loader startup, and static
global state that cannot be reset after returning to the main menu.

The first public UI registry slice exists as `Modstoke.Loader.MenuRegistry` for
menu tabs, settings, safe actions, and protected-server status. Built-in
Mods/config/credits pages and the private admin panel should both use that
provider model. The native and fallback menus take filter labels and tooltips
from provider metadata, and their nav lists built-in settings and status
providers under LOADER and DIAGNOSTICS beside external providers. Each provider
opens a structured page in both renderers. Config-backed providers render
editable settings controls and apply through
`LoaderConfig.TrySetRegisteredValue`. Command-backed providers render safe
action rows and invoke enabled, no-confirmation commands through
`MenuRegistry.TryInvokeProviderCommand`.


## Native NPC search policy

`ServerNpcSearch.Considering` offers a synchronous server policy
window for the stock `CombatLostSightOfEnemy` / `RunToAndSearch` thought. It runs
only after native `CanRun` accepts a lost-sight memory and its conditions, within
`Group.TryRunThought`. A policy may defer that candidate; the native loop then
continues selection. It cannot submit an action or make a rejected native
candidate pass. Sequence continuations and muted-condition calls are excluded.

A request copies the actor type, remembered destination and memory age. Call
`TryCountActiveSearches(radius, out count, out status)` to count other active
stock searches around that destination, then `TryDefer()` if the count warrants
it. The radius is three-dimensional and accepts 2–40 metres. Counts read native
cached search destinations, exclude the candidate, and retain no actor handles.
Each read considers at most 256 active actors, with eight reads per Unity frame.
Incomplete or unavailable reads produce no count and cannot authorize deferral.
Requests close when the callback returns and cannot be used from another thread.

The hooks go on with the first `Considering` handler: every thought an NPC
weighs passes through them, so they stay off while nothing listens. Add the
handler on the game thread. No subscriber leaves selection unchanged.
Observation or handler failures also leave the native result unchanged. Keep
handlers bounded and avoid invoking game actions from them. This is an advisory
crowding control, not a guaranteed global
NPC limit: unsupported thoughts and reads beyond the budget continue normally.
It adds no shared enemy knowledge, health modifiers, movement overrides or new
stimuli. Death, stun, scripting and ordinary interruption continue through the
native scheduler. Hook installation reports registration only; listen-host and
dedicated multiplayer behavior still require in-game qualification.

## Native NPC party pacing

`ServerNpcParties` offers a separate scheduling policy for whole
queued native search-party events. `Considering` permits synchronous deferral
before target selection or actor creation; `Attempted` reports the native
scheduling result without claiming a confirmed spawn. Existing parties and
retreat behavior remain under native control.

Queue expiry and bounded reads make this a soft pacing mechanism. See
[Native NPC party pacing](NPC_PARTIES.md) for scope, lifecycle and outcome
semantics. It uses native client representation and does not require Modstoke
Client; listen-host and dedicated multiplayer behavior remain unqualified.

## NPC thought policy and actions

`Modstoke.Sons.Npc` has two pieces that change what the game's NPCs do, both on the authority only (single player,
listen host, dedicated server) and on the game thread. Vanilla clients see the result through the game's own
replication, as ordinary NPCs doing ordinary things.

The game picks an NPC's next action from data: groups of thoughts, each with a target query and conditions.
`ai.groups` writes them all to `UserData/ai-groups.txt`, and every name below is a group name from that file.

### `NpcThoughtPolicy`: allow, defer or redirect

```csharp
// A handler sees a thought of the named group after the game found its target and passed its conditions,
// and before the NPC acts. Without a call the thought runs as the game chose it.
var watch = NpcThoughtPolicy.Subscribe("ThrowSpear", thought =>
{
    if (thought.TargetKind == NpcTargetKind.Player && Truce(thought.FamilyId, thought.Player)) thought.Defer();
});

// No handler needed: every thought of a group is deferred for one NPC or one family, for a time.
var hold = NpcThoughtPolicy.Hold("EnterCombat", NpcScope.Family(familyId), seconds: 45);
```

- `Subscribe(group, handler, scope, thought)` watches one group, for everyone, one family (`NpcScope.Family`) or one NPC
  (`NpcScope.Npc`, by the durable id of `NpcDirectory`), and optionally one thought of it by its message. Dispose the
  handle to stop.
- An `NpcThought` carries `NpcId`, `TypeId`, `FamilyId`, `Group`, `Thought`, and, read only when asked for,
  `TargetKind` (`Player`, `Thing`, `Memory` or `None`), `Player`, `TargetNpcId` (the NPC its target belongs to: an
  enemy, a friend to drag clear, a body to eat; 0 otherwise), `TargetPosition`, `Position` and `Distance`. It is valid
  only inside the handler.
- `Defer()` takes the thought out of the choice being made; the game goes on to its next candidate. `Redirect(group)`
  defers it and runs the named group for that NPC on the next frame, under that group's own conditions.
- A policy cannot make the game accept a thought it refused, and thoughts started through `NpcActions` are not shown to
  policies, so a mod can start what it holds back.
- Cost: the hooks go on with the first subscription. Around a village the game tries some 25,000 thoughts a second
  while its NPCs decide, and each passes through two hooked methods; the hooks on them cost about 0.08 ms a frame there
  (measured with and without them, nothing allocated), and nothing away from NPCs. Our own part is one lookup by the
  group's address (115 ns with the bench's own timer running); handlers run only for their groups and scope.
  `ai.policy bench [seconds]` measures our part in place, performance captures count the calls under `hookCalls` and
  show the handlers as `Npc.Policy`.
- Keep handlers short and start nothing native inside them. A failing handler is reported once and the thought stays
  as the game chose it.

`NpcThoughtPolicy.Counts` has the thoughts of watched groups tried, shown, deferred and redirected since the world
loaded. `ServerNpcSearch` (above) is the older, narrower window on one thought and only works with a server running;
new code should subscribe here, which also works in single player.

### `NpcActions`: start what the game already knows

Every action runs one of the game's own groups for the NPC through the game's own entry, so targets, navigation,
animation and replication are native. A group is used only when the NPC's own controller lists it, so no rig is given a
behaviour it has no animation for. Each call answers with an `NpcActionResult`: a status, how many NPCs started, and a
reason.

| Call | What the NPC does | Game groups used |
|---|---|---|
| `Flee(scope)` | Runs from its enemy until out of sight, frightened: Fear is raised to the level the game's flight needs | `FleeArea`, `FemaleFleeArea`, `MuddyFleeArea`, `FleeAreaCreepy` |
| `Withdraw(scope)` | The same run without the fear: it breaks off and leaves | the same, past their fear condition |
| `StepBack(scope, reach)` | Backs off some ten metres from its enemy and stays in the fight. The game's retreats look for the enemy within 15 to 20 m; `reach` looks further | `RunBack10m`, `BackUpRunBackMale`, `BackUpRunBack`, `StepBackCautious`, past their fear condition |
| `ReturnHome(scope)` | Leaves a fight and walks home to its village | `CombatHeadHomeTired`, `WorldMoveHome`, `WorldHeadHomeTired` |
| `Search(scope, place, minutes)` | Goes to a place and searches around it. The place is marked for the NPC's family with the game's own search target, so others of the family may join, as with the game's parties | `CannibalSearchParty`, `GotoSearchArea` |
| `Throw(npcId, player, reach, aim, load)` | Throws what it carries, or the load given, at the nearest enemy it sees within reach | `ThrowSpear`, `ThrowRock` |
| `ThrowAt(npcId, targetNpcId, reach, aim, load)` | Throws at that NPC, a mutant attacking its family say, run with the target's own stimulus through the call the game's choice ends in. The thrower must be in a fight (`Refused` otherwise): a calm one drops the throw at once, even with its Anger raised. A target whose own stimulus is off, as a tied captive's is, answers `NoTarget`: the game lets go of such a target before the spear leaves the hand | `ThrowSpear`, `ThrowRock` |
| `TakeCover(npcId, player, metres)` | Goes to ground out of a player's sight and crouches there for the game's own hold. It is the women's own cover run (run to a place behind the target away from the enemy, hold, crouch), copied once a session with its move aligned away from the nearest player, since the game's own looks for an enemy within 40 m only; men borrow the copy, which their rig plays (it sets only `Crouch`), and muddies hide with their own, which peeks round. The place is the nearest within `metres` (12 by default), behind a tree or anywhere round the NPC (a hut, a rock, a fold of the ground), where the NPC can stand and the lines from the player's eyes to a body there (knee, chest and head) are cut, among up to sixteen checked in at most a millisecond, and not one another NPC went to in the last 12 s; one of the next two places that hides the chest a shoulder's width either side too is taken before it. `NoTarget` with no such place (common in the open middle of a village), saying how the places checked failed; `NoBehaviour` for a rig with no crouch or a run with no thoughts. The game may break the run off for something it rates higher (a hit, a startle): `InCover(npcId)` says whether it is still on it. The copy is made while the world comes up, from the women's rig in the game's actor pools (failing that, in a frame of its own as soon as a rig that lists the women's run has been read), never in the call that asks for cover: until then a man answers `NoBehaviour`. Places are gathered once there too, so the first search of a session does not pay for them cold. The search for a place is timed as `Npc.Actions.Hide`, the places gathered (the trees near it and the rings round it) as `Npc.Actions.Hide.Places`. `Done` means the run is queued: it starts in the next frame (`Npc.Actions.Cover.Run`), so the search and the game's own move and path are never paid in one, and an NPC that dies or goes before then never starts it (`InCover` stays false). The game ends the run 1 to 1.2 m past the mark it aims at, which stands that far short of the place. `CoverNote` says what it was made from and what was changed, or why the game's data would not allow a copy, which is then not tried again that session | `RunBehindFriend` (copied), `HideBehindTree` for muddies |
| `Surround(npcId, player, bearing, out hidden, metres, spread)` | Goes round a player to a flank point: a place at `bearing` degrees from him (the angle of the flat line from him to it, z over x; `TryReadFacing(player, out bearing)` reads which way his body faces in the same terms), `metres` out (6 unless given) and within `spread` degrees of it (35), behind cover from his eyes where there is any. It is the game's own surround, `CombatSurroundTarget` ("Surround my target", a move in the combat state) aimed at the game's `SurroundTargetStimuli` placed there for 15 s, run lifted from its Ignored priority as a forced `Run` is: circling the player close in, an attack in reach or a hit still break it off, and a man already swinging in reach keeps swinging. The places tried are 0.7 m behind each standing tree on the arc, away from him, and points along it at the distance and two metres in and out, nearest the bearing first: the first where the lines from his eyes to a body there are all cut and the NPC can stand is taken, among up to fourteen checked in at most a millisecond, or else the first it can stand on; `hidden` says which. `NoTarget` when none of the places checked can be stood on; `NoBehaviour` for rigs without it (only the regular men's lists it). The move starts in the next frame | `CombatSurroundTarget` |
| `AddLight(scope, on, metres)` | Gives off light the AI sees, as a player's torch does (15 m by default), or stops. The game's torch in an NPC's hand gives the AI nothing to see, so the Puffies' run from light never answers one; this adds the game's own light stimulus to the NPC, taken back when it leaves the world or dies | none (a `LightStimuli` on the actor) |
| `PlacePrayer(family, place, minutes, ringMetres)` / `Pray(scope)` | Puts a prayer spot for a family at a place, a copy of a game prayer spot found once a world (bare, with no model, when that one sits on a carved effigy, the only kind found so far), and sends members to pray at it. A family has one placed spot: placing another moves it. With `ringMetres` the praying stand on six places that far round the spot, facing it, as a family stands round a body. A prayer there lasts as long as the spot, and one at prayer does not fall when killed until it ends: `RemovePrayer(family)` takes the spot away, which ends every prayer at it | `WorldPray` |
| `Mourn(npcId, bodyNpcId)` | Mourns a dead member of its family where the body lies: a woman kneels and wails over him (28.5 s), a man crouches to look at him (9 s). Only the rig and the body are needed, not the game's own wish to mourn. Heavies, the fat and the muddy women have no mourning (`NoBehaviour`); heavies' and the faceless' bodies, and a burning one, carry nothing the game mourns at (`NoTarget`) | `MournLovedOne` (women), `WorldMournBody`, `CombatMournBody` in a fight |
| `Rearm(scope, spears)` | Fills a spear thrower's pack, up to three | none (the game's own carry) |
| `CarryTorch(scope, carry)` | Puts the game's lit torch in its hand, or takes it away, which puts back the outfit it wore before the torch (the default one when that is not known). Regular males and muddy males have the outfit; other rigs answer `NoBehaviour`. The outfit is native and every client sees it; it lasts until the game next dresses the actor, when it wakes from the offscreen simulation | none (the game's own "Torch" outfit) |
| `Frighten(scope, fear)` / `Enrage(scope, anger)` | Raises Fear or Anger to at least a value, inside the stat's range | none |
| `Calm(scope, anger, fear)` | Lowers Anger and Fear to at most these. The game's attacks and throws need Anger of 10, so an NPC kept under that looks on instead of striking | none |
| `Stash(scope, stashed)` | Puts away what it holds (club, torch, spear in hand), or takes it out again | none (the game's own stash of everything equipped) |
| `Approach(scope, reach)` | Walks toward its enemy and stops well short, as a wary one does | `CombatGetCloser`, `StepForwardCurious`, past their conditions |
| `Watch(scope, reach)` | Stands where it is and watches its enemy | `CombatWatchEnemy`, `CombatIdleFaceEnemy`, past their mood conditions |
| `Hear(npcId, place, metres)` | Hears a sound from a place, such as a tree coming down: the game's own medium noise is made up to 8 m from the NPC toward the place (half way for a nearer one), and the game's `HeardNoise` answers it with a turn and a few steps toward the noise. `metres` is earshot in the open; half of it carries through the ground or a built wall between them, and past it the answer is `OutOfReach`. The game's hearing carries about 20 m, so others near the NPC may answer the same noise | `HeardNoise` |
| `Run(scope, group, force, reach)` | Runs any group by name; `force` skips its conditions, `reach` looks for its target within plain metres. A group with the Ignored priority (the regular men's surround and their order to surround, a burning man's rush) is dropped by the game the moment it starts, so forced it runs as a copy at the priority of the rig's own flank (`CombatFlankPlayer`), `NoBehaviour` for a rig without one; `ai.inspect` shows the copy as `<group> (at Low)` | the named group |
| `Run(scope, group, thought, force)` | The same with one of the group's thoughts named by its own message; the others are not tried | the named group |
| `AtFire(scope, group, thought)` | Runs a group aimed at the camp fire of the NPC's own village, through the call the game's own choice ends in, whatever fire is nearer and whatever the group's conditions say: `WorldSitByFire` sits by it, `DanceInVillage` with `Dance by Fire` dances by it (the game's own dance waits for night and a fire within 5 m). The fire need not be lit. Heavies and muddies have no sit (`NoBehaviour`) | the named group |
| `HoldSeat(npcId, place)` | Holds the seat of the NPC's village fire nearest a place (within a metre) for him, the way the game holds the seat its own sit picks, so his next sit by that fire (`AtFire`) goes there and not to a free seat of the game's choosing; a seat he held before is let go. It lasts until that sit ends. `Refused` while someone else holds the seat, `NoTarget` when the fire has no seat that near (`NpcVillages.CopyFireSeats` gives where they lie) | none (the game's own hold on the seat) |
| `AtRing(scope, group)` | Sends a man into the slap-fight ring by his village: `FightClub` for the first, who waits in it, then `FightClubJoin` for the second, whose arrival starts the game's own fight. Regular males, Frank, Henry and Igor fight. `Refused` while the ring rests (three game hours after a fight) or a fight is on in it. The ring is anyone's: a man of another family near it may be the one who joins. The game counts the first as waiting only a while after he takes his place, if at all (36 s in one trial, never in five others), so watch `VillageRing.Waiting` and give up after a while | `FightClub`, `FightClubJoin` |
| `AtNpc(scope, group, targetNpcId, thought)` | Runs a group aimed at another NPC near a player, past the group's own conditions: `ClapForFriend` claps for one dancing or fighting (the game claps only for an animation tagged as a performance, which its dance by the fire is not, and only with some Sentimentality) | the named group |
| `SendParty(place, party)` | Starts one of the game's search parties toward a place | the game's world events |

- A scope is one NPC or one family; `NpcScope.Everyone` is refused. At most twelve behaviours start per frame
  (`Budget`), throws among them, and a family call reaches at most 24 members near players.
- Statuses: `Done`, `NotAuthority`, `NoWorld`, `NoScope`, `NotActive` (no full actor with that id near a player),
  `Dead`, `NoBehaviour` (its type has no such group), `NoTarget` (no enemy in range and sight, no home, no walkable
  ground near the place), `NotArmed`, `OutOfReach`, `Refused` (the game's own conditions said no), `Budget`, `Failed`.
- **The longer throw.** The game's throws look for their target inside the thrower's "near" distance, 20 m for every
  cannibal. `Throw` with a `reach` above that runs a copy of the same group whose thoughts find the target by plain
  distance (up to `MaximumReach`, 40 m); the conditions (a spear in the pack, facing within 75 degrees, further than
  4 m, Anger of 10) and the sight check stay the game's. The copy is never listed in a controller, so no NPC picks it
  up by itself. `NpcAim` sets the game's own aim numbers on the thrower's weapon for that one throw; the weapon gets
  its own back seven seconds later, since the actor is pooled. `PitchDegrees` is how far the throw may tilt toward a
  target above or below the thrower.
- **Loads.** `NpcLoad` gives one throw other numbers: the thrower's own spear or rock with another damage, speed and
  drag, as Wilds' atlatl dart and sling stone. The thrower's own weapon fires it, so the throw, its animation, what
  flies and what a client is sent are the game's; the numbers are a copy of the projectile's own, made the first time
  a world asks for them and kept on the authority, and the weapon gets its own back with its aim. Only the numbers
  change: an AI throw flies the object in the thrower's hand whatever its ammunition names, so the game's lit molotov
  put in as a spear's ammunition left the hand as a spear and burned nothing. A load the weapon can't take leaves the
  throw its own, and the answer's detail says why.
- **Throws kept.** Every throw an action starts is kept (`RecentThrows`: who, what it carried, how far and how deep the
  thrower stood; `DeepestThrow` since the world loaded) and matched to what it hit: another NPC through `NpcFights`,
  this machine's player through the hits on him (`ThrowHit`, raised on the next NPC tick, and `RecentThrowHits`). A
  hit on the player matches only a throw that carried that damage (each throw notes what its projectile carries: a dart
  35, a spear 30); of those, the one whose thrower stood nearest where the hit came from, or, where the game gives the
  projectile's own place instead, the oldest in the air. In a world that scales what enemies deal no damage matches, not
  even a thrower's own spear's, and there the place alone decides. Anything else is another thrower's, by the game's own
  choice, and is left unmatched (a spear's 30 while only darts of ours are in the air is the game's own throw, and the
  log says the player took it from none of ours); the log line says how each hit was matched. A dedicated server has
  no player of its own, so there only hits on NPCs are matched.
- **Throws followed.** Every throw is also followed through the air: the game makes a new projectile for each throw,
  so the first one the thrower's weapon fires after the ask is its own. Where it passed the target's distance (how
  high over the target's feet, how far to the side) and where it was last seen (and how high above the ground) go into
  a log line and `ai.throws`; one that never left the hand is said so six seconds after the ask. The game's flight
  (`Ballistics.BulletHandler`) slows a projectile by its worked-out drag times the air's density times the square of
  its speed, then lets it fall, so a long throw drops ever more steeply: a spear (drag 0.15) has to leave 26 degrees up
  to reach 24 m, and no aim carries one much past 25 m. It takes a projectile out of the air once the weapon's lifetime
  is spent (6 s for a spear), which never cuts a throw short. `ai.throws npc <id>` shows those numbers.
- **Spears.** Only actors the game saved with a spear (Eddy, a few others) can throw one. The game hands each one to
  three when it wakes them and never lets them pick one up; `Rearm` refills the pack, `CountSpears` reads it, and `HasThrow` says whether an NPC has anything to throw now (a spear, or its rig's rock throw). `HasGroup(npcId, group)` says whether its rig lists a group at all, so a mod can pick a move that type has before asking for it: the heavy cannibal has no flank, for one. `IsLeader(npcId)` says whether the game counts it as its family's leader, by the leadership its traits give it (what the game's own leader conditions read) or by its type (the gold mask and Frank).
- `SendParty` lets the game choose where the party starts and spawns it as a new family: it is the island's answer,
  not a named family's. Creative and peaceful worlds spawn no enemies, so no party.
- `TryReadReach(npcId, player, out reach)` says whether the player stands on ground the NPC's navigation covers
  (`CanWalkTo`), the distance, the NPC's near distance and how deep it stands in water. `TryReadMood` reads its Fear and
  Anger. `TryReadHealth(npcId, out health, out maximum, out dying)` reads its health and whether it lies dying, down
  and crawling as a friend can drag it. `TryReadSight(npcId, player, out sight)` says how much of it a player's eyes
  reach: of three lines from his eyes to its knee, chest and head, how many something solid cuts (terrain, a tree, a
  rock, a built piece; its own body does not count), with the first thing that cut one; `Hidden` when all three are
  cut. `CanSee(npcId, place, degrees)` says whether a place is before an NPC's eyes: within `degrees` (60 unless given)
  of where it faces, with nothing solid on the line from its eyes to it (timed as `Npc.Sight`).
  `IsBurning(npcId)` says whether a full actor is on fire. `PlayerEnvironment.OnRaft` (in
  `ServerPlayerEnvironment`) says whether a player is aboard a raft, and `Lit` whether they hold something lit: a
  burning torch or weapon, a lighter or a flashlight for this machine's player, the game's own replicated "right hand
  item is lit" for a joined one.
- **A thrower walks with its throw.** Each throw's own steps carry the thrower one to three metres toward its target,
  which down a shore is into the water (0.69 m deep after four throws, seen in game). Read `NpcReach.WaterDepth` before
  asking for a throw and `StepBack` first when it is not dry.
- `NpcDirectory.TryGetId(instanceId, out id)` turns the `NodeId` of an `NpcHurt` or `NpcKilled` event into the durable
  NPC id, in the frame the event arrives. `NpcDirectory.TypeName(typeId)` is the game's own name for a type (`Fingers`,
  `HeavyMale`).
- `TryReadActivity(npcId, out activity)` gives the group and thought a full actor is acting on, the game's own "is
  scared" and "is in a combat state", and its Fear and Anger.
- `PlayerEnvironment.HeldItem` is the item in a player's right hand and `Armed` whether it is a weapon: for this
  machine's player, a held object the game swings or fires (a melee or ranged weapon controller on it) or the game's own
  melee flag; for a joined player, that flag on the server's copy of them, or one of the game's own ranged items in
  hand. A new ranged weapon a mod adds is not known for joined players. `ServerPlayerEnvironment.CopyPlayers(list)` adds
  the players in the world: this machine's own and, on a server, every joined one.
- `PlayerEnvironment.WaterDepth` is how far under the water's surface a player's feet are: the game's own depth of
  the sea or a lake at that place, as its AI reads its actors' (the sea is left out in a cave). `InWater` is the
  game's own water sensor for this machine's player; for a joined player it is his reported swimming, or standing at
  least `ServerPlayerEnvironment.WadingMetres` (0.05 m) deep, since the game replicates no wading.
- On a server the first read of a joined player's surroundings is warmed once a world as it comes up, so the frame he
  joins in does not pay for it (2.3 ms on the rig server): whole, its code compiled too (about 270 ms, logged), only on
  a dedicated server's first loaded frame with nobody connected; a listen host, or a server someone is already on, makes
  only the game calls. Single player skips it.
- Writes into the game's own state (Fear, Anger, spears) stay inside the game's ranges, so a save made with these
  running loads in a game without them.

Console, on the authority:

| Command | What it does |
|---|---|
| `ai.inspect [n]` | Now also the policy's subscriptions and counts, the last actions with their answers, the gatherings open with each member's part and the last ones that ended, and per NPC its position, family, Fear, Anger and Energy, whether it can walk to the player, its water depth, spears and the last action asked of it |
| `ai.act <flee\|withdraw\|stepback\|home\|frighten\|enrage\|calm\|stash\|unstash\|approach\|watch\|rearm\|torch\|notorch\|light\|nolight\|search\|throw\|throwat\|cover\|sight\|surround\|run\|borrow\|bash\|climb\|prayspot\|pray\|mourn\|ignite\|fire\|ring\|party> [nearest\|<npc id>\|family <id>] ...` | Asks an action and prints the answer, such as `flee npc 1758 -> Done: FleeArea (reach 80)` or `throw npc 1760 -> NotArmed: its spears are spent`; `throwat` takes the target's id and a reach, and both end with `load <name> <damage> <speed> [drag]` to throw with those numbers, `cover` sends it to the nearest place within metres (12 unless given) where your eyes do not reach it and prints what the cover run was copied from, `sight` says how much of it your eyes reach, `surround` sends it round you to a flank point at a bearing and metres (behind you and 6 m unless given) and says whether your eyes reach the place, `light` metres, `prayspot` a place (or yours) and minutes, `mourn` the dead NPC's id; `ignite` sets the body of the NPC named burning; `fire` takes a group and a thought for `AtFire`, `ring` takes `FightClub` or `FightClubJoin`, with `open` before it to end the ring's rest first |
| `ai.fights [n]`, `ai.fires [n]`, `ai.bodies [n]` | The last hits between NPCs, the last things that caught fire and whose fire it was, the last bodies carried, dropped, burned or gone |
| `ai.throws [n \| npc <id>]` | The last throws actions started, with what they carried, how far, how deep the thrower stood, what they hit and where each came down; `npc` shows what that NPC's throw fires, how it aims, how long it flies and the flight's air and gravity |
| `ai.policy [hold <group> [seconds] [scope] \| watch <group> \| release \| bench [seconds]]` | The policy's state; `hold` defers a group, `watch` only counts it, `bench` times the hook |
| `ai.spawn <type>[,<type>...] [count] [metres]` | For tests: spawns that many actors of the game's types (Danny, Eddy, HeavyMale and so on, taken in turn, so `GoldMask,Danny,Eddy 6` is a family of six with a leader; with none named it lists the cannibal types) in a ring that far round this machine's player, as a family of their own, which has no home to go to |
| `ai.truce [hold\|release <family> [steam id] \| exempt\|include <npc id> \| clear]` | The pairs held, the hook's state and its counts; `hold` and `release` act on this machine's player, or on the player named (a dedicated server has none of its own), for tests |
| `ai.villages [family \| zone <id> \| hide\|show\|native <zone> <index> [owner] \| grow <zone> <index> <day> [pop chance life cooldown] \| population <zone> <max\|native>]` | The villages with their zone key, scene name and people; with a family or zone, its camp fire (lit or out, seats taken, and each seat with who holds it) and fight ring (open, resting, who waits or fights, places held), and each piece with its shown flag, hold and growth fields; the rest hold pieces for tests |
| `ai.structures [n \| log \| quiet]` | The last structures built or destroyed and by whom; `log` writes each change (and each planting, filling and stocking end) to the log |
| `ai.build list \| info <ref\|last> \| effigy <id> [here\|x y z] [yaw] \| palisade \| post <ref\|last> \| sharpen <ref\|last> \| fire \| shelter \| destroy <ref\|last> \| ring <radius> [gap] [logs] [sharp] \| plant <npc\|nearest> <id> [x y z] \| cancel <token>` | The game's NPC builds; `ring` lays a palisade circle round this machine's player, a test fixture; `info` reads one structure, and for a palisade or gate how high its upright logs stand on the ground under each |
| `ai.build spikes [here\|x y z] [yaw] \| ladder <ref\|last> [here\|x y z] \| bridge <beam ref> <beam ref> \| recipes [filter] \| blueprint <recipe id> [here\|x y z] [yaw] [empty] \| stock <item id> [count] [here\|x y z] \| holds [here\|x y z] \| warm [recipe id ...] \| near [radius] [x y z] \| graphs [ref]` | The placings past Kelvin's calls: a defence spike, a ladder on a log wall from the side of the place, a rope bridge and its floor between two beams, the blueprints of the game's book (`blueprint` puts one down and fills it an item a frame unless `empty`), items put on the rack or shelf nearest a place (on a rack a hook a frame); `holds` lists what the racks and holders within 3 m of a place hold; `warm` names blueprints whose first ghost each world's warm puts down under its loading screen (`NpcBuild.WarmBlueprint`); `near` times one `StructureEvents.CopyNear` (25 m unless given); for `stock` and `near` three numbers alone are the place, and a count or radius comes before them; `graphs` lists the navigation graphs and which kinds of NPC walk a bridge's or base's walkway (that of the structure given; a bridge floor's is an object of its own), with the node nearest the walkway's middle. A dedicated server, with no player of its own, takes `x y z` |
| `ai.trees [radius] \| fell <nearest\|n> [npc <id>] [stump] \| reserve <n> \| tally \| regrow \| bushes [m] \| logs [m]` | Standing trees near you, a fell for an NPC, the island's tally of trees players cut, and the NPCs at work at trees, bushes and logs; `regrow` runs the game's own regrowth of cut trees now (the pass it makes when a player sleeps), for tests; `bushes` and `logs` list the berry bushes and loose logs near you |
| `ai.climb add [here] [width length] \| remove <id\|all> \| list` | Climb places |
| `ai.barrier [nearest\|<npc id>]` | What stands between that NPC and you, and what its rig can do about it |
| `ai.build ground [here\|x y z] [clear] [away]` | What `TryPlace` finds at a place, clear ground or the reason it refuses (clear 0 and away 6 unless given) |
| `ai.build import <name> [here\|x y z] [yaw] \| export <name> [radius] \| gate <ref\|last> [end] \| refresh [radius] [load] \| clear [radius]` | Structure fixtures: `import` loads `UserData/Structures/<name>.json`, written in the game's own construction save format (the `Constructions` object: `Version` and 54 lists by TypeID), around a place on the ground and turned to a heading, through the game's own save loader, so walls, palisades and their supports come out as ordinary player pieces with their climb places and path cuts; `export` writes every structure within the radius of you the same way; a saved upright post's position is its middle, so a post stands on the ground saved half its length less a sink above it; `gate` sets a gate into a palisade of five posts through `NpcBuild.Gate`, made from the side you stand on and hung from its first post (`end`: its last); `refresh` sets the climb places and path cuts of walls and palisades near you again; `clear` takes down what stands near you |
| `ai.rig where \| stand \| light \| viewer add [x y z] \| viewer remove <id\|all> \| viewer list \| face <npc id\|at x y z> [metres] \| aim <npc id> [height] [seconds] \| target [nearest\|<npc id>] [metres] [minutes] \| target release \| foe <npc id> [minutes] \| foe release \| kill <npc id\|nearest>` | The test rig: where this machine's player stands and looks, and his stance; `stand` lets go of a crouch and runs the game's stand-up; `light` sets the molotov or torch in your hand alight the way the game's fire lights one, for throws the lighter key will not start; `viewer` adds eyes the game counts as a player's (the game's own `PlayerViewLocation`), so a village with nobody near comes alive, and goes again when the viewer is removed; `face` takes you to that distance from an NPC that stays put (a tied mutant) or a place, facing it; `aim` says how far, across and down in degrees, the view has to turn to look at an NPC's chest (1.2 m up) or the height given, and with seconds keeps the view on it that long (20 s at most) through the game's own look controls, so a test shot is still the player's own, fired by the mouse; `target` puts an NPC down in front of you and holds every group its rig has (a calm one stays; one in a fight walks back to you within seconds). `face` and `target` are 28 m unless given. `foe` switches a tied captive's own stimulus back on (capture switches it off, and the game drops a throw at it), so the game counts it as an enemy and throws at it where it is tied, until released or its time is up (10 minutes unless given); the family may go for it as well. `kill <npc id\|nearest>` puts an NPC down with the game's own damage and nobody's hand in it, for what follows a death; `hurt <npc id\|nearest> [share]` takes it down to that share of its health (0.05 unless given), low enough that a cannibal falls dying |
| `ai.anim [apply [metres] \| sets [metres] \| wear <npc id> <set\|default> \| set <npc id\|nearest> <parameter> <true\|false\|number> \| play <npc id\|nearest> <state> \| state [npc id\|nearest] [state]]` | The clips mods bring for NPC rigs (`NpcClips`): what is replaced and what it cost; `apply` gives the NPC animators this machine runs within metres of its player (100 unless given, every one on a dedicated server; a client finds its copies through their replicators) the set each should wear; `sets` lists those NPCs by network entity, with the set each wears here and should wear and the clip it plays, so the lists of the server and of each client compare; `wear` puts an NPC in a named set on the server, which tells Modstoke clients; `set` sets an animator parameter of an NPC on the server, so its controller takes its own transition, which every client is sent; `play` crossfades an NPC into a state by its full path, seen on that machine only; `state` reads what an NPC's base layer plays on this machine (on a client, the nearest NPC), its clips and whether it is the state named |
| `ai.loadout [metres \| hold <npc id\|nearest> <weapon\|own> \| grip <weapon> <x y z> <pitch yaw roll> \| hand <npc id\|nearest>]` | The weapons mods give NPCs (`NpcWeapons`; the command is there once a mod registers one) and the NPCs this machine runs within metres of its player (30 unless given, every one on a dedicated server), each with what it holds here and should hold and its club's damage and weight against its own; `hold` puts a weapon in an NPC's hand on the server, which tells Modstoke clients; `grip` moves the weapon's model in the hand on this machine, for fitting it; `hand` reads the hand a weapon goes in, in its pose now (the node's place and scale, the bones above it and the meshes under it in its frame, its blows), for fitting a model there |

What is known not to work or is unchecked: no cannibal or mutant swims or wades by itself beyond ankle depth; a
throw's own steps can carry a thrower further in. Multiplayer with a joined vanilla client has not been checked.

### `NpcGatherings`: a family's evening at home

`NpcGatherings` keeps members of one village family at parts for a while and breaks the whole of it up at the first
alarm, on the authority:

```csharp
var evening = NpcGatherings.Begin(familyId, "evening at the fire");          // 0 when it can't (no village, eight open)
NpcGatherings.Give(evening, npcId, "WorldSitByFire", 30, NpcGatheringTarget.Fire);
NpcGatherings.Give(evening, dancer, "DanceInVillage", 80, NpcGatheringTarget.Fire, "Dance by Fire");
NpcGatherings.Give(evening, man, "FightClub", 60, NpcGatheringTarget.Ring);
NpcGatherings.Give(evening, other, "ClapForFriend", 15, NpcGatheringTarget.Npc, targetNpcId: dancer);
NpcGatherings.Ended += ended => Note(ended.Reason, ended.NpcId, ended.Player);
```

- A part is one of the game's own groups for one member, for so many seconds, aimed at the village fire (`AtFire`),
  the ring (`AtRing`), another member (`AtNpc`) or the group's own target (`OwnChoice`). Giving a member another part
  replaces its first; giving the same one again sets its time afresh from now, without asking the member again.
- While a gathering is open the family's wanders are held (`WorldExplore` and the women's, `WorldGoToScenicZone`,
  `LookAtView`, `WorldPray`, `TauntBoundEnemy`): without that the game's own choice of a walk about takes a man from his
  sit by the fire within seconds (seen in game: the men sat only once their walk was held).
- `Begin(familyId, name, NpcScope.Npc(member))` opens a gathering whose wanders are held for that member alone, so the
  rest of the family goes about its day (Wilds' war-club maker at the fire); `Begin(familyId, name)` holds the family's.
  A scope of another family, or of everyone, answers 0.
- `GiveSeat(gathering, npcId, group, seconds, seat, thought)` gives a part at one seat of the village fire, held for the
  member before each ask (`NpcActions.HoldSeat`): the game's own sit takes a free seat at random. He counts as at his
  part only at that seat. One sitting by the fire at another seat of his own accord is stood up first; while someone
  else holds his seat he is asked again four seconds later; a fire with no seat within a metre of the place drops the
  part. Wilds' war-club maker sits at the seat his family's work spot is laid round.
- Four times a second the runner looks at each member: one at its part is left to it; one between thoughts or at an
  idle (a fidget, a wander, a crouch at its hut, a sit, a prayer, the long call) is asked again four seconds after the
  last ask; one the game has busy with something of its own (sleep, food, water, shelter from rain, a hunt, mourning)
  is looked at again a second later and let be. At most two asks are made a step, through `NpcActions`, so the twelve a
  frame hold too. A rig without the group, or a village without a fire or ring, drops that part at its first answer; a
  refusal or nothing to act on yet is asked again.
- It ends, raising `Ended` with the reason, the member and the player, as soon as a member is alerted to a player
  (`Searching` or above in `NpcAwareness`), goes into one of the game's combat states, or is hurt by a player or an NPC
  (two of the family slapping each other in the ring is not a wound). The game's own alarms then run as they would:
  nothing is held. `End(id, why)` ends one with `NpcGatheringEnd.Ended`; a world closing ends them with `World`.
- `CopyParts`, `IsOpen`, `GatheringOf(npcId)` and `Count` read them. Nothing is saved and nothing is sent to clients:
  what a client sees is the game's own groups on the server's actors.

### `NpcFights`, `NpcFire`, `NpcBodies` and `HeldTools`: what happens around the NPCs

Authority only, game thread; each raises its events on the next NPC tick, outside the game's own call.

- `NpcFights.HurtByNpc` and `KilledByNpc` give every hit one NPC lands on another as an `NpcHit`: both ids, types and
  families, the health it removed, whether it killed, how (melee, ranged, explosion, other) and the metres between
  them. It is read at `VailActor.ServerProcessImpact`, beside the player hits, from the hits no player dealt whose
  source stimulus is another actor's; one the game gives no source for is only counted. Fights happen between full
  actors near a player only; the offscreen simulation has none.
- `NpcFire.Started` says what caught fire (a dead body, a living NPC, a village object's fire pit, or anything else
  the game's fire reaches) and whose fire it was, read from the fire's own source: a molotov a player threw (the throw
  matched to the bottle that breaks within eight seconds and 50 m of them), a lit torch a player holds against it, a
  player's lighter, and every flame that spreads from one of those. A fire nothing saw begin, such as a village lighting
  its own pit at dusk, has `FireCause.Unknown` and no player: treat it as nobody's. Huts and effigies have no fire of
  their own; they only break. The molotov's throw shares one compiled body with the flare's, the grenade's, the small
  rock's and the time bomb's, so the hook on it sees all five; only a molotov's own object is followed (`ai.fires`
  counts the others passed over). An origin is held only for the length of the game's call that carries it, and a
  call that throws leaves none behind past the next NPC tick.
- `NpcBodies.Changed` tells a dead NPC's body `Carried` by a player (the dead actor leaves the world while it is
  carried, which is not told as gone), `Dropped`, `Burned` to bones (with the fire's player when `NpcFire` knew it) or
  `Gone` (cleared by the game after a while or far from everyone). The game's registry lets a dead actor go well before
  its body does, so a body is followed by its own object until that is put away or given to another NPC. A body put
  down is followed again where it lies once the game shows it, so it can still be read, mourned and burned, and it is
  told burned or gone once, with the family it was carried with.
  `NpcBodies.TryRead(npcId)` reads a body that still lies near a player: where it lies, its chest (the hip on heavies
  and the fat, where the game's fire must reach it to burn it), the ground under that, whether the game mourns it, and
  whether it burns. `NpcBodies.Ignite(npcId)` sets it burning where it lies with the game's own burn, which ends in the
  same networked bones; like any fire with no player behind it, `NpcFire` names nobody for it.
- `HeldTools.Of(itemId)` classes an item as an axe, blade, club, spear, bow, crossbow, sling, firearm, fire (torch,
  molotov, flare), explosive, saw, stun or work tool, any side. A weapon registered through the SDK is classed by its
  donor, so a mod's new rifle is a firearm. `Fells` and `Ranged` are the two questions most watchers ask; `Ranged` is a
  bow, crossbow, sling, gun or grenade, and leaves out the spear and the molotov, which may also be thrown.
- Each keeps its last events, oldest first: `NpcFights.Recent`, `NpcFire.Recent`, `NpcBodies.Recent`, as
  `NpcActions.Recent` keeps the last actions.

### `NpcTruce`: a family that leaves one player alone

`NpcTruce.Hold(familyId, player)` makes every member of one family stop taking one player as a target, and
`Release` gives the game's behaviour back at once. It answers the question the game itself asks before an actor may
choose a player (`PlayerStimuli.Validate`, where the game's own red-mask rule lives): for a held pair the answer is no,
whether the actor is already fighting or not. The family's "enemy" queries then pass over that player and find what
else is hostile, so a family held for one player still fights mutants and other players beside them.

- Authority only, single player included. Nothing is written into the actor or the save: pairs last until released or
  the world closes, and a mod that wants one kept saves it itself and holds it again after a load.
- `Exempt(npcId, true)` lets one member keep seeing the players its family passes over (an envoy that must look at the
  player it came to meet). `IsHeld`, `PassesOver(npcId, familyId, player)` (held and that member not exempt), `Count`,
  `Counts` (checks made while a pair was held, and those answered no) and `Installed` read the state; `Clear` releases
  everything.
- The hook is a native detour with no managed objects in it. It is put in place by the first pair held in a session,
  so a world where no mod ever holds one runs the game's code untouched. Patching it costs about 2 ms once:
  `Prepare()` does it while a world loads, so a mod that knows it will hold pairs does not pay in the frame of the
  first one. A respawned or rejoined player has a new stimulus; held pairs follow it with each NPC pass.
- `NpcAwareness` reads a member that passes over a player as Curious at most, unless that player really is its target,
  so awareness marks and anything listening to `Changed` do not take a member that merely glanced at them for a hunter.
- Vanilla clients see only cannibals that leave that player alone. Noise, a weapon aimed at them and a light still
  reach the family through the game's other stimuli, so they may still shy from an aimed gun.

### `NpcVillages`: where the families live

`NpcVillages` reads the game's own cannibal villages on the authority: `Copy(span)`, `TryGet(familyId, out village)`
and `TryFindAt(place, margin, out village, out fromCentre)` give a `VillageInfo` with the family that lives there, the
village's centre, a radius (its furthest hut, effigy or rack from the centre, and ten metres) and whether mutants hold
it. `CopyObjects(familyId, span)` lists what it is built of by the game's object names, with the Burning and Broken
flags.

`ObjectChanged` is raised when the game tells a village object its fire was lit or it was broken in play (never for
what a save brings), once a minute per object, with the nearest player within 35 m. The game records nobody for it, so
that player is a guess and a mod should treat it as one. Only objects with a fire pit burn: the game ties a village
object's burning to its camp fire (`CampFireStimuli`), which the village lights itself (`CannibalVillage.UpdateLightFires`)
and any fire can light. Huts and effigies have no fire of their own; they break.

`TryReadFire(familyId, out fire)` reads the village's own camp fire (`CannibalVillage._campFireStimuli`): where it is
and whether it burns, and its seats (eight at village 30) and how many are taken. The village lights it itself,
checking every half game hour, whenever no player stands within 30 m of it and one of its people does, and it burns for
some game hours; one who sits down by it lights it too. `CopyFireSeats(familyId, span)` gives where its seats lie (on a
ring about 1.7 m out at village 30), the places `NpcActions.HoldSeat` holds. `TryReadRing(familyId, out ring)` finds the slap-fight ring
within 30 m of the village's centre (fifteen villages have one), with its distance, the game hours it still rests after
a fight, whether a fight is on or a fighter waits, who came in first and second (any family's men), and its two
fighters' places and how many are held; `OpenRing(familyId)` is the game's own reset of that rest. The game counts a fighter in only when his run tells it he arrived, which it seldom does; `TakeIntoRing(npcId)` makes that call for a man standing within `RingReachMetres` (4 m) of the ring: the first in waits, the second starts the fight. Take both fighters in together: one taken in alone may be counted again by his own run, as both fighters. The rings are looked for while the world loads. `IsNight` is the AI's own night, which the dance by the
fire and the sleep in the huts wait for.

`VillageInfo` also carries the game's zone key (`ZoneId`, what the village save uses), the scene name (`Name`, such as
`CannibalVillage-30`, the same on every machine), `MaxPopulation` and `Population`; `VillageObjectInfo` carries `Shown`
(the game's own test) and the `Hold` on it.

**Holds and growth.** Every village piece has the game's own growth fields (start day, population, chance, lifetime,
cooldown), which its daily check reads to show or hide it, networked and saved with the village. A hold is a change of
those fields the daily check agrees with:

- `Hold(owner, zoneId, index, VillageHold.Hidden)` takes the piece down now and keeps it down;
  `VillageHold.Shown` stands it up (as soon as nobody stands within 8 m) and keeps it; `Native` puts the scene's fields
  back. `SetGrowth(owner, zoneId, index, VillageGrowth?)` writes the five fields (null: the scene's), and the game shows
  and hides the piece itself. `SetMaxPopulation(owner, zoneId, int?)` changes how many may live there, at most four over
  the scene's and twelve in all. `TryReadObject` and `TryGetZone` read; `Release(owner, zoneId)` gives back every
  hold the owner keeps there (zone 0: everywhere), the population cap included, now and in the save.
  `new VillageGrowth()` is the shipped "day 0, anyone, always"; `default(VillageGrowth)` is a 0 % chance.
- Only huts and lookout towers: a stake holds a captive, a fire pit is the village's fire and a prayer effigy takes
  offerings, and the game ties those to the piece; they are refused with that reason. A mutants' village is refused,
  and a takeover gives back every hold on it and its population cap.
- Holds are kept in the world save (`modstoke` / `villages`) with the mod that asked. A mod declares it keeps holds
  with `NpcVillages.Own(modId)` at start; a hold whose owner is not running is left in the save and not applied
  (`not applied: owner ... is not running`). The Loader's own (owner `modstoke`) always apply.
- A load does not re-roll pieces: the game restores each piece's shown flag. A piece saved hidden would be shown again
  at the first daily check after a load, so it is held hidden as it loads and let go once the save's holds are known if
  none keeps it (35 such pieces in the AI test world, stakes the game itself took down). A save opened without the
  Loader gets the scene's fields and the next daily check shows the piece again.
- Shipped data is not all "day 0, anyone, always": the creepy stakes are day 0, three people, 50 %, three days'
  lifetime, two days' cooldown.

### `NpcFamilies`: which family is which

`NpcFamilies.TryGetKey(familyId, out FamilyKey key)` keys a family by the number the game saves with its people and its
newest member's durable id then (`family 231 1762`); save `key.ToString()` and read it back with `FamilyKey.TryParse`.
`FamilyOf(key)` is the number again while the game still lists any of the people the key was made from, and 0 once it
lists none (the number is nobody's here, or a new family's). `Revision` changes when a world loads and is 0 while none
is: bind again then. A village is where a family lives, not which family it is: the game names as its family the last
family whose people it adds to the zone, and the family that lived there goes on beside it under its own number.
Authority and game thread, while a world is loaded; `ai.families [family]` lists whose each village is and the families
keyed so far.

### `StructureEvents`: what was built and destroyed

`StructureEvents.Changed` tells every free-form structure built or destroyed in play, on the authority:
`StructureChange(Structure, Token, Kind, Element, Position, Destroyed, Origin, Player, NpcId, FamilyId, Guess)`.

- `StructureRef(TypeId, InstanceId)` is the game's save key. It stays the same across a save and a load, but the game
  renumbers a type's keys when one of its structures goes (the last one takes the gone one's number), so a key kept
  for long can name another structure: check one by where it stands. `Kind` is Wall, Palisade, Gate, Door, Floor, Stairs,
  Ladder, Bridge, Fence, Spikes, Effigy (the cannibal heads and totems), Fire, Shelter, Raft or Other; `Element` the
  first element's name. `Token` is the structure's GameObject instance id, which `NpcBuild` results carry too.
- Who built it: an `NpcBuild` call (Npc, with the NPC and family), the game's own NPC calls (a cannibal's effigy:
  Npc; Kelvin's fire, shelter or wall: Companion), a joined player's placement request (Player), or this machine's
  player within 30 m (Player). Who destroyed it is not something the game records: the nearest player within 35 m,
  with `Guess` true. Blueprint (screw) structures are not free-form; their completion is `StructureCompleted`.
- The game's callbacks are taken once the world's structures have loaded and given back before the world closes, so a
  load or a quit costs nothing; `Loaded(count)` is raised once (`[Structures] 53 structure(s) came with the save`). A
  callback copies a few fields into a ring; `Changed` is raised from the Loader's tick at the end of that frame, never
  inside the game's code. A new structure has no elements when the game registers it, so its kind and element are read
  at the end of the frame.
- `TryRead(ref, out info)`, `TryFindAt(place, radius, kind, out info)` and `CopyNear(at, radius, span)` (at most 32)
  give `StructureInfo` with its top and base height (world metres), health (0 to 1) and whether it is complete.
  `CopyNear` reads the first 256 colliders the physics query finds (every log is one), each structure once, so near a
  large base it can leave out structures further in. `CopyKeys(typeId, set)` adds the key of every standing structure
  of one type in one pass over the game's list, for checking many saved keys at once.
  A `CopyNear` over 2 ms puts a mark on a running performance capture (`structures-near-slow`) with its parts: the
  query, finding each collider's structure, the reads (the slowest by part), the hits let go of and the rest, and
  whether either runtime's collector ran inside it.

### `NpcBuild`: what Kelvin and the cannibals build

`NpcBuild` runs the game's own NPC build calls (`IConstructionVailActions`) on the authority, so the result is an
ordinary saved structure every client sees: `Effigy(at, yaw, buildId)`, `StartPalisade`, `AddPost(palisade, at)`,
`Sharpen(palisade, near)`, `Fire`, `PutOut(fire)` (the flames go and a burnt-out fire stays), `TryReadFire(ref, out
lit)`, `TryFindFire(at, out ref)` (the fire standing within half a metre of a place, by its key now), `Shelter` (a
tarp), `Destroy(ref)`, `Gate(palisade, from, atLast)`, and the placings past Kelvin's calls: `Spikes(at, yaw)`,
`Ladder(wall, from)`, `Bridge(beam, beam)`, `Blueprint(recipeId, at, yaw, fill, by)`, `Stock(near, itemId, count)` and `Take(near, itemId, count)`. Each answers `NpcBuildResult` with the token and
key, and at most one starts a frame (a second answers Budget). `CopyBuildables` lists the game's cannibal build data:
the three heads and the seven totems the game ships switched off; `Effigy` builds any id (an id out of range is refused,
where the game would quietly clamp it). `TryPlace(near, clear, out ground, out reason, away)` finds clear ground the way
the game checks its own effigy spots: the nearest ground its NPCs walk outside player bases, up to 8 m from the place,
with `clear` metres of room above it (0 asks for none). With `away` above 0 (at most 12 m) it also refuses ground with
anything built that near but fires and effigies (walls, floors, blueprint builds, whoever built them), and the reason
names the nearest. Ground the sea washes over (under 0.3 m above the game's sea level) or in a lake's or river's water
is refused, where the game's own check would take the sea floor.

- `Fire` lays the same pieces as the game's own `BuildFire` (the fire structure, its fire piece, two sticks, and two
  frames later its flames), but a frame apart: the game's call does them in one frame, 2 to 3.9 ms in play. The
  result's key is good at once and the fire burns about five frames later. The fire piece is made ahead while the
  world comes up, under an object that is off so none of its code runs, and only wakes when laid; another is made
  after each use, in a frame no build has taken. In play each piece took 0.05 to 0.8 ms once the session had laid a
  fire; the first fire of a session took 0.9 to 2 ms for its structure and 1.8 to 2.1 ms for its flames until the
  warm below; after it 0.6 to 0.83 ms for the flames.
  `ai.build list` shows the fires being laid, whether a spare is ready and how many fire structures stand in the world.

- `AddPost` stands each post on the ground at its place as `StartPalisade` stands the first. The game's NPC call puts a
  post's middle where it is told, so a post given the ground stood half sunk, a stub of about 1.2 m; `AddPost` raises it
  half the post's length less what it sinks, as the game raises a palisade's first post off its ground point. The 45
  posts of a 4 m ring stood 2.2 to 2.7 m on sloping rock. In the one two-log ring tried a second post asked at the same
  place did not stack on the first. Kelvin's finished walls are not measured yet.
- `Gate(palisade, from, atLast)` sets a gate into a palisade the way a player's gate placement does: the game's own
  `TransformDefensiveWallIntoGate` with its target filled as the placement fills it (the side the builder stands on,
  and the gate's own link on that side, turned with the gate when it hangs from the last post), then the log across it
  from the game's gate placement. In one step the palisade goes (told as taken down by the builder) and the gate stands
  finished under a new key. It is saved and comes back on a fresh launch, and after leaving to the title and
  continuing (the Armory holds its art unloads while the world's scenes load; see Scene loads and bundle unloads).
  Refused where the game offers a player no gate: a palisade of other than five posts, one not straight
  or with gaps, one joined at its sides or holding up other builds.
  Left at its defaults the game's target has that link at Unspecified (-1), and the transform throws IndexOutOfRange in
  `SetStructureAtDir` after moving the posts and before taking the palisade down. Cold, the first gate of a session
  cost 2.4 to 2.5 ms in its frame (the transform about 2.1, the log 0.35); after the warm below, 0.43 ms. `Gate` runs
  on a dedicated server too (the rig server, from the console with the builder's place given).
- While a world comes up (single player and host under the loading screen, which holds the reveal for it, at most
  5 s; a dedicated server on its first loaded frame) `NpcBuild` lays a fire, lights it and makes a palisade of five
  posts a gate, a step a frame, far off the island at (-1950, 300, -1950), and takes them down again; nothing of it is
  told or saved. It held the reveal 1.1 to 1.4 s and cost at most 2.2 ms a frame there, so the first fire and gate
  in play run warm.
  It also builds the game's two heads (effigies 0 and 1) through the same call as `Effigy`, so the first effigy after a
  load cost 1.47 ms (2.58 cold), and puts down a ghost of each blueprint named with `WarmBlueprint` (below).
- `Spikes(at, yaw)` stands the game's defence spike (`GetNewDefenseStructure` with the sharpened stake of the sharpen
  placement). `Ladder(wall, from)` leans a stick ladder on a log wall from the builder's side: the ladder and the wall
  hold each other (the wall by its face, link 4 or 5, one ladder a face), and the rungs follow a frame apart, as many
  as the wall's height takes (5 on a six-log wall). The game has no ladder for palisades, so they are refused.
  The ladder faces along the wall, turned by the face it is on, as the game's `SetupLadder` places it, so its rungs lie
  flat on the face.
- `Bridge(beam, beam)` strings the game's rope bridge between two beams: the rope from the side of each beam facing
  the other, with both its strands (one strand, as the placement adds, reads unfinished at half health), then the
  floor hung under it and its planks a frame apart through the game's floor placement. Refused for anything but two
  standing beams, a side already holding a rope or floor, and past the game's longest bridge. Each plank goes where the
  floor's own placement finds a place, from one end to the other, each point on the rope asked first (up to eight asks a
  frame), since a point with no place near it got a plank at the world's origin. The game's count can be one more than
  the places the floor has (10 of 11 on a 6.9 m rope), so the answer says "up to" that many. The rope and its planks
  come back after a reload. Cannibals walk graph 0 (mask 1), the graph a base's or bridge's walkway
  (`NavMeshCustomMeshAdd`) is added to. A bridge floor's walkway is an object of its own, made once the floor is
  finished, and its links to the ground appear after the next load (`ai.build graphs <ref>`).
- `Blueprint(recipeId, at, yaw, fill, by)` puts down the ghost of a blueprint of the game's book as a player places one
  (`PlaceStructureNode`) and fills it an ingredient a frame through the node's own `TryAddItem`, as Kelvin fills one;
  `FillEnded` tells how it ended (built only when the last item finished it, not when the ghost went before), and
  `CopyRecipes` lists the book (99 recipes). The last item finishes the build inside the fill, so what it becomes is
  told as built by `by`. The small raft, weapon rack, small platform and stick ladder were built so in single player
  and on the rig server; of them only the weapon rack was read back after a reload. The game's ghost placement itself
  cost 1.2 to 4.4 ms the first time each recipe was placed.
- `WarmBlueprint(recipeId)` names a blueprint a mod's NPCs will place: each one named before a world loads has an empty
  ghost put down out of sight while the world comes up, waited for until the game has made its node (up to 30 frames),
  and cancelled again the game's way (`CancelStructure`), so that recipe's first placement in play costs what the next
  does (the first platform 1.81 ms, 4.98 cold; the first raft 1.39 ms, 3.15 cold). The game's own placement still takes
  about 1.8 ms each time. `ai.build warm [recipe id ...]` names them from the console, and `ai.build list` counts the
  blueprint ghosts standing in the world.
- `Stock(near, itemId, count)` puts items on the rack, shelf or holder of a finished blueprint nearest a place (within
  3 m) that takes them. A weapon rack's hooks each hang one item the way a player's hand does
  (`HeldItemStorageInteraction.TryAddItem`), in a copy of the slot the rack has for that item, so a rack takes only the
  items it has slots for, one a free hook, and the refusal lists them. A hook costs about a millisecond, so the call
  only finds the rack and a free hook: the items, a single one too, go up a hook a frame from the next, and `StockEnded`
  (`NpcStocking`: token, item, hung, asked, detail) tells how many went up in all (`Hung`). Any other holder takes them
  in the call through its drop target (`IVailDropTarget.TryAddItem`), the way Kelvin stocks one. The items are the
  authority's, saved with the rack and seen by every client. A weapon that takes its donor's place
  (`WeaponItem.ReplacesDonor`) has the donor's rack slots: stock it by its own id (the Armory's 2001, not the game's
  355). `CopyStock(near, span)` gives what the racks, shelves and holders within 3 m of a place hold, an
  `NpcStock(ItemId, Count)` for each item.
- `Take(near, itemId, count)` takes up to 12 items off the holder nearest a place (within 3 m) that holds them, the
  way a player takes the last one put there but into nobody's hands (`InWorldLayoutItemGroup.RemoveItem`): a log
  holder's logs, a stick rack's sticks. Weapon racks are left alone. The answer says how many came off.
- `TryFindBuilt(near, recipeId, metres, out at)` says whether a finished blueprint of a recipe stands within some
  metres of a place, and where: the game names a finished blueprint for its recipe (the `StorageLogsLargeRecipe` builds
  a `StorageLogsLargeStructure`) at the top of its hierarchy, and a ghost still filling is not one. It reads the
  physics scene, so call it now and then, not every frame. The console's `ai.build built <recipe id> [metres] [x y z]`
  shows it with what else stands there.
- `Plant(npcId, at, yaw, buildId)` is the played route: the game's own build spot is put at the ground found, and the
  NPC runs `PlaceEffigy`, the game's walk to it. An NPC whose rig has effigy hands carries a head on the way and plants
  with the game's 4.8 s clip; the clip's "place" builds `buildId` there instead of what it carried. The village males
  of the AI test world have no effigy hands: they walk out and the mark is built as they arrive. `PlantEnded` tells the
  outcome (Planted, Taken, Fought, Died, Lapsed, Cancelled); a curious glance is not a fight, and a planter the game
  takes offscreen keeps its order until its time is up. `CancelPlant(token)` calls one off.

### `WorldTrees`: standing trees and felling

`WorldTrees.Find(centre, radius, span)` gives standing trees nearest first, leaving out tree houses, trees Kelvin or a
mod has reserved (`Reserve`, `Release`) and any tree with something built within 8 m; every tree it gives is checked,
and at most 24 are checked a call, so a crowded spot can give fewer than asked. `Fell(tree, direction, by)` fells
it the game's way (`TriggerTreeFall`, then the break, as Kelvin does): the stump, the falling trunk, logs, the event to
every client, the save and regrowth stay the game's. A tree falls only where a player sees it (within 150 m, the ground
and walls clear between his eyes and the trunk), one fall every ten seconds for each family (`Budget` until then). A
tree no player sees stands while its place is loaded, left out of `Find`, and becomes its stump once the place unloads,
recorded into the world's save (`TreeFellResult.Waits`; `Felled` tells it then); a save made while it waits records it
as its stump. `Fell(TreeInfo, direction, by)` takes a tree `Find` gave: one whose place no player has loaded becomes its
stump by its state alone, recorded into the world's save (`WorldObjectLocatorManager.RecordState`) and sent to clients,
so it stays a stump after a reload and `Find` leaves it out; the form that takes a locator answers `NoTarget` there. A
fall asked here does not count in the island's tally of trees cut by players (`PlayerCutTrees`); its noise is made at
this machine's player, as Kelvin's are.

`Felled` names who felled each tree: this machine's player and joined players (from `TreeFelled`), Kelvin (Companion),
an NPC through `Fell`, and a fall in the game's code from an NPC's weapon. **`TreeFelled` stays a player's own event**
(this machine's, or on the server a joined player's): a fall asked through `Fell`, Kelvin's, or one whose impact came
from an NPC is not told as it. `TreeFall.Locator` is the tree's locator only for a fall asked through `Fell`; every
other fall is told by its place, with an empty locator.

### `NpcTrees` and `NpcLogs`: work at trees, bushes and logs

`NpcTrees` sets an NPC to work at a tree or a bush with the game's own walk, on the authority and the game thread, and
tells when the work ends. Who works where, the clips the NPC wears (`NpcClips.TryWear`) and what it holds
(`NpcWeapons.TryHold`) are the mod's:

```csharp
WorldTrees.Reserve(tree.Locator, "mymod", 300);
NpcClips.TryWear(man, "mymod.felling");                       // the swing, if the mod brings one
NpcWeapons.TryHold(man, "mymod.axe");                         // what he holds, if the mod gives him something
NpcTrees.Chop(man, tree, new TreeFeller(TreeFellerKind.Npc, default, man, family));   // walk up, 6 blows, it falls
NpcTrees.Pick(man, bush.Position);                            // walk up, one crouch (9 s at most)
NpcTrees.Ended += ended => Note(ended);                       // Done, Blows, Seconds, Why, Player, Waits
```

- The walk is the game's bush search (`InvestigateBush`: walk up, face it, crouch), aimed at a spot of ours on the trunk
  or the bush (a `WallClimbBoostStimuli`, which no group of the game looks for, so only the NPC sent comes), turned at
  each step within reach to face the place from where the NPC stands, since the walk turns the NPC the way the spot
  faces. A man who stands at his tree is put in the door knock's slot (`DoorKnock`) by its parameter, which the game
  sends on to every client, and kept from the crouch. If the walk has not turned him to within 12 degrees of the trunk
  in 3 s, he is turned to it with the game's own turn (`MoveState.SnapToFaceDirection`) as the knock starts, and again
  whenever he is more than 15 degrees off it while he swings: an actor's move state sets his transform every frame, so
  turning the transform does nothing. The knock's own group (`CombatKnockOnDoor`) belongs to the fight state, and the
  game drops it for a man going about his day. At a bush the crouch is the walk's own, started by its parameter only
  where it has not come within 3 s. Regular males, Frank, Henry, Igor and Eddy have the walk; other rigs answer
  `NoBehaviour`. At most 16 work at once.
- Blows are counted by the slot's beat: the first 1.55 s into `DoorKnock`, then one every 1.65 s, six an entry. At
  `BlowsToFell` (6, one entry of the slot) the tree is felled with `WorldTrees.Fell`; while his family's fall waits its
  turn he swings on. A tree no player sees ends the work at once (`Done`, with `NpcWorkEnded.Waits` set): it stands,
  with no logs, until `WorldTrees.Felled` tells its stump, so count the fell then; a save made while it waits records it
  as a stump. The game's own fall (`TriggerTreeFall`) takes 10 to 27 ms in its frame (measured in play).
- The game's wanders (explore, the scenic zone, the view, prayer, a sit at the hut or the fire, the walk home) are held
  for the NPC while it works. Work ends when it is done, and when the NPC dies, leaves the full simulation, is alerted
  to a player (`Alerted` or above in `NpcAwareness`), goes into a fight, is hurt by a player or an NPC, or has not
  started within 150 s. `Stop(npc)` ends it; `TryRead` and `CopyWork` read it (`NpcWork`). `Pick` holds the crouch for
  `seconds` (1 to 9, 8 unless given). The log line that ends a felling gives how far he faced off the trunk as his blows
  landed and his first turn off it after a blow; one that ends in a fight, a haul's too, names the game's group and its
  target, and whether that is a player the family holds to a truce (`NpcTruce`).
- `FindBushes(centre, radius, span)` gives the berry bushes the game has spawned near players, nearest first, with the
  item each gives (`Blueberries`...).

`NpcLogs` drags loose logs home with the game's own log drag (`StealLog`: walk to the log, take hold of an end, pull it
backwards; women and Elise). `Find(centre, radius, span)` lists the logs lying near players that she can take now,
nearest first: none anyone holds and no section still joined to the rest of a fallen trunk (`Skipped` says what it
passed over); `Find(centre, radius, span, wanted)` takes only the logs a filter accepts by id and place
(`Func<int, Vector3, bool>`) before the nearest fill the span, and a log it refuses is read no further and not counted in
`Skipped`. `Drag(woman, logId, home, homeMetres)` sends her to one of them, only where her kind's navigation reaches it
from home (`NoTarget` when no ground she walks on within 8 m of the log joins home's). Her drag is a copy of the game's
whose walk may end 1.5 m off the log and leave her village's bounds, where the game's own ends within 0.2 m of it and
keeps inside them; the copy is made while the world comes up, from the women's rigs in the game's actor pools, and a
send is timed as `Npc.Logs.Drag`. The game pulls a log out through the end
she takes hold of (`LogInfo.Pull`), whichever way she came, so a log whose pull points more than 15 degrees from home is
turned about the ground's normal under its middle until its pull points home, and set down clear of the ground under
both ends (terrain, rock or a building): as she is sent, and again only once she has set it down. A log turned across a
slope rolls, so it is turned only where it would then lie across a fall of 10 degrees or less, on ground of 30 degrees
or less, with neither end meeting a rise and its core clear of rock, walls and other logs; elsewhere it is left as it
lies, and `Drag` refuses one pulled more than 90 degrees from home with `NoTarget` (send her for another). When she sets
it down short of home she takes hold again, once the game's drag has let go of it. A log that goes more than a metre
under the terrain is put back where it last lay still and the haul ends. A haul ends when the log lies within
`homeMetres` of home, when she stops as work does, when the log is gone or went under the ground, when it has come no
nearer home for a minute, when she has come no nearer it for 30 s on her way to it and when she has not taken hold
within two minutes; `Ended` tells it (`NpcHaulEnded`). However it ends, a drag of hers still running is interrupted, so
she lets go of the log where it is. `NpcHaulEnded.Stuck` marks a log that would not come: no nearer home for a minute,
she no nearer it for 30 s on her way, never taken hold of, or under the ground a second time; sent again, she fares the
same. Wilds sends nobody for such a log again, and counts one that stopped within
20 m of the village fire as home. At most eight haul at once. Logs of a player's fell and of an NPC's fell through
`WorldTrees.Fell` have reached home in play.

### `NpcClimbPlaces`, `Borrow` and the barrier read

- `NpcClimbPlaces.Add(centre, right, out id, width, length, seconds)` puts the game's own climb place (a `WallStimuli`,
  set up as a wall's) anywhere: regular and named males climb it with their own clips when it lies toward where they
  are going. The game checks only that its top and sides are clear: put one only on a real face no higher than a vault.
  Width 0.3 to 4 m along the edge, length 0.5 to 4 m across, as `Copy` gives them back. Session only, at most 32.
- `NpcActions.TryReadRig(npcId, out NpcRig)`: Male, Named, Heavy, Fat, Female, Muddy, Mutant or Other.
  `NpcActions.Borrow(scope, group, force, reach, needs)` runs a group the NPC's own controller lacks, taken from a rig
  that has been near a player this world, when the NPC's animator has every parameter named in `needs` (the bash
  `AttackStructure` sets `AttackWall`). A borrowed run the NPC has not taken up in 3 s is stopped with a step back and
  refused to that rig for the session (its body cannot run it); one still running with nothing to show for 20 s (with
  a target: the target lost no health) is stepped back and may be asked again.
- `NpcActions.TryReadBarrier(npcId, player, out NpcBarrier)` says whether the NPC's own navigation reaches the player
  (the game's path test on its graph) and, when not, what is in the way: a cast chest to chest (then knee to knee for a
  low piece) at a player's structure gives its kind, its height from the ground on the NPC's side, whether its climb
  place is clear for this NPC and it is no higher than `VaultMetres` and not spiked (Climbable; a window counts when its
  own climb place is clear, whatever the wall's height), whether it is a window, whether NPCs may break it (Bashable:
  structure damage on and a player's piece), its health, and what the NPC's rig can do (CanClimb, CanBash,
  BashBorrowed). Nothing built in the way is Kind None (a rock, a cliff, water); no ground under the player is said so.
  Each read is one or two casts and two nearest-node queries; what a structure is (its climb place, window, sharpened
  tips, whether NPCs may break it) is kept for 30 s. `VaultMetres` (2.8 m) was measured on player log walls, counting
  the beam's log: two logs (0.85 m) cut no path; three and four (1.3 and 1.75 m) cut paths but get no climb place, so
  they are broken, not climbed; five logs and up get one, and the game's climb took a male over five (2.2 m), six
  (2.65 m), seven (3.1 m) and eight (3.55 m), the last with a leap no body could make. A palisade of full logs
  (LengthScale 1, the logs of Kelvin's palisade) stands 2.3 to 2.6 m with a climb place, under the vault: a male came over
  its gate in a siege. (An earlier fixture saved its posts a metre off the ground, at 3.9 m.) The first read of a world is run on throw-away input while the world comes
  up; a world that comes up without a wall has its first wall, palisade or gate read once ahead, a step a frame, as soon
  as it is built (2.2 ms in one frame in play before; `Npc.Barrier.Warm`). `Npc.Barrier.Path`, `.Cast`, `.Piece`, `.Describe`,
  `.Pieces` and `.Climb` time its parts.
- `NpcActions.Climb(npcId, wall, window)` asks the structure's own climb place for a spot first (so two climbers never
  take one) and runs the rig's climb with it as the target, through the same call the game's own choice makes.
  `NpcActions.Bash(npcId, piece)` runs a bash with that piece as its target, through the same call. The game's swing
  lands on the piece in front of the NPC: asked for a piece 2.3 m along the side from the one he stood at, the one
  before him lost the health (1 to 0.58 in 30 s) and the asked one none, so ask for the piece in his way. The rig's own,
  or for a rig without one (the women) the regular male's `AttackStructure`, borrowed where its animator has
  `AttackWall` and watched like any loan (getting somewhere while the piece loses health). Refused while
  `StructureDamageAllowed` (the game's Structure Damage setting) is off, and for a piece without the game's
  `PlayerStructureStimuli` (one NPCs may not break).

### `NpcClips`: clips of a mod's own on the NPC rigs

- `NpcClips.TryReplace(owner, bundleFile, clip, nativeClip, out problem)` loads the clip named `clip` from an asset
  bundle beside the mod's assembly and plays it wherever an NPC controller plays its own `nativeClip`. Build the bundle
  in the game's Unity (2022.2.16f1). Every rig is Generic: a clip binds by transform path under the rig's Animator, so
  it is made on that rig's skeleton and keys every bone the rig's own clips move, or the rest of the body drops to its
  bind pose in that state.
- A clip takes over a state the controller already has, on the server's controller (`...ControllerDynamic`) and on the
  clients' copies (`...ControllerNetwork`), which hold the same clips. The game's replicator (`CoopMecanimReplicator`)
  sends a client the transitions the server's animator takes, never a clip, so a machine with the clip plays it in that
  state and one without it, a vanilla client among them, plays the state's own clip with nothing logged. Pick a state
  whose own clip is a fair stand-in for players without the mod, or one the game never plays, and keep the clip as long
  as the one it replaces so the state's exit times hold everywhere. A new state needs a rebuilt controller, and a
  vanilla client could not follow it.
- Start the state on the server through the controller's own transition: set its parameter (`Animator.SetBool`, as the
  game's actions do) while the animator is in a state that has that transition. A state entered by `CrossFade` from
  code plays on the server's machine only; no client is sent it.
- Each machine gives its own animators the clips, the server and every client: one override controller per controller
  of the game's, handed to each animator, which keeps its state and time. The overrides are made while the world loads
  (after `VailWorldSimulation.Start`, which runs on clients too), one for the controller of every NPC type in the
  world's actor pools: the AI's own on the server and in single player, the network copies a joined client's NPCs
  wear. A stand-in animator then wears each one, since the first animator to wear an override sets up its bindings
  (2.3 ms for the male rig's); the whole step took 7.4 to 8 ms under the loading screen in single player and on the
  rig server. An animator gets its override as its actor wakes on the authority (`NpcDirectory.Activated`) or its
  copy attaches on any machine (after `CoopMecanimReplicator.Attached`), at most 0.6 ms of hand-overs a frame (0.3 to
  0.6 ms each). A controller no pool names is made when its first NPC appears, and logged. `ai.anim` says what was
  made and when; `ai.anim apply` still hands the clips out by hand.
- `NpcClips.TryReplace(owner, bundleFile, clip, nativeClip, set, out problem)` puts the clip in a named set: 1 to 64
  lowercase letters, digits, '.', '_' or '-'. The name goes on the wire, so start it with the mod's own name, and
  register the same sets on the server and on clients. The form without a set (or a null one) fills the default set,
  which every NPC wears; a named set is worn on top of the default, only by the NPCs put in it, so a state the game's
  own AI also plays keeps its own clip on everyone else. There is one override for each controller of the game's and
  set, made and worn by the stand-in while the world loads as the default's are; Wilds' felling swing is the set
  `wilds.felling`.
- `NpcClips.TryWear(npc, set)` (authority) puts an NPC, by its durable id (`NpcInfo.Id`), in a named set, or back in the
  default with null. It is false off the authority, for a set no mod registered there, and for an NPC that is not a full
  actor now. The NPC keeps the set offscreen and back until it dies, the world ends or another call changes it, and its
  animator is handed the set within frames. A body put back in the default keeps the set's clips until its actor sleeps
  in its pool, since the game's own controller back costs an awake animator a whole rebuild (1.8 ms on a body, 1.8 to
  5.9 ms as a felling ended, against 0.5 ms for a set going on; 0.01 ms asleep). A living NPC gets the game's own
  controller back at once, since a set's slots are states the game plays too. `ai.anim` counts the animators keeping a
  set.
- The authority sends Modstoke clients the NPCs in a named set by network entity in one world value,
  `modstoke/npc.clips` (8 bytes an NPC, grouped by set), at join and within half a second of a change. Each client hands
  a copy its set as it attaches or when the list changes; a client without the set shows the default, and a vanilla
  client the state's own clip, with nothing logged.

### `NpcWeapons`: what the NPCs hold

`NpcWeapons` puts a mod's weapon in an NPC's hand in place of the game's bone clubs, with its own look, damage and
weight. Register the same weapons on every side; game thread.

- `TryRegister(id, new NpcWeapon(itemId, damage, weight, gripOffset, gripEuler), out problem)` while the mod starts, the
  same on the server and on clients, under a net id that starts with the mod's name (1 to 64 lowercase letters, digits,
  '.', '_' or '-'). `itemId` is the game item whose model the NPC holds (477, the crafted club, for Wilds' war club); a
  NaN damage or weight keeps the rig's own (35 for a male's club), and damage is before the world's enemy damage
  setting. `gripOffset` (metres) and `gripEuler` (degrees) move and turn the model in the frame of the hand's weapon
  node, where the bone clubs sit.
- `NpcWeapon.Model` (`new NpcWeaponModel(owner, bundle, code, textures, scale)`) shows a model of the mod's own instead
  of the item's: the prefab `code` from the bundle file `bundle` beside the assembly `owner`, drawn as `ItemArt` draws it
  with the texture set `textures` (its own code's when null), at `scale` on the hand's weapon node, which is not the
  world's (about 0.83 draws a model of real size at real size in a male's hand, about 0.735 in the heavy's). `itemId` is
  then the item shown where the model can't be, and 0 leaves the rig's own weapon in sight there; a weapon needs one or
  the other. Only a weapon with such a model goes in the heavy's right hand, which has no chooser: while he holds it his
  club's own renderer draws the model's LOD0 at the grip (his `VailActorLods` keep turning it on and off, and the boat
  engine still hides it), his `RightClubMelee` blows deal its numbers, and his club gets its own mesh, materials and pose
  back as any holder gets his own weapon.
- `ItemArt.TryGetTemplate(bundle, code, textures, out template, out problem)` draws the prefab `code` with another code's
  texture set, which several arts may share (the makes of one item), and
  `ItemArt.TryGetMaterial(bundle, code, blended, out material, out problem)` with `blended` makes the material
  alpha-blended by its BaseColor's alpha, as for a decal laid on the ground. The forms without them draw a code's own
  set, opaque.
- `TryHold(npc, id)` (authority) puts the weapon in an NPC's hand by his durable id, or gives him his own back with
  null. He keeps it offscreen and back until he dies, the world closes (the title or the loading screen comes in; the
  inventory, a book or the pause menu end nothing) or another call changes it; an actor still standing as the world
  closes gets his own weapon back. A death disarms the body at once: it shows the weapon the game gave its rig, and
  Modstoke clients are told at once. It is false off the authority, for a weapon no mod registered there, and for a rig
  that can't hold it, which keeps its own, holds nothing of ours and is logged once; one armed offscreen whose rig turns
  out unable is let go as he wakes. `CanHold(npc, weapon)` asks first for an NPC near a player: a male rig holds any, the
  heavy only one with a model of the mod's own, other rigs (the women, Frank) none. `CanHold(npc)` asks only for the
  chooser (the male rigs have it; the women, the heavy and Frank don't). `HeldBy(npc)` reads it on the authority,
  `HeldNear(place, metres)` on any side (a client knows the NPCs the server told it about and whose copies it runs).
- A weapon is an entry appended to the game's `EnemyWeaponChooser` (the male rigs' left hand) on each machine, the first
  time an actor there holds it: a copy of the mod's own model, or of the AI torch's `ItemRenderable` pointed at the
  item's asset, which loads the model under itself, placed by the grip. A `ChooseWeapon` prefix keeps the entry through
  the game's re-dressing (the night torch, a wake from the offscreen simulation) and lets the torch through. The outfit
  index the game sends and saves is never written, so a vanilla client, and a save loaded without the mod, show the bone
  club. A dedicated server shows nothing.
- While he holds it his club's `Sons.Gameplay.MeleeWeapon` colliders deal its damage and weight (`SetDamage`,
  `SetWeight`), and get their own back when he goes offscreen or dies, so the pooled actor takes none of it to another
  NPC. This is done on the authority and on Modstoke clients' copies, since a joined player's own game works out the
  blows that land on him; a vanilla player takes the game's own. Weight over 4 knocks an unblocked player down, over 5
  through a block; after a knockdown the holder hits at his own weight for 10 s. `Struck` (`NpcWeaponHit`: npc, weapon,
  damage, own, weight, player) is raised on the authority, once a swing.
- The authority tells Modstoke clients who holds what by network entity in one world value, `modstoke/npc.weapons`
  (8 bytes an NPC, grouped by weapon), at join and within half a second of a change.
- While a world loads (after `VailWorldSimulation.Start`) each item's model is found, the chooser hooked and a first
  arming rehearsed on the first NPC type of the world's pools whose rig has the chooser: its prefab is only read, and a
  copy of its hand under an object that is off is given each weapon and destroyed again (a dedicated server dresses
  none). The first NPC armed in play otherwise paid for that in his own frame (about 25 ms cold); with it, the first
  arming in play cost 0.3 ms, as later ones do. A weapon with a model of the mod's own is left out there: the models are
  made from their bundles, and a first dressing with them rehearsed the same way, in the first frame after the world's
  scenes are in (`GameRuntime.IsWorldStarting` or `IsWorldLoaded`), since a bundle read while they still load lets every
  queued scene in at once.

### `Warmup`: pay for code before the frame that needs it

The first call of a method compiles it, and the first use of a game wrapper type binds every one of its members.
In a mod that reacts to something rare both land in the frame of that event and show as a hitch of several
milliseconds. `Warmup.Prepare(types)` compiles every method of the types and of what is nested in them (lambdas
included) and the methods those call, two levels down, binding the game wrapper types among them;
`Warmup.Listeners(event)` does it for the classes of everything subscribed to an event, and `Warmup.Touch(types)`
binds game wrapper types by name. Nothing is run: code is compiled and wrappers are bound. Binding a wrapper type also
makes its interop constructor (Il2CppInterop's `InitializerStore<T>`; abstract types are skipped), which the interop
otherwise compiles the first time it wraps an object of that type (0.2 to 0.4 ms each), so the first wrap in play
costs nothing. `Prepare` binds the type each game call it follows returns, a field read's included, beside the type
that declares the call. Call them while a world loads, or use `Warmup.PrepareSoon(types)` while the mod starts:
it does the same work a few milliseconds each frame on the game thread (12 ms under the loading screen, 4 ms in the
menus and on a server, 1 ms in a world in view), so the warm-up doesn't hold the title screen back. A world loaded before that
work is done stays behind the loading screen until it is. One log line says how many methods were made ready, over how
many frames and how long each mod's share took; another, after the mods start, names the slowest starts with the part
spent loading their assembly.
The Loader does it for its own NPC code, the codex and their listeners on the loading screen. A server makes the
gameplay requests ready in its first tick while nobody is on (`Gameplay.Net.Warm`): the mods' definition digests, the
channel's own code, and for every request registered with `NetIntents.Handle` an empty one written and read back
through its codec, which builds its decoder (System.Text.Json's for a Json codec), and its handler's class compiled as
`Listeners` does. A server someone is already on at its first tick skips it.

## Managed combat contract

`Modstoke.Sons.Combat` exposes versioned pistol intents, server snapshots and a
bounded client synchronization adapter through the existing Core assembly.
Server policy remains outside the SDK. See [Managed combat protocol](COMBAT_CONTRACT.md)
for message layouts, exact-peer ownership and startup composition. The contract
does not enable strict combat or mutate native inventory and health.

## Server collision reads

`ServerWorld.TryTraceSegment` performs bounded point raycasts with
explicit layer and trigger policy. `TryMatchHitPlayer` matches a same-frame hit
to a retained native player attachment. See [Server collision reads](SERVER_COLLISION_READS.md)
for query budgets, world lifetime, synchronization and authority limits.

## Server ballistic data

`ServerWorld.TryReadBallisticWeapon` copies existing game settings and
a loaded ranged-weapon ammunition profile without loading or creating assets.
`TryReadWeaponTiming` copies the same template's fire delay, magazine and reload
flags. See [Server ballistic data](BALLISTIC_READS.md) for snapshot lifetime,
unavailable data and the distinction between initial damage and final health loss.

## World start window

`GameRuntime.IsWorldStarting` is true from the loading screen closing until the
player's view reaches the world: in this build about three seconds with no camera,
then the game's fade in, with the world, the player and the inventory already
loaded. One-time setup for a new world (models, attachments, inventory layouts)
belongs here rather than on the first frame the player sees; the Loader's own
inventory-mat models and the Client's devices and character body use it. The
player's camera only exists in the fade's last part, so setup that needs it keeps
retrying until it does. `IsInWorld` stays false throughout, so anything the player
interacts with still waits for the world.

The Modstoke loading screen lifts as soon as frames settle, part way into this
window, so setup that starts late in it can still land in a frame the player
sees. To keep it under the loading screen, hold the reveal.

## World reveal

`WorldReveal.HoldUntil(owner, ready, limitSeconds)` keeps every new world behind
the loading screen until `ready` returns true, or for at most `limitSeconds` (10 by
default) after the world has loaded. Register it once at start-up and dispose the
result when the mod stops. `ready` runs on the game thread each frame while
`WorldReveal.Covered` is true, from the world's scenes being in until the game
starts its fade in; return true when this world needs nothing from the mod, and
never wait on something that only happens once the player can see, such as
`IsInWorld` or the player's camera. A hold that runs out is logged with its owner,
and the reveal goes ahead. While `Covered` holds a long frame only pauses the
loading bar, so one-time setup can take a bigger share of each frame. The
Loader's inventory-mat models, Spacecraft's saved ship, Terraforming's saved
ground and Field Devices' tablet screen and inventory devices hold the reveal this
way. The shared SDK holds it as well while its client start-up runs: when a
world is continued before that start-up has finished at the title, SUI's
prefabs, the tooltips and dialogs and the mods' `OnSdkInitialized` callbacks
all finish under that world's loading screen. SUI's menu-button prefab is taken
from the title's single-player button, or from a copy of it kept since the title
first showed, so prefabs made after the title has gone still have one. A
dedicated server has no loading screen and never asks.

## World lifetime

`GameRuntime.IsWorldLoaded` is true while a world is loaded: the game scene is
current, not unloading, and no scene or save load is running. `IsInWorld`
follows the player's view and goes false whenever the inventory, a book or the
pause menu is open, so it is the wrong test for tearing things down. Keep
per-world objects (bodies, held models, scopes, attachments) while
`IsWorldLoaded` holds, clear them when it goes false, and use
`IsInWorld || IsWorldStarting` only to decide when a first setup may start.

## Scene loads and bundle unloads

`GameRuntime.IsSceneLoading` is true while the game loads scenes: from the
title's continue until the world's scenes are in, and for the menus' own scene
loads. Unity runs its loading queue in order, and the game holds a world's scenes
at 90% until the last one gets there, so an `AssetBundle.UnloadAsync` asked for in
that window waits behind them and the scenes queued after it never start: the
loading screen stays up for good. Hold bundle unloads while it is true and let
them go once it turns false; the Armory releases weapon art this way.

While a world loads (`IsSceneLoading`), read no asset bundle synchronously
(`AssetBundle.LoadFromFile`, as `Assets.TryLoadAssetBundle` does, `LoadAsset`, or
`.assetBundle` or `.asset` on a request that is not done): Unity finishes every
queued operation first, so all of the world's waiting scenes come in inside that
one call, a frame of 3 to 4 s. Start async reads in the menus and take the results
once `isDone`.

## PNG textures off the game thread

`PngTextures.DecodeAsync` (or `Decode` on a worker you already own) turns PNG bytes
into RGBA32 rows with a full mip chain, flipped for Unity, without touching the game
thread. `PngTextures.Create` then hands the result to the GPU on the game thread and
returns a non-readable texture. Unity's `ImageConversion.LoadImage` does all of this
on the game thread and stalls a frame for a few hundred milliseconds per 4K image.

Only 8-bit, non-interlaced grey, grey-alpha, RGB and RGBA images are decoded;
palette, 16-bit and interlaced files throw `NotSupportedException`, so keep
`LoadImage` as the fallback for files you don't control. A decoded 4K image holds
about 90 MB until it is uploaded, so create the texture soon after the task
finishes and drop the task if the texture is no longer wanted. Upload one large
texture per frame when several finish together.

`Create` costs over 20 ms for a 4K image in one call. To spread it, call
`CreateEmpty`, `Load` and `Apply(false, true)` on separate frames; destroy the
texture yourself if a later step fails. `Image.Data` holds every level's RGBA32
pixels, for a caller that compresses them on its worker and uploads blocks instead.

`Decode` also takes a `Stream`, so pass the file or the embedded resource stream
itself rather than reading it into a byte array first; the decoder reads the image
data in place and never holds a second copy of the file. `DecodePooled` (a stream or
a file path) decodes into an array rented from `ArrayPool<byte>.Shared`. Dispose the
image once `Load` has copied it or your worker has compressed it, and don't touch
`Data` after that; the next decode of a similar size reuses the array. A pooled
`Data` is usually longer than the image, so take the size from `Image.Length`.
Pooling pays off for a run of decodes (a texture set, a few atlases); for one image
kept until it is uploaded, plain `Decode` is leaner, as the pool rounds sizes up to
the next power of two.

## Photo mode

Photo mode is a free camera inside the pause menu (pause > Photo mode, or F10 in the
world; rebindable as `openacai.photo.toggle`). It moves the game's own main camera
only while each frame renders, so gameplay, aim, audio and the networked look
direction never see it, and puts everything back the moment it closes.

- `PhotoMode.Active` is true from the moment photo mode has set itself up until
  everything is back; `PhotoMode.Changed` fires on the game thread with the new
  value.
- `PhotoMode.WorldFrozen` is true while it is open in single player, where the pause
  holds the world still. Freeze world effects rather than hiding them then (keep the
  particles, stop advancing them), so they are in the shot; a mod that hides its
  effects whenever the pause menu is open makes them vanish from every photo. Online
  the world keeps going and `WorldFrozen` stays false.
- Renderers and lights parented to the main camera (a held device's mount, overlay
  quads) are hidden for the photo camera's cull automatically, so nothing floats in
  front of a free camera.
- A mod that takes the view with a camera of its own (a vehicle, a cockpit, a
  cinematic) keeps it: photo mode refuses to open while `Camera.main` is not the
  player's camera.
- Render callbacks that move the main camera themselves (the Optics cheek weld)
  should stand down while `PhotoMode.Active`, or their undo lands on the photo pose.
- A photo is taken after the last after-animation layer of its frame, so the poses
  mods lay on the game's are in it. Its renders come several to a frame;
  `PhotoMode.Capturing` is true while they do, and a layer that puts its pose back
  once the main camera has drawn leaves it on until then.
- In single player the World tab sets the time of day, weather, cloud cover and fog
  for the photo. The time goes on the game's visual override, so
  `ClockSnapshot.EffectiveTime` reads the photo's hour while `GameTime` never moves;
  the weather is drawn (locked clouds, wet ground, a frozen copy of the rain or snow
  effect, an HDRP fog override) and the game's own weather state is left as it was.
  Once the tab has changed anything, `WeatherSystem.Update`,
  `TemperatureManager.UpdateTime`, `VailWorldSimulation.UpdateTimeVars`,
  `PowerGrid.UpdateTime` and `TimeOfDayTrigger.UpdateTime` are skipped until photo
  mode closes and has put everything back, so solar power and objects switched by
  the hour keep their real-time state. The tab is empty online.

## Options sections

A mod can add its own sections to the front end's Options screen, at the title and
in the pause menu. They sit after the tab's own settings, each under its own
heading, and are drawn, navigated and reset like every other row there, with the
keyboard, mouse or a controller. The game's rows are not touched.

```csharp
var text = Strings.For(typeof(Plugin).Assembly);
ModOptions.TryAddSection("author.mymod.display", OptionsPage.Accessibility, () => text["section.display"],
    new OptionsSetting[]
    {
        new OptionsSlider("opacity", () => text["opacity.name"], () => text["opacity.about"], 0.2f, 1f, 0.1f,
            () => settings.Opacity, value => settings.Opacity = value, 1f),
        new OptionsChoice("dot", () => text["dot.name"], () => text["dot.about"],
            new (string, Func<string>)[] { ("off", () => text["dot.off"]), ("on", () => text["dot.on"]) },
            () => settings.Dot, value => settings.Dot = value, "off") { When = () => settings.Opacity > 0.5f }
    }, save: settings.Save);
```

- `OptionsPage` names the tab: Display, Graphics, Gameplay, Controls, Audio,
  Accessibility or Modstoke. The Accessibility tab has nothing of the Loader's own
  and appears only while a mod has a section on it.
- `OptionsChoice` steps through named values, `OptionsSwitch` is on or off and
  `OptionsSlider` is a number on whole steps from its low end. A slider without a
  format reads its value as a percentage of 0 to 1 (`OptionsSlider.Percent`), the
  way the Options screen shows its own.
- Names, descriptions, choice names and section titles are read each time they are
  drawn, so they follow the player's language. Default is the value the Default
  prompt puts back and the details column names.
- `When` dims a setting that depends on another; focus passes over it.
- Values are read and written on the game thread through the accessors given. The
  mod keeps and saves them: `save` runs shortly after a change and when Options
  closes, alongside the game's own settings save.
- A section id is unique across mods, so start it with the mod's id; setting ids
  only need to be unique within their section. A repeated section id returns false.
  `TryRemoveSection` takes it away, as a mod should on shutdown.
- An accessor that throws is logged once with its row and the row carries on with
  its default, so one faulty setting never takes the screen down.
- A section added while Options is open shows when it is next opened; the tabs are
  read once per opening.

Modstoke Accessibility builds its Accessibility tab this way.

## HUD toasts

`Hud.Toast(new ToastSpec(text, seconds, key, milestone))` shows one line on the same
plates as the game's own messages, under them, newest at the foot. Toasts keep out of
menus, photo mode and dialogs as the game's do; with Modstoke's menus off the line goes
to the game's message list instead. Game thread only; false where nothing can show,
as on a dedicated server or with no HUD up.

- `Seconds` runs from 1 to 30 (4 by default).
- Toasts with the same `Key` share a plate: a new line replaces the text, edge and key
  of one still up and keeps it there, as the game's pickups count up. Use it for
  anything that repeats, such as a running total. The forward sound plays for a new
  milestone plate, or one turning into a milestone, not for each line after.
- `Milestone` gives the front end's red edge and its forward sound, for something worth
  a moment; otherwise the plate is quiet, with a faint edge and no sound.
- `Keybind` (set with `with { Keybind = id }` or an initializer) names a Modstoke keybind
  at the end of the line, as the game's hints name their key: the keycap, or the button
  while a controller is in use. A keybind with no controller button shows the pause
  button there, since the pause menu leads to every Modstoke page.
- A line is built at the HUD's next step, one a frame, so posting one costs its caller
  next to nothing; a line still waiting with the same `Key` takes the newer text. Lines
  still waiting when Modstoke's menus are switched off, or when the toasts fail, go to
  the game's message list.

## HUD widgets

A mod's HUD element goes through `Hud.TryRegister(id, widget)`, which lays it out in a
region and hides it wherever the HUD should be out of the way: the inventory, dialogs,
menus (pause, the Survivor hub, the mods menu), cutscenes, photo mode, and while the
game's own HUD is off or the world loads. A widget only says whether it wants to show in
play.

```csharp
sealed class Bearing : IHudWidget
{
    private TextMeshProUGUI _label;
    public HudRegion Region => HudRegion.TopCenter;
    public int Order => 10;
    public bool WantsVisible(HudContext context, HudProfile profile) => profile != HudProfile.Immersive && context != HudContext.Aiming;
    public void Build(HudCanvas canvas) => _label = canvas.Text(canvas.Root, "Bearing", 18, bold: true);
    public void Tick(float deltaTime) => _label.text = Heading();
}

Hud.TryRegister("author.mymod.bearing", new Bearing());
```

- Regions: `TopCenter`, `Center` (around the crosshair), `ScreenEdge` (the whole screen,
  for marks at its edges), `RightCenter`, `BottomCenter`, `BottomLeft` (above the
  toasts), `StatusRow` (a row at the lower right, above the game's vitals dial) and
  `Weapon` (the lower right, left of the vitals dial or of what draws the vitals in its
  place, its foot level with the toasts', for what is in the player's hands, as Combat's
  ammo count; Combat's reload prompt sits in `Center`, under the crosshair). Within a region
  `Order` sorts the widgets, lowest underneath.
- `Hud.Context` is what the player is doing: `InWorld`, `Aiming` or `Vehicle` (the golf
  cart or gliding) while widgets can show, and `Inventory`, `Dialog`, `Menu`,
  `Cutscene`, `Photo` or `Hidden` while they can't. `Hidden` covers loading, the game's
  HUD turned off, and dying, from its first frame through the wake-up. `Hud.Profile` is the player's
  `Immersive`, `Field` (the default) or `Full`, chosen under Options > Gameplay > HUD.
  With Immersive, Field Devices takes the game's vitals onto the watch.
- A state worth showing while it lasts goes on the game's vitals dial as a badge:
  `HudStatus.Set(id, new StatusPlate(text, StatusTone.Warning, order) { Glyph = StatusGlyph.Bone })`,
  and `HudStatus.Clear(id)` when it ends. Badges take the free places on the dial's own
  icon circle after the game's icons, in `Order`, at the size and spacing of the game's.
  The ring shows the tone (Quiet is the game's teal, then Good, Warning and Urgent) and
  `Meter` (0 to 1) draws it part of the way round, for a time or an amount left. The
  Loader draws every `StatusGlyph`, so all mods' badges read as one set.
- With Field a badge's text shows beside it for 5 s after it changes, with Full always;
  Immersive hides the badges. `Place = StatusPlace.Stealth` puts a plate in the slot of
  the game's own stealth eye while that is hidden (Wilds' concealment eye) and moves it
  aside when the game shows its own. Shown `Effects` join as badges with the time they
  have left, and past eight badges one "+N" stands for the rest. `HudStatus.CopyActive`
  lets other displays show the same states, and `HudStatus.CopyShown` gives them as the
  badges show them, in order, with the shown effects as plates. `StatusArt.Glyph`,
  `Disc`, `Ring` and `Tone` draw them in the badges' look.
- A widget can stand in for the game's vitals dial and its minimap. `HudVitals.Claim(id)`
  hides both while the claim holds and `HudVitals.Release(id)` gives them back; a
  widget's fault or removal releases its claim, and a failing HUD releases them all, so
  the player is never left without health. `HudVitals.TryRead(out VitalsReading)` reads
  what the dial shows: health and the health still to come back, stamina and its ceiling,
  fullness, hydration and rest with their buffs, cold, sickness, the strength level,
  stealth and cooking. `HudVitals.DialArea` gives the dial's centre and radius on screen,
  so a stand-in can sit where the player looks for it. Field Devices' watch face is one.
  A stand-in larger than the dial reports the screen rect it covers with
  `HudVitals.Cover(id, rect)` while its claim holds, so the `Weapon` region keeps clear
  of it; report it at rest, without any sway, or what stands beside it moves too.
- `WantsVisible` is asked every frame the HUD shows, so keep it to a few reads. `Tick`
  runs every frame the widget shows. Nothing runs while no widget is registered.
- `Build` runs before the widget first shows, and again from scratch whenever the screen's
  width, height or the front end's scale changes, so a widget may measure the screen
  there. A `Build` that throws takes only that widget off. `HudCanvas` gives the widget's box (`Root`, stretched over its region),
  the front end's scale (`Unit`, pixels per design unit) and its fonts and colors
  (`Text`, `Fill`, `Box`, `Ink`, `Muted`, `Accent`). `Shade(rect, spill, alpha)` lays the
  front end's soft dark glow behind a box so text reads over a bright world, and
  `GameKey(parent, name, action, height)` gives a `HudKey`: the key or pad button bound to
  one of the game's actions (its binding name, as `Reload`), in the front end's keycaps.
  It follows rebinding and the device the player last used; call `Refresh()` from `Tick`
  while it shows (it returns true when the key changed, so the layout can move), and
  `Size`, `Bound` and `Tint` place and colour it.
- A widget that throws is logged once and taken off the HUD. `Hud.Remove(id)` takes one
  off on shutdown. Game thread only; nothing registers on a dedicated server.
- `gameplay.hud` lists the context, profile and widgets, where it read the vitals dial,
  each badge with its slot, and the last mod toasts with what became of each;
  `gameplay.hud profile <name>` sets the profile for the session, for testing,
  `gameplay.hud toast <text>` and `gameplay.hud banner <text>` post a test toast or
  banner, `gameplay.hud vitals` prints who holds the dial, what it reads and the state of
  the game's minimap, `gameplay.hud prompts` prints each prompt label's words, its counts
  and the parts of the game's prompt it sits against (`prompts all` adds the hidden parts,
  each by its path in the prompt, and the prompt's components), `gameplay.hud device pad|keys|auto`
  holds the game's prompts on a controller's buttons or on keys through the game's own
  force flags (for tests that can't send pad input to a game in the background), and
  `gameplay.hud back` presses
  Back on the front-end page over the world.
- The game's interaction prompts are drawn icons over a key: they say what to press, not
  what the press does. `PromptLabel` adds the words on a plate as tall as the game's
  keycap, just right of it, for every prompt the game draws on screen. A take gets the
  item's name and how many the player carries of how many they can ("Rope 2 / 10"); with
  no room left the count reads "Full" in amber, and look narration reads it too ("Rope,
  Full"). The limit is the game's own (`GetMaxAmountOf`, so bags count); a one-of-a-kind
  item shows only its name until it is carried. Any other prompt gets its action, chosen
  by the prompt's id, its icon and, where those are shared, what it sits on: Open,
  Unlock, Climb, Row, Refill, Fill, Drink, Sleep, Save, Store, Feed, Reload, Trigger,
  Take, Push, Ride, Drive, Get in, Grab, Carry, Kick, Revive, Help up, Tap shoulder, Give
  item, Orders, Light fire, Cook, Reset and Break free, under `hud.prompt.*` in every
  language. "Can't sleep now" is in amber. Where the game shows prompts side by side
  (save and sleep at a tent), each one's words go under its own key, pushed apart when
  they are wider than the keys are apart. A kind of prompt with no words yet is logged
  once ("No words yet for the game's prompt ...").
- A store (a rack of sticks or stones, a log holder, the other storage structures) has
  one prompt with two keys: take on the interact key, shown while it holds any, and
  store on its own key, shown while the player carries something it takes. Each key gets
  its own word, Take or Store, beside it and clear of the game's arrow, and the store's
  count ("Take 5 / 30", or "Store 0 / 30" when only store shows) goes on the take's
  plate, in amber once the store is full. The count comes from the store's layout group
  (`GetCurrentCount`, `MaxAmount`); the game's own bare "5/30" left of the key is hidden
  while the label carries it and shown again when the label goes. Look narration reads
  "Take, Store", and "Take, Full" at a full store. Feeders and trap reloads keep their
  own word.
- On a controller the game draws a button (Xbox A, B, X, or the DualShock's) in place of
  the keycap and its letter, and a hold action rings it. The labels find the button the
  game's input icon shows and size to it, and keep the plate clear of the ring: under
  B and A at a tent, beside A and X at a store. A change of device mid-look is followed
  within two polls (0.2 s).

## Pages and the Survivor hub

A mod can show a full-screen page in the front end's own layout: tabs along the top,
rows under section headings, and a details column with the focused row's name, a fact
table and what it means. Mouse, keyboard and controller all work it the same way (LB/RB
or Q/E through the tabs, B or Escape back).

```csharp
var page = new ListDetailPage("author.mymod.camp", () => text["camp.title"], new[]
{
    new PageTab("stores", () => text["camp.stores"], () => new[]
    {
        new PageSection("food", () => text["camp.food"], new[]
        {
            new PageItem("meat", () => text["camp.meat"])
            {
                Value = () => stores.Meat.ToString(), Progress = () => stores.Meat / 20f,
                About = () => text["camp.meatAbout"],
                Facts = () => new[] { new PageFact(text["camp.spoils"], text["camp.days3"]) }
            }
        })
    })
});
```

- `PageItem` rows can carry a `Value` at the right, a quieter `Detail` line, a
  `Progress` hairline (0 to 1), a two-letter `Monogram` tile, `About` text and `Facts`
  for the details column, an `Open` action, and `When` to dim the row. A `Hold`
  (`HoldToConfirm`) makes the row a bar that fills while confirm, Enter or the mouse is
  held for 1.1 s, for a choice that can't be undone; letting go early cancels.
- Every text is read each time it is drawn and values are read again every second, so
  pages follow the player's language and live data. Tabs build their rows each time
  they open. A callback that throws is logged once and its row reads blank.
- `Pages.Open(page)` opens a page over the pause menu, or from the world over the pause
  menu brought up for it, where Back returns to play.
  From the world the page stands alone on the paused world, with no pause screen under
  it, and shows the frame after the game's pause menu came up.
- `Pages.Prepare(page)` builds a page ahead, hidden, under the next loading screen, so
  its first opening in a world only shows it: for a page that opens itself in play.
  `Pages.Open` with the same page shows what was built. The page is kept and built again
  under each loading screen after it has been shown; an opening with nothing built since
  builds its rows then, as a tab does. `Pages.Release(page)`, called as the mod stops,
  lets go of it; a page open then goes when it closes. A page prepared with the id of an
  earlier one takes its place.
- `PageTab.Revision` is a number read once a second while the tab is open; when it changes
  the tab's rows are built again and focus stays on its row, as when an entry moves to
  another section.
- `Pages.Close(id)` closes the page while it is the screen in front, the way Back does,
  as a page that asked for a one-time choice does once it's made.
- On a page, a focused row that stops being usable, as one whose choice was just made,
  hands focus to the nearest usable row; the hold prompt shows only while the focused row
  can be used.

The Survivor hub is one place for the survivor's own pages: Pause > Survivor, or J in
the world (`SurvivorHub.KeybindId`, rebindable; no controller button, since the pause
menu leads there). It lists the tabs mods add and opens each one's page; J again
closes it. Without a tab showing there is no pause entry and the key does nothing; the
key is registered once the first tab is.

```csharp
SurvivorHub.TryRegisterTab(new HubTab("author.mymod.camp", () => text["camp.title"], 50, () => page)
{
    Visible = () => campBuilt, About = () => text["camp.about"],
    Facts = () => new[] { new PageFact(text["camp.people"], count.ToString()) }
});
```

`Order` sorts the tabs (Modstoke Progression's Character tab is 10). `Visible` hides a
tab that has nothing for this player; `About` and `Facts` fill the hub's details column
while the tab has focus. `SurvivorHub.Open(tabId)` opens the hub, on a tab when given
one. Remove a tab with `TryRemoveTab` on shutdown.

## Local progress reads

`LocalPlayerReads.TryReadProgress` copies what the game keeps of the local player's
progress: the native strength level, its maximum, the strength gathered and the
strength the next level needs, the strength boost, the stealth, tree-cut, thermal,
comfort and water-resist ratings, the days survived and the death count. These are raw
stored fields, read on the game thread without calling the game's accessors.
`TryReadCraftedCounts` sums the game's per-item crafted counters (kinds and total,
printing included); it walks the player state's entries, so read it once, not every
frame. In multiplayer each client owns these values for its own player, as vanilla
does; they are what this game shows, never a server's record.

## Save history

After every save the game makes (world, player-only and dedicated-server saves),
and when a world loads, the Loader keeps a copy of the slot under
`Modstoke/UserData/Saves/History/<profile>/<kind>/<slot>/`, with the sidecar files
`SaveRegistry` keeps for it. The copy is taken on a worker; a game save only waits if
a copy is still reading the slot when it starts. Each copy is checked: SaveData.zip
opens, holds SaveData.json and GameStateSaveData.json, and every entry has content,
reads to its recorded length with a matching CRC and, for JSON, parses. A damaged
copy is kept apart (the newest three) and never pushes a good one out; the player
gets a toast, a dedicated server a warning and a `save-damaged` host event.

Per slot it keeps the newest 10 copies, the newest of each of the last 7 days, the
copy made before the last restore and the last good copy before a failed load, under
512 MB (the oldest go first, the newest always stays). A copy identical to one
already kept is skipped. The game's own `<slot>_backup_*.zip` files are filed once
each, so worlds from before Modstoke have earlier saves too. The Loader settings
file takes `saveHistory` (true), `saveHistoryRecent` (10, 1-100), `saveHistoryDays`
(7, 0-60) and `saveHistoryMaxMB` (512, at least 16). A deleted slot's history goes a
week after the Loader first finds the slot gone.

A restore keeps the slot as it is as an earlier save first, so it can be undone the
same way, then puts back the copy's files and sidecars. Players restore from Saved
Games at the title (Earlier saves, Y or F2); `saves history` and `saves restore`
do it from the console. On a dedicated server, or with a world running, the restore
is staged and lands at the next start, before any world loads. A restore writes
`History/restoring.json` before it replaces the first file and removes it after the
last, and SaveData.zip goes last. If the game stops part-way, the next start
finishes the restore when the slot still holds what it held before, or already the
restored world. A slot saved since then is left alone. A staged restore's note is
removed once that journal is written, so a restore never lands twice.

- `SaveHistory.List(slotDirectory)` returns a slot's whole copies, newest first, as
  `SaveHistoryEntry` (`Id`, `Saved`, `Day`, `SizeBytes`, `Reason`: `save`, `load`,
  `restore` or `game-backup`). It reads the disk, so call it off the game thread.
- `SaveHistory.Restored` fires on the game thread after a slot was put back, with the
  slot folder and the entry. Data in the save itself, `WorldRecords` and `SaveRegistry`
  sidecars already follows the restore; a mod that keeps per-world data anywhere else
  should roll it back here. A restore staged for the next start fires it in the first
  frames after the Loader starts.

## Weapon items

`ItemRegistration.ExecuteWeaponRegistration(CustomItemDefinition, WeaponItem)` registers a
weapon as an item of its own, started from one of the game's weapons: `WeaponItem.DonorItemId`.
The item gets copies of the donor's data, held prefab and pickup with its own id in them, so
the game equips, fires, reloads, swings, drops and saves it as its own, with the donor's
animations, ammunition and attachments. A weapon the game throws as its own round, as the
crafted spear, flies, lands and is picked up as the new item, and one lying in the world is
kept in the save and laid again on load, as every registered item that is dropped is (see
"Mod items lying in the world" in mod-platform.md); the game does this for none of its own. Ammunition
whose rounds land as its pickup, as the bow's arrows, lands as the new item too. `Description`
and `Icon` default to the donor's.
Weapon donors are taken on this path only. `TryGetWeaponItem(itemId, out weapon)` reads a
registration back.

`WeaponModels.Ready` (an `Action<WeaponModel>`) is raised on the Unity thread once for every
model instance the game loads for a weapon item: in a hand, on a pickup, on the inventory or
crafting mat, in the backpack. `WeaponModel` carries `ItemId`, `Root` (the loaded model with
the weapon's animator, attachment slots and meshes), `Owner` (the held item, pickup or mat
row it was loaded into), `Use` (`Held`, `Pickup`, `Mat`, `Other`) and `Local`. Subscribe
before registering and give the weapon its look there. The game loads
a new instance on every equip and each time the inventory opens. A handler that throws is
logged once per item; the others still run.

`WeaponModels.Watch(itemId)` has `Ready` raised for every model instance of one of the game's
own items that a mod names without registering or replacing it, with `ItemId` that item's
id: the arrows a remastered bow shoots, for example. Call it at startup beside the
subscription; a model loaded before the call is not announced. For an arrow or a bolt this
covers the round loaded on the weapon and the one in flight (`Other`, with the model itself as
`Owner`), the one stuck where it hit and any lying in the world (`Pickup`), and the rows in
the inventory mat's weapon crate (`Mat`). The still bolt inside the crossbow's own model comes
with the crossbow's model, not as the bolt's. A watched item that a weapon item replaces is
still announced under the replacement's id. Models of items nobody named leave the hook after
one lookup. See [Weapon items](mod-platform.md#weapon-items) for where the game makes each.

`WeaponItem.ReplacesDonor` puts the weapon in the donor's place for the local player: the
game's grants, pickups and questions about the donor (`PlayerInventory.AddItem`, `Owns`,
`AmountOf`, `TryEquip`) act on the replacement, the donor's mat place, quick-select row,
crafting mat places, recipes, plating and rack places become its own, a donor's model raises
`Ready` with the replacement's id, and saves are written with the donor's id wherever they
name the weapon (the inventory, racks and the plating station, the dropped-inventory bag,
hotkeys), so a world opens without the mod and shows the game's weapon with its ammunition
and attachments where it was left.
`TryGetReplacement(donorItemId, out itemId)` tells a mod that names a game weapon by id which
item stands there in the current session, and `GameItemOf(itemId)` the game weapon an item
stands for, which is what a mod's own table keyed by the game's ids is read with.
`WeaponItemIds()` lists every weapon item registered so far, replacements and new guns alike; mods
register them in the first frames the item database is up, on the title screen. Recipes
registered through `CraftingRecipeRegistration`, `WeaponAttachments` targets, `ItemCondition`
records and codex entries name the game's weapon and follow its replacement by themselves. In
a network session replacements stand back for
now: the donor stays itself, `TryGetReplacement` returns false, and the donor's models still
raise `Ready` with the replacement's id. The rules, and what is not replaced yet, are in
[Weapon items](mod-platform.md#weapon-items).

A weapon item that replaces nothing has no donor's places to take, so the SDK gives it its own
on each player object: a copy of the donor's inventory mat group, of the places the donor has
on the crafting mat, and of its backpack quick-select row with the row's offsets, each with
the new id in it. The game lays the weapon out, loads its model there (`Ready` with `Use`
`Mat`), equips it on a click and combines it as it does the donor, and the game's own
attachment recipes for the donor are copied for it. `WeaponItem.MatOffset`
says where the mat copy lies. Null, the default, puts it on a weapons page: pages of the roll
bag for mod weapons alone, after the mod gear page on the inventory's mode key, where a weapon
lies along a lane at its real size (one longer than 1.48 m is drawn smaller) and sidearms,
grenades and cartridges go to the flaps; the place is found from the first model the row
loads, and a full page starts the next. A
value puts it on the game's own page, that far from the donor's place in metres along the
axes of what the donor lies in; that page has a fixed place for every game item, so an offset
is chosen by eye for one weapon. The weapon also goes onto every weapon rack hook and the
plating station where its donor does, and a crafting recipe can make it whether or not the
player has carried one. Such a weapon is saved under its own id, so its world needs
the mod; opened without it, the weapon is left out and the rest of the inventory loads.

`ItemRegistration.ExecuteAmmunitionRegistration(CustomItemDefinition, AmmunitionItem)`
registers ammunition of its own, from one of the game's rounds (`AmmunitionItem.DonorItemId`):
data, pickup, projectile and mat rows are the donor's with the new id, and the round data is a
copy, so the new rounds fly and hit as themselves. A weapon item that replaces nothing loads it
instead of its donor's when it names it in `WeaponItem.AmmoItemId`; register the ammunition
first. The donor weapon has to load exactly one kind of round.

`AmmunitionItem.ReplacesDonor` puts the rounds in the donor's place as `WeaponItem.ReplacesDonor`
does a weapon: grants, pickups, loot rolls and fixed placements of the donor give the new rounds,
the donor's mat place is theirs, every gun that loads the donor loads them in its place (on its
item's list of rounds and in its magazine), and reloads take them from the inventory. Saves name
the donor wherever they name the rounds, the magazine of a gun included, so a world opens without
the mod with its guns loaded as the game's. In a network session they stand back with the weapon
replacements: lists and magazines name the donor again.

On the mat the rounds lie as the donor's do: a box for every 20 pistol rounds, shells or stun
cartridges, and a box for each rifle round up to the rows the donor has. `AmmunitionItem.OneOnMat`
lays them as one row, the donor's first, for as long as any are carried: for a mod that dresses that
row's model (`WeaponModels.Ready`, `WeaponModelUse.Mat`) as one box holding all it carries.

`AmmunitionItem.Round` (an `AmmunitionRound`) says what the rounds do beyond the donor's. Null,
or `AmmunitionRound.Game`, keeps the donor's. Null fields leave the copy as the donor's:

| Member | What |
|---|---|
| `Damage` | damage at the muzzle (the game's 9 mm does 35) |
| `Pellets`, `PelletCone` | pellets per shot (1 fires one) and the spread in degrees, edge to edge: the game throws each pellet up to half of it off the bore, up and sideways apart, so the pattern is square |
| `Projectile` | the game's projectile kind (`ImpactProjectileType`: bullet, buckshot, slug, non-lethal...) |
| `Dismember`, `Ricochet` | dismember chance (0 to 1) and the ricochet chance scale |
| `Effect`, `EffectSeconds` | a status effect a hit gives (`StatusEffectType`), in place of the donor's; `KnockDown` puts a creature down wherever the round lands, and it falls and gets up with its own animations |
| `Penetration` | share of a solid round's depth in a surface under `BallisticTuning` (a hollow point less than 1); also what it does at a body (below) |
| `Kick` | scale on the gun's kick (`HandlingProfile`), up, back and to the side |
| `Loudness` | scale on how far the AI hears an open shot; above 1 carries further |
| `SuppressedLoudness` | how far, as a share of an open shot, the AI hears it with a suppressor on the compact pistol; 0, the default, is the game's silent shot |
| `Wear`, `Faults` | scales on the wear a shot puts on the gun and on its fault chance, for mods that keep them |
| `Flash` | scale on the local player's muzzle flash: the fireball grows by its square root, the lights by its fourth root (at most √2), so a bright round never whites out a night view through the fog |
| `Tracer` | the round burns a trace along its own flight: it lights 13 to 140 m from the muzzle and burns out at 900 to 950 m, timed by the round's speed and drag |
| `Reach` | metres of wire a tethered round pays out (a TASER cartridge's probes); 0 for a free round. A probe that lands further than this from the muzzle does nothing there |

Each is read off the round the held gun is loaded with: `WeaponRounds.RoundOf(roundItemId)`
gives a registered round's data, and the game's own rounds give `AmmunitionRound.Game`. A
mod's own figures for a shot (Workshop's wear, Combat's kick) multiply by it.

While a ballistics claim flies the local player's rounds by their energy (`claim.DamageBySpeed`),
the round decides what happens where one lands, on the machine that fired it:

- A probe past its `Reach` lands harmlessly.
- At an intact armour plate, a round with `Penetration` below 1 (hollow and soft points, lead,
  bean bags) stops in it: the plate takes the whole hit and nothing reaches the body, and it breaks
  by its own strength or the damage zone's rule. One above 1 (AP, hard cast, rifle ball) breaks the
  plate off and goes on into the body, keeping `1 - 0.3 / Penetration` of its damage (85 % for AP
  at 2). At exactly 1 the plate is the game's.
- A bullet or slug with `Penetration` of 1 or more that struck a body goes on out of its far side
  with the energy the flesh left it (about 750 J a metre at a 9 mm's frontal area, measured through
  that body's own colliders) and strikes whatever stands behind on its line, with damage by its
  speed as any round's; one that broke a plate goes through with the share it kept. Pellets, bean
  bags and hollow points stay in the body.

`WeaponRounds` (namespace `Modstoke.Sons`) holds which rounds each gun loads, in the order the
game switches through them (reloading while looking down):

| Member | What |
|---|---|
| `TryAdd(modId, weaponItemId, roundItemId, out problem)` | the gun loads the round too, after the rounds it already takes |
| `TryRemove(modId, weaponItemId, roundItemId, out problem)` | it no longer does; a gun keeps at least one round |
| `Of(weaponItemId)` | the rounds it loads now |
| `RoundOf(roundItemId)` | a round's `AmmunitionRound` |

It works on any ranged weapon: the game's own, replacements and new weapon items. A weapon item is
a copy of its donor's list made when it registers, so add a round to it as well as to the donor
once both are items. The game's switch walks the list from the loaded round to the next one the
player carries, hands back what was loaded and reloads; the readout names the round.

Lists match a round by its id in the session: a list that still names a replaced round (the
game's 9 mm where the Armory's 9 mm FMJ stands in) counts as naming its replacement, and the
other way round in a network session. After `TryRemove`, a copy of the gun found loaded with a
round it no longer takes, from a save or a prefab, loads the first round on its list in its place
with the same count, as a replaced round does.

`ItemRegistration.ExecuteAmmunitionBoxRegistration(CustomItemDefinition, AmmunitionBox)`
registers a box of rounds: an item that is only a pickup, started from one of the game's
ammunition boxes (`DonorItemId`: 370 the pistol box, 371 buckshot, 372 slugs, 457 stun
cartridges). Taking it gives `RoundItemId`, a round registered first, `MinRounds` to `MaxRounds`
of them (zero for both keeps the donor box's count), and the game halves that under its
reduced container ammunition setting as it does for its own boxes. A box takes no mat place.
`ReplacesDonor` gives the box the donor box's entries in the loot tables; the game's boxes laid in
the scenes stay its own and give the donor's round, which a replacing round then stands in for.
Add a new box to the tables with `LootTables.TryAdd` as any item.

On the inventory mat the game lays its pistol rounds, shells and stun cartridges out as boxes,
one for every 20 carried, by those items' ids; ammunition registered from one of them is counted
into boxes the same way.

`WeaponItem.Rounds` gives the weapon's magazine its own size where the real weapon's differs
from its donor's model (the Armory's G19 holds 15 on the compact pistol, whose model holds 12).
Zero keeps the donor's; at most 255. Attachments add to it (`WeaponAttachmentHandling.Rounds`).
The game keeps a magazine's size on each copy of the gun and never saves it, so the SDK writes it
each time the game refreshes a weapon, on every peer, before the saved count goes in: a size is
never set below what the gun holds there, and the gun in the local player's hand then settles to
it, handing the rounds over it back to the inventory loose (not under strict inventory).

`WeaponItem.ReloadsAtOnce` makes one reload pass put in every round that fits, where the donor
loads a round a pass and plays its loading loop again for the next (the game's rifle, shotgun and
revolver): for a gun fed from a detachable magazine, such as the Armory's MK22, whose ten rounds
went in one at a time over nine loops. The donor's arm animation still plays, once. It is set on
each held copy of the item as the game loads it.

Where a new weapon is found and made goes through the same calls as any mod item, since a
weapon item has its donor's kind of pickup: `LootTables.TryAdd` for the containers and bodies
(`LootPouch`, `HangingBody` beside the crates and cases), `CraftingRecipeRegistration.TryRegister`
for a crafting mat recipe, `PrinterBlueprints.TryRegister` for the 3D printer, and
`ItemPlacements.TryAdd(modId, key, itemId, position, rotation, out problem)` for a fixed place
in the world. A placement lies still where it is put and is given once per world: it is laid
again on every load until somebody takes it, and the world save then remembers its key
(`ItemPlacements.WasTaken`). The world's authority lays it, in multiplayer only while
`ContentAgreement.CanUseNetworkedContent`. Single player and a host lay placements while
`WorldReveal.Covered`, looking every frame under the loading screen (once a second after), and
the world fades in only once they are laid (the "Placed items" hold, up to 4 s), so a mod that
dresses a pickup as it comes does that under the loading screen.

`Inventory.TrySpawnItem(itemId, quantity, position, rotation, out spawnedObject, out result)`
lays the game's own pickup through `ItemUtils.SpawnItemPickup` offline, on the host and on a
dedicated server; in multiplayer the pickup is a Bolt entity that every client, vanilla too, is
sent. A joined client is refused. `ItemPlacements` lays through the same call, so a dedicated
server lays its placements too. The storage of the call's two `Nullable<Vector3>` arguments is
bound to the running GameAssembly when the inventory starts; where it can't be, the log says
why once ("Native pickups cannot be spawned in this process: ...").

A held item that reads as its donor in the hand's animator (a weapon item, or a held model
with `HeldAnimatorId.Donor`) has its own id handed back just before the game's unequip call.
The game only clears the hand and the item's pose variables while the hand reads the item's
own id, so before this a donor with pose variables, such as an axe or a pistol, left its pose
switched on after the item was put away.

With time stopped (the pause menu in single player, and a page or photo mode over it), an
item the local player puts away leaves the hand at once, the game's own items included. The
game's equip doesn't wait for the hand then and brings the next item out straight away, while
its own removal waits for the hand to go idle or two seconds of game time, so before this both
were drawn in the hand until time ran on.

## Weapon handling

`WeaponHandling` (namespace `Modstoke.Sons.Combat`) is the local player's held ranged
weapon, and one mod's way to move the view and the gun with it. It is client only and
local: nothing is sent to other players or the server, shots go where the view points,
and the server judges hits as before. A dedicated server runs none of it.

Read once a frame, before mods update:

- `Held`: the item id (0 without a ranged weapon in the right hand), aiming, reloading,
  ammo and magazine size; `AmmoItemId`, the rounds it takes now (it changes as a shotgun
  switches shells), `Carried`, how many of those the inventory holds outside the weapon,
  and `Magazine`, whether the weapon holds its rounds itself as a gun or crossbow does
  (a bow draws each arrow from the inventory).
- `Body`: stamina from 0 to 1, crouched, running, grounded, cold and horizontal speed;
  ten times a second while no ranged weapon is in hand.
- `BodyVelocity`, the player's velocity in metres a second, and `BodyVelocityChange`, how
  much it changed since the last frame along the view (x right, y up, z forward): what a
  held weapon feels as a landing, a jump or a run's start and stop reach the arms. The
  change is zero after a frame without a read and for one over 20 m/s, a teleport or a
  seat rather than the body moving.
- `LookOpen`, `Residual`, `Sway`, and `LookRate`, the player's own turning in degrees
  a second without the handling offsets.
- `ShotFired` is raised during the game's own fire for each shot of the held weapon,
  bows and the crossbow included. Its index counts the shots of a string from 0, which
  restarts after a second's pause or a change of weapon. Handlers must be quick.
- `DryFired` is raised with the item id when the trigger clicks and nothing fires: an
  empty gun (the game's fire input does nothing then), a misfire or a jam
  (`WeaponFaults`). A bow never dry fires. The game plays no sound for it, though its banks
  hold a dry-fire event for each gun (`.../Weapons/PistolTactical/PistolDryFire`,
  `.../Rifle/rifle_dryfire`, `.../shotgun_dryFire` and the like); Modstoke Combat plays the
  held gun's through `GameSounds.TryPlay` and shows its reload prompt.
- `TryPullTrigger(out fired)` pulls the held gun's trigger as the fire button does, for
  tests and scripted play: a loaded gun fires through its own controller, an empty one
  raises `DryFired`. False with no ranged weapon in hand.
- `ActionWorked` is raised as the hand works the held gun's action, a pump's forend or a bolt,
  as the game's animation moves it: after a shot, through a reload, and as a rifle comes out. Each
  `WeaponAction` gives the item, whether it is a bolt (the trigger hand's) or a forend, and the
  stroke in cycle order: `Lifted` (a bolt's handle up), `Opening`, `Opened` (at the back),
  `Closing`, `Forward` (a bolt home, handle still up) and `Closed`; `Opened`, `Forward` and
  `Closed` carry how long the way there took. `HeldAction` is where it is now. The strokes go by the
  game's part (`ShotgunMagpulMesh`, `RifleBolt`), so replacement art that keeps it reads the same;
  a twitch before a hip rack and the bounce after it are no strokes, and the forend counts as home
  once 70% of the way back, where the game eases it in.
- `HoldsReload` (a `Func<bool>`) is asked as the reload press reaches the local player's held
  gun, before the game reloads it or switches its rounds; true holds the press back, so a mod can
  wait to see whether the button is held. One mod at a time, game thread. A press held back is the
  mod's to finish.
- `TryReload(lookDownSwitches = true)` sends the press on as the game takes it: a reload, or with
  the view turned well down the next round the player carries. With `false` it only reloads. False
  with no ranged weapon in hand.
- `TryLoadRound(roundItemId, out problem)` loads the held gun with another of the rounds it takes,
  through the game's own switch: what it held goes back to the inventory and it reloads. False, with
  the reason, when none is carried, the gun doesn't take it, it is already loaded with it, or the
  game won't switch now.

`TryClaim(owner, out claim, out status)` hands one mod the outputs; another claim is
refused until that one is disposed.

- `claim.Kick(degrees, recoverable)` turns the view up and right, and the recoverable
  share joins `Residual`. `claim.Recover(degrees)` gives back up to that much of the
  residual and never more. The player's own pull against the residual uses it up first,
  so recovery never over-corrects a view the player has already pulled down.
- `claim.Sway` is an absolute offset in degrees. Only its change moves the view, so it
  never drifts.
- Pitch goes on `LocalPlayer.CamRotator` and yaw on `MainRotator`, on both their target
  and follow angles, so the view takes an offset at once. Pitch stops at the camera's
  limit (±67.5°) instead of being clamped away by the game. Nothing applies while
  `LookOpen` is false: no ranged weapon in hand, a menu, seat or device holding the
  input, photo mode, or a locked rotator. The residual is dropped then, and when the
  view moves more than 30° in one frame; the sway stays in the view as it is, and the
  next `Sway` value carries on from there without a step.
- `claim.Pose` is a `WeaponPose` in the camera's frame. Both arms and the weapon move
  as one rigid piece about the right wrist, after the game's animation and arm IK, so
  the support hand stays on the gun.
- `claim.FovPunch` widens the view by up to 5° for the frames it is set. It goes on
  the main camera only while the frame renders.
- `claim.HipCone` (0 to 15°) sends each shot taken with the aim down in a direction rolled
  at random inside that cone about the view, uniform over its area. It closes as the aim
  comes up, by the aim's weight where the weapon has a `weapon.aim`, else by the game's aim
  flag. The roll for the next shot is made after each shot, so the gun points one way until
  it fires. The view never moves; 0 leaves shots where the game aims them.

`AimTargets.TryFind(bubble, range, out target)` finds the living cannibal, mutant or animal
whose aim point (its upper-torso damage node, else a metre above its feet) is nearest the
view's centre, within `bubble` metres of it at its distance (counted as 1.5° to 8°), within
`range` and with no ground, rock, tree or building between. Players, companions and NPCs the
game classes as neither are never found, so aim assistance built on it is against the world
only. It reads the game's active actors (single player and a host) and casts one ray a frame
it is asked; the answer is kept for the frame.

`PullBackAtWalls` lets the gun give way where its muzzle would go into the world: a wall, a tree,
a rock, a building's frame. It needs no claim and goes on top of every pose. Each frame a ranged
weapon is in hand and pointing ahead, four rays from abreast of the eye out along the barrel to
4 cm past the muzzle (on its line, and 2.5 cm above, below and right of it) are cast against
terrain, scenery, trees and built structures, never creatures or players, through the engine's
own call, so they make no garbage. The muzzle is the gun's real tip: measured once it is in hand,
and again when its sights, muzzle point or attachments change, as the farthest any part it shows
reaches along the bore, which comes from the sights where the gun has them. A modded gun longer
than the game's rig it rides is read to its end. At the hip the gun draws back along itself
first, up to 7 cm; then the arms turn it from the middle of the shoulders away from the surface,
as far as keeps the muzzle 4 cm off it and at most 70°: down and a little in to a low ready
against a wall ahead, aside along a wall at a slant, and only a little up off something below
(raised far from the game's low carry, a gun comes up into the face). Aimed, it keeps its place
at the eye and only turns. It eases in over about 0.05 s and out over 0.12 s of game time. Only
what the player sees moves: shots still leave on the game's line or the sights', and photo mode
leaves it out. `MuzzleBlocked` is how far the muzzle reached into the world on the last frame, in
metres past the 4 cm, and `PulledBack` how far the gun has given way, from 0 to 1. Modstoke Combat
turns it on with its Pull back at walls option (Aiming, on by default).

The game has its own wall check, `wallTriggerSetup`: a trigger in front of the player drives the
animator float `weaponClipBlend` from 0 to 10. It rises near a wall with a gun in hand too, but in
testing only melee holds moved with it; the rifle's barrel went on into the wall. `weapon.wall [on
| off | trace on|off | lean <in> <down>]` prints the reading (how the gun was measured, how far it
is blocked, drawn back and turned, the collider struck and `weaponClipBlend`), switches it until a
setting sets it again, logs it twice a second near something, or sets how far a gun leans in and
down from a wall met head on (0.25 and 1) until the game closes. Measured at a palisade: the Model
700 turned 30° with 0.21 m to give, 50° with 0.39 m and 57° with 0.55 m; the USP Compact 52° with
0.31 m and the most, 70°, with 0.51 m.

`CameraMotion`, from 0 to 1, scales the pose and the FOV punch but never the look
offsets; Modstoke Accessibility sets it from its Camera motion row. A mod that draws a
sight's own view calls `ReportSight(magnification)` each frame the eye is at it: the
FOV punch holds off, and `SightMagnification` lets the owner scale the sway.
`TryGetShotLine` gives where the next shot leaves from and goes as the game aimed it
before the pose, so a reticle drawn on that line stays on the shot while the gun kicks
in the hands. `TryGetShotDrop(range, out drop)` and `TryGetShotTime(range, out seconds)`
say how far the held weapon's shot falls below its line by a range and how long it takes
to get there, as the round loaded now flies (with any `BallisticTuning` claim), else at
the speed the weapon's aim gives; a zeroed aim raises the shot by that drop.

`SetSights(held, rear, front)` gives a held weapon iron sights, as points in the held object's
own space (the right-hand item's `ItemObject`); `ClearSights(held)` takes them away. While the
player aims, the arms and weapon are carried by a turn and shift, fixed for each pitch of the
view, that lay both sights on the eye's line at the game's own aim pose, blended as the game's animator fades into and out
of its aim states and under the owner's pose. An optic that reports its own view leaves it as it
is and takes the eye from where the aim holds the gun. Nothing is
worked out from the game's pose while the gun is held: its breathing and sway still move the
gun, and a kick still throws it off the line. The aim comes from the weapon's `weapon.aim`
definition (below); a weapon without one aims in the game's own pose, which leaves the compact
pistol's sights 17-29 mm below the eye. `CameraMotion` doesn't scale it.
`SetSights(held, frame, rear, front)` takes the points in another transform's space instead, one
that moves with the weapon's body such as its muzzle locator. Use it when the weapon's animations
turn its body inside the held object: the revolver's draw turns its whole rig, so points fixed in
the held object go wrong. A weapon's `weapon.aim` is baked against the frame its sights are given in.

`SetSights(held, frame, rear, front, eye)` also says where the eye is against the sights: `eye.x` metres above
the sight line and `eye.y` metres behind the rear sight. Iron sights are read from 70 to 90 mm behind the rear
sight, on the line. A weapon with nothing to sight through (a bare rail, a bead over a long receiver) names the
line along its top and an eye well above and behind it, which holds it parallel to the view and low in it, as
from the shoulder; with the eye on such a line the receiver fills the screen. Zero behind keeps the distance
the game's own aim pose holds the weapon at, which is right for a pistol at arm's length.

`SetOpticSights(held, space, rear, front, eye)` lays an optic's line on the eye in place of the weapon's own
sights: a red dot's window centre as `rear` and a point ahead of it along the dot's axis as `front`, in `space`'s
own space (the optic, which may ride a moving part such as a pistol's slide). They are read into the frame the
weapon's own sights are given in each time the aim is worked out (once per weapon taken out), so the weapon's one
`weapon.aim` serves its iron sights and every optic: it holds the game's aim pose, which any sight line is laid
from. It needs the weapon's own sights; `ClearOpticSights(held)` gives them back.

A `weapon.aim` definition in the weapon mod's `defs` folder bakes the game's own aim of one item:
`item` (the held item's id), `layer` (the name of the player animator layer the game raises the
aim on: `upperBody` for the game's weapons, named as `hand.track` names its layers) and `states`
(that layer's states that are the aim: raised, held, fired, cycled). The aim is up in
those states and fades in and out as the layer fades into and out of them. The game's aim pose
tilts with the view's pitch, so `param` names the animator float the poses were baked over
(`normCamX`, the game's look pitch) and each pose gives `at`, its value there. `poses` has entries
for each aim state the weapon is held still in, the main one first: `state` (the layer's full path
hash), `at`, `frame` (the sights frame's place in the camera's space, mm), `turn` (its turn there,
x y z w) and `scale`. Between baked values the aim follows a monotone cubic (Steffen's) through
the four poses about the value, so it moves smoothly through each pose and never overshoots
where the game clamps the pitch; past either end it holds the end pose, and the other aim
states take the main state's poses; without `param` a state
has one pose at every pitch. The sights are lined up about that frame, so the hands' own turns never
move the aim. The game aims a shot from the eye through a point on the weapon; `"shot": "sights"`
lays it along the sights as drawn instead while the aim is up, for a weapon whose point sits so
near the eye that the shot would swing with every millimetre of sway (the crossbow's is 17 cm in
front of it).

Bake one in game with `weapon.aim bake [seconds] [pitch ...]`: start with the sights down and aim.
The bake turns the view to each pitch (degrees up) in turn and records it for the seconds once it
has settled there; give each at least one round of the aim's own idle (a rifle's sways round in
10.7 s), as only whole rounds are averaged. Once it turns the view back, fire a few shots, then
lower the sights and wait two seconds. It takes the layer that changed with the aim, keeps every
state that layer showed while the sights were up except those it rests in with them down,
averages the pose of each state it was held still in at each pitch, writes the definition to
`UserData/weapon-aim/<item>.json` and uses it at once. A shot whose state the bake never saw leaves
the aim for the game's own pose until the layer is back in an aim state, so fire enough shots to
see each of the game's fire variants. `weapon.aim trace [seconds] [pitch ...]` writes the weapon
against the camera every frame, as the game had it and as drawn, with the look pitch, turning the
view the same way. Putting the weapon away stops a bake or a trace and turns the view back.

`TryAddPose(id, pose, out handle, out status)` adds a pose of a mod's own on top of the
owner's, such as an inspect or a lowered weapon. No claim is needed. The reader is called
every frame a ranged weapon is in hand and returns a `WeaponPose` that turns both arms and
the weapon about the right wrist after the owner's pose. `CameraMotion` doesn't scale it,
since the player asked for it. In photo mode the reader is called too, on the game's own
pose (the owner's pose and the lined-up sights are off there): return nothing unless the
pose is meant for the photo as well. A reader that throws is logged once and left out.
Dispose the handle to take the pose off. Modstoke Armory's weapon inspect works this way,
and its photo hold keeps a long gun's stock out of the player's head in photo mode.

## Ballistic tuning

`BallisticTuning` (namespace `Modstoke.Sons.Combat`) gives the game's own bullet simulation
(the Bullet Ballistics package's `BulletHandler`) honest numbers. The game flies a round with
drag of the air's density times the round's drag times its speed squared, gravity, and inside
a surface a loss of the material's joules a metre from the round's half m v squared. As shipped,
the rifle round leaves at 600 m/s with no drag, the pistol's has a third of its real drag, and
every solid surface stops every round.

`TryClaim(owner, out claim, out status)` gives one mod the numbers; another claim is refused
until it is disposed. Set what the claim changes, then call `claim.Update()` once a frame: the
values are written into the game's assets when a world has its handler and item database, again
in each new world, and the game's own values go back when the claim is turned off
(`claim.Active = false`), cleared or disposed. A dedicated server applies its claim too, so its
ballistic snapshots (`ServerWorld.TryReadBallisticWeapon`) read what players fly.

- `claim.SetRound(ammoItemId, new RoundBallistics(muzzleSpeed, speedAt100, mass, diameter))`:
  the speed at 100 m sets the drag (speed falls by e^-kx), and mass over frontal area sets how far
  the round gets into a surface, times the round's `AmmunitionRound.Penetration` (a hollow point
  opens up and stops sooner). Buckshot gives one pellet. An item that shares its round data with
  another (the Armory's .338 was cloned from the rifle round) needs its own before it can differ:
  ammunition registered with `WeaponItems` that doesn't land as a pickup gets a copy, and the weapons
  that load it fire it.
- `claim.SetSurface(materialName, new SurfaceBallistics(resistance, ricochetHeadOn, ricochetGrazing))`
  changes a ballistic material of the game's by asset name (`WoodBallisticMaterial`). Resistance is
  joules a metre from a round of a 9 mm's frontal area; infinity stops every round at the surface.
  The game rolls for a ricochet only when a round fails to get through a surface it is not marked
  to stop at, so a hard surface that should throw rounds off takes a huge finite value instead.
- `claim.SetUnmarkedSurface(kind, surface, patterns, looksLike)` gives a material to colliders the
  game leaves without a ballistic object, which stop every round on its default material: rock, hut
  sticks and roofs, some trees. Patterns are parts of a collider's name, or `root/part` for one under
  a root whose name has `root` (`Villages/RoofCollision`, `MergedWorldCollision/` for every collider
  under it). The first kind set that matches wins. A hit looks as one on the game material named by
  `looksLike` does, as on the default with null, and leaves no mark with `""`. The local player's
  rounds tag each such collider (adding a `BallisticObject`) as they come up to it; turning the claim
  off removes the tags. Colliders with a rigidbody are left alone.
- `claim.OpenTriggers` lets rounds through trigger volumes the game gives no ballistic object
  (invisible zones) instead of stopping them in mid-air. The game's own ballistic objects keep their
  materials: a village wall's damage box still stops a round and breaks the wall.
- `claim.DamageBySpeed` scales the local player's bullet, buckshot and slug damage by
  `DamageShare(impactSpeed)`: all of it while the round keeps nine tenths of its muzzle speed, so a
  hit at fighting range takes the damage the game tuned its creatures and walls to; beyond, the
  speed kept over that, down to a tenth. The server's damage ceiling is unchanged.
  `claim.DamageByEnergy` makes the share follow the energy kept instead, the speed share
  squared (the 9 mm keeps 85 % at 100 m, the .308 61 % at 300 m). It also brings in what rounds do
  where they land (plates, pass-through, a TASER's reach; see the rounds above).
- `claim.SetMuzzleSpeed(weaponItemId, ammoItemId, metresPerSecond)` gives the speed one gun's barrel
  sends a round out at, where it isn't the barrel the round's own speed is for (a carbine's 9 mm, a
  snub revolver's .357). The round slows by its own drag from there. Only the local player's held gun.

`TryGetFlight(ammoItemId, out muzzleSpeed, out dragPerMetre)` reads how a round flies now, claimed
or not; Optics and the weapon aim read it for drop, zero and wind hold.

`combat.ballistics` in the console shows the claim; `rounds` and `surfaces` list the game's
values; `barrels` the speeds each gun gives rounds where its barrel differs; `tracers` what the last
frame drew of tracer rounds (`tracers test [seconds] [metres]` draws one ahead of the view); `flash`
the last muzzle flash's lights and particles (`flash <share>`, or `flash <light> <fireball> [fog]`,
fires the next flashes at those shares, `flash off` by their rounds again); `census` counts ballistic objects by material; `probe [metres]` and `line x y z [metres]`
name what rays round the player, or a round from the eye through a point, meet and the material the
game reads for each; `trace on` logs each local hit with its speed and damage share; `follow
[seconds]` logs each round of the held weapon: how far off the view it left, what slowed it and
where it ended. A round that ends within its first frame (a rifle round into a wall a few metres
off) is never seen by `follow`.

## Weapon faults

`WeaponFaults` lets one mod make the local player's guns misfire and jam. The mod claims it with
`TryClaim(owner, judge, out claim, out status)`; the judge is asked with the held item's id on every
pull of the trigger that would fire a round, and answers `None`, `Misfire` or `Jam`. Keep it quick
and allocation free. There is no claim on a dedicated server, which has no trigger.

- On a fault the round is spent through the game's own call, so the magazine, the inventory and the
  item's saved count agree, and the gun clicks with the game's dry-fire sound for its kind (pistol,
  revolver, rifle, shotgun). No round leaves and the server sees no shot.
- `Misfire` loses the round and the next pull fires the next one, as a revolver does.
- `Jam` loses the round and every pull clicks until the player presses reload. The game then reloads
  where it can; with nothing to reload, the action is worked by hand for 0.7 s with the game's
  chambering sound. A jam held over a gun put away stays with that gun; leaving the world clears it.
- `Jammed` is true while the gun in hand is jammed (the ammo count shows it in red with the reload
  key). `Faulted` is raised with the item and the fault, `Cleared` with the item when a jam goes.
- `TryClear(owner, itemId)` clears a jam without the reload input, as cleaning the gun does; only the
  claim's owner may, and the item may be any id of the same game weapon.

Workshop judges it from `ItemCondition`: below half condition each pull fails with a chance that
grows with the square of the dirt, times the loaded round's `AmmunitionRound.Faults`, a revolver
misfires and other guns jam, and cleaning on the crafting mat clears a jam.

## Melee guard

`MeleeGuard` (namespace `Modstoke.Sons.Combat`) is the local player's melee block, built on the
game's own block and parry rather than beside them. It does nothing until a mod adds a handler to
one of its events or calls `Use()`, and its game hooks go on with the first world, never on a
dedicated server.

- `ParryWindow` is how long a freshly raised guard parries, in seconds (0 to 1; 0, the default,
  leaves only the game's own parry states). The guard sets the parry state on the player's damage
  nodes, the one the game's parry animations set: a hit the game counts as parriable that lands
  inside it does no damage, costs no stamina, and the attacker plays its parried reaction. A block
  raised sooner than `ParryRecovery` (0.5 s) after the last one ended opens no window, so tapping
  the button can't hold one open. Hits from behind land on nodes the guard doesn't cover and stay
  ordinary hits.
- `Parried`, `Blocked`, `GuardBroken` and `Landed` report a parried hit, a blocked one (after the
  game took its stamina: `GuardEvent.Stamina` is what is left, as a share), a broken guard, and a
  swing that struck a creature (`MeleeLanded` carries the weapon's weight, whether it ended a
  combo and whether it was charged). A handler that throws is logged once and dropped.
- Creatures block swings too (the game bounces the arms off and the creature takes a little):
  `SwingBlocked` reports it. With `ChargeBreaksBlocks` on, a charged swing (the attack button held
  until the weapon's charged swing starts; the game marks its hit as a power attack) goes through
  the block: the game counts the hit as unblocked, with its full damage and the creature's own
  reaction, and `BrokeThrough` reports it before the damage. `ChargedSwing` says whether one is
  under way.
- `BreakGuard(seconds)` drops the block at the end of the frame and refuses a new one for that long
  (at most 5 s) and until the button is pressed again. `Broken` says whether that is still so.
- `HitStop(seconds, speed)` holds the player's animator at a speed of 0.01 to 1 for up to a second,
  then gives it back to the game; a weapon's own on-hit slowdown picks up where it ends.
- `Stamina` is the local player's stamina as a share of the most, for mods that don't reference
  the game's stat assembly.

Single player and the host see the attacker's parried reaction; on a joined client a parry stops
the damage on that client's side only, as the game's own parry does. The console line
`combat.melee [status | trace on|off | break [seconds] | stop [ms] | stamina <share> | npcguard <npc id> on|off]`
shows the counts (the attackers that played their parried reaction among them), traces each
window, parry, block, charged swing and hit under the guard with the hit's damage and the stamina
it was dealt at, breaks the guard or stops the animator by hand, and for a test sets the player's
stamina or holds a creature's block up (`VailActor.UpdateBlocking`, until its own animation next
changes it). The game's god mode refills stamina before a hit lands, so test stamina with it off.

`CameraShakes.Play(CameraShakeSize)` plays one of the game's own camera shakes (small, medium,
large, very large) on the local player's head camera, so the player's camera-shake setting scales
it as it does the game's. After one failure it stays off for the session.

Modstoke Combat uses all of this for the **Melee** world rule (`combat.melee`: vanilla, forgiving,
standard, strict; vanilla on the Vanilla preset, forgiving on Story, standard on Standard and Hard,
strict on Hardcore). Its parry window is 0.3, 0.22 or 0.15 s; a parry plays a 90 ms hit-stop, a
small shake and a metal block sound; a block taken with no stamina left breaks the guard for 1.2 s
with a medium shake; a landed swing stops 40 to 80 ms by the weapon's weight (20 ms more on a combo
ender, 30 ms more charged); a charged swing breaks through a creature's block with a 120 ms stop, a
medium shake and a crack; and below 30% stamina a swing's damage falls towards 70% (stamina comes
back fast, so only a run of swings gets there). Vanilla turns all of it off.

### Hooking game methods with empty bodies

IL2CPP folds identical method bodies into one piece of code. An empty method (the melee
controller's own `OnDamageSuccess`, for one) shares its code with thousands of others, 8156 in that
case, so a Harmony patch on it runs for every one of them on whatever each is called with, and the
game crashes inside the first call that isn't the one meant. `HarmonySupport.IsEmptyGameMethod`
says whether a game method's code is a bare return; skip those and hook the overrides that have a
body.

## After-animation layers

`AfterAnimation.TryAddLayer(id, order, apply, out layer, out status)` runs `apply` once
a frame after the game's animation, its LateUpdate arm IK and the camera, and before
the meshes are skinned, so a pose written there is the one the frame draws. Layers run
on the game thread in ascending order. One that throws is taken out and logged, and the
rest keep running. The player-loop step goes in with the first layer and comes out with
the last. `WeaponPoseOrder` (100) is the weapon pose, which moves both arms together. A
layer that poses a hand on part of the gun goes before it, so the weapon pose carries the
hand with the arms: `HandOrder` (95) is the baked hand layer below, and Modstoke Optics'
support hand is a layer at 97, so it reaches from the baked pose. The Client tablet
still installs its own step. In a performance capture the step is `Sons.AfterAnimation`
and each layer inside it `Sons.AfterAnimation.<id>`.

`AfterAnimation.TryAddBeforeAnimation(id, apply, out step, out status)` runs `apply` once
a frame right before the animators update, after the game's Update and physics. It is for
an animator input the frame's animation has to see though the game writes it earlier in the
frame, such as a capture holding a blend parameter the game moves with the view. Steps run
in the order they were added, in their own player-loop step (`Sons.BeforeAnimation` in a
capture), which goes in with the first and comes out with the last.

## Hand animation

`HandAnimation` plays a held item's baked hand track on the local player's hands, once a
frame after the game's animation and before the weapon pose (`AfterAnimation.HandOrder`,
95). The game animates its hands for its own models; a mod that draws another model in
their place ships a track baked against its art, and the layer turns each arm and finger
bone by it on top of the game's pose, as an additive animation layer does. Each frame it
reads, on each animator layer the track has keys for, the current state's full path hash
and normalized time, the state it is fading into with its time and how far the fade has
gone, the layer's weight (the base layer counts whole) and the animator parameters those
states' keys run over. It samples those states' keys (a looping state's time taken round,
another's held at its ends, a parameter's value between baked values on the same monotone
curve through the four nearest, held at the ends of their range), blends them as the
animator blends the states (by the fade, then by the layer's weight over what the layers
under it gave), and turns each bone by the result in its own space. Nothing is searched,
eased or kept from one frame to the next: the same animation frame always gives the same
pose, the first frame something is held as much as any later one, and a state without
keys leaves the game's pose exactly.

The hand that carries the held item moves on it: the item is put back where the game had
it, so a weapon and its sight line stay where the game drew them. A state can move it from
there for a moment, as a hand brings a revolver in to the other hand to strike a speedloader
home: its entry lists `held`, rows `[x, y, z, rx, ry, rz]` over the state's normalized time
like a hand's keys (time only; an entry whose keys also run over `params` is refused). Each
row turns the item about the carrying wrist by a rotation vector in degrees and shifts it
metres, both along the carrying hand bone's own axes as the game posed it that frame (Unity's
axes, unscaled, as a prop's placed key is), so the move rides the game's arm and aim and needs
nothing about where the player faces. The layer blends these rows as it blends the hand's: the
two keys either side, toward the state it fades into by the fade (a state without `held` counts
as no move), then by the layer's weight over the layers under it, and a claimed carrying hand
gives the item back to the game's place as far as it gives back its turns. The item is placed
where the move puts it in place of the game's place, so it eases in and out with the entry, and
the next frame starts from the game's place again: nothing stays moved once the entry ends, is
cut short or the item is put away. A row past 500 mm or 90 degrees is refused as a bake gone
wrong. A track without `held` reads nothing more for it, and only the local player's held item
moves: a shot, the aim and what the game reads off the item (its sights and muzzle) are as the
game had them, and other players and the server see the game's pose. The arms and the item go
back to the game's pose once the main camera has drawn, so the game's own update and arm
IK never see them, but layers after 95 do. A finger bone the animator did not write again
since the layer turned it keeps the game's pose it had, so nothing piles up in a paused
frame. A dedicated server draws no hands.

`HandAnimation.TryPlay(id, track, held, out handle, out status)` plays a track for what
the hands hold (`held` is the object the hand carries; what it hangs from just under the
carrying wrist is what is put back); the latest played is the one applied. A play's id is
refused while another play has it. Dispose the handle when the item is put away. `Enabled`
switches the layer for the session; off, every bone it turned goes back to the game's
pose. `Warm()` under a loading screen finds the hands, compiles the layer and runs each of
its engine calls once, so the first frame something is held costs what any other does. `LastMilliseconds` is the last frame's
cost and `Describe()` a status line, with each frame since it last asked that took over
0.2 ms: how much of it the game thread ran (the rest it waited or lost its core), the
runtime's collection pauses in it and how long each part took. The layer reads and writes
the rig through the engine's own internal calls, which box nothing on the game's heap, and
once each call has run once it allocates nothing.

A track ships as a `hand.track` definition in the mod's `defs` folder (schema 1; the
Loader reads the kind at its start, on a server too), read with
`HandTrack.TryGet(new DefId(modId, name), out track)`. A definition lists `states`, each
with its animator `layer` by name (the game's held items play on `upperBody`), its `state`
(the full path hash), a `name` for status lines and
`loop` (true for a state that loops), then the keys of each hand it turns, `right` and
`left`; leave a hand out to leave it to the game. A hand's keys are rows at a fixed rate
over the state's normalized time (each hand its own number of them): a looping state's at
0, 1/n ... (n-1)/n, another's from 0 to 1 end to end. Each row is 18 rotation vectors (x y z, degrees, in the bone's own space,
put on after the game's turn): upper arm, forearm, hand, then the fifteen finger bones,
thumb to little finger, knuckle to last joint.

A state that is a blend tree of animator parameters (an axe's idle and walk by
`weaponClipBlend` and by `lookDownBlend`, which follows the view down) poses the hand
differently at the same time, so its keys can also run over one or two float
parameters: `params` lists each one's `name` and the `values` it was baked at, rising. The
keys then go through time at the grid's first point, then at the next, the first
parameter's values counting fastest, so a state with 30 keys over time and a parameter at
3 values has 90 rows. The layer reads those parameters' values every frame and runs the
keys at the grid's four points about each value through a monotone cubic on the turns'
rotation vectors (`MonotoneCurve`: it meets each baked point, bends smoothly through it and
never overshoots where the game's pose levels off), and over time it slerps between the two
keys either side: the pose is still a function of the animator's state, time and inputs alone.

A state the game plays two ways by where it came from (a pistol's reload from
`PlayerAnim_PistolEmptyIdle` or `PlayerAnim_PistolEmptyToReload` is the empty gun's, from
the loaded idle a partial one) can have a second entry with `after`, the full path hash of
the state it follows or a list of them, and a name of its own: the layer plays that entry
while its layer came into the state from one of those (the layer remembers each layer's
state before the current one, and a crossfade into the state counts the state it leaves),
and the plain entry otherwise. `HandTrack.Entries` gives each entry's `After` (none for the
plain one), and a reading's `State` or `Next` is then that entry's own key, not the hash.

Where the game plays the same states whether the gun was empty or not (a bolt rifle's
magazine change), an entry can say `"when": "empty"`: the layer plays it in place of the
entry with the same `after` (or the plain one) while the held item's ranged weapon had no
round loaded. The count is read once, as the layer comes into (or starts to fade into) a
state with such an entry from one without, and it holds through the states after it that
have one, since the reload fills the gun partway through; an item without a ranged weapon
counts as loaded. `HandTrack.Entries` gives each entry's `Empty`.

Where a reload plays the same states whether it takes loose rounds or a carried magazine or
speedloader (a revolver's intro, loops and outro, one round a pass or six at once), an entry
can say `"when": "loader"`: the layer plays it in place of the entry with the same `after`
(or the plain one) while the reload will seat one, as `WeaponMagazines.WillSwap` answers for
the gun in hand. It is read with the rounds loaded, once as the layer comes into a state with
an entry for either condition, and holds through the states after it that have one: by the
outro the loader is spent and the gun full; the last filled one dropped after that read leaves
the hands bringing a loader while the gun takes loose rounds. A state with entries for both plays the loader's
on a reload with one, and `HandTrack.Entries` gives each entry's `Loader`.

In a crossfade the layer blends the two states' keys as the animator blends their poses,
and the game's blended pose is neither state's, so a track can also list `fades`: each
with its `layer`, the `from` and `to` states (full path hashes), a `name`, and each hand's
keys over how far the fade has gone, from 0 to 1 end to end, put on after the two states'
blend. A fade has two keys or more and its first and last turn nothing, so it starts and
ends on the states' own keys (a track with a fade that doesn't is refused); the pose is still
a function of what the animator reads.

```json
{ "kind": "hand.track", "schema": 1, "definitions": [ { "id": "USPC", "states": [
  { "name": "PlayerAnim_PistolIdleHeld", "layer": "upperBody", "state": -1234567, "loop": true,
    "right": [[x, y, z, ...54 numbers], ...], "left": [[...], ...] },
  { "name": "idleStick", "layer": "upperBody", "state": -7654321, "loop": false,
    "params": [ { "name": "weaponClipBlend", "values": [0, 5, 10] },
      { "name": "lookDownBlend", "values": [0, 3, 6] } ],
    "right": [[...], ...], "left": [[...], ...] },
  { "name": "RevolverReloadIntro", "layer": "upperBody", "state": -3456789, "loop": false,
    "right": [[...], ...], "left": [[...], ...],
    "held": [[0, 0, 0, 0, 0, 0], ..., [-0.02, 0.05, -0.04, 0, 0, 38.5], ...] } ],
  "fades": [
  { "name": "idleStick ~ axeheavyAttackWindup", "layer": "upperBody", "from": -7654321,
    "to": -2345678, "right": [[...], ...], "left": [[...], ...] } ] } ] }
```

A track corrects the game's pose rather than replacing it: an arm bone turned past 45
degrees, the hand past 60 or a finger bone past 90 is refused as a bake gone wrong. A hand
the bake carried to art held well off the game's own grip (Modstoke Armory's 590, at life
size, has its stock's wrist 248 mm ahead of where the game's right hand closes) turns its
arm further: the definition lists it in `carried` (`"carried": ["right"]`), and that hand's
arm bones and the hand itself may then turn as far as they need (the game's shotgun aim
rolls its right forearm a whole turn between looking ahead and looking well down, which the
590's keys over `normCamX` take back); its fingers keep the 90. A defs file is read up to
1 MiB, so a mod ships one file a weapon (`defs/hand.track.<id>.json`).

A track can also move things the hand holds for a moment, such as the round a loading hand
carries to the port. The definition lists them in `props`, each with a `name`, the `part`
it moves (an object under the held item, found by its name), the `hand` it rides
(`"right"` or `"left"`) and, for one the hand lays on the held item (a bolt on a crossbow's
rail), the object of the held item it is laid `on` (by name):

```jsonc
"props": [{ "name": "round", "part": "Modstoke Carried", "hand": "right" }],
"states": [ { "name": "PlayerAShotgunReload", ...,
  "props": { "round": [[0, 0], [0.03, 1, -0.0894, -0.1008, -0.0283, 91.4, 46.8, -63.2],
                       [0.76, 0]] } } ]
```

A state's `props` key each by name over the state's normalized time: `[time, 0]` hides the
part (its scale 0), `[time, 1]` leaves it where the game has it, `[time, 1, x, y, z, rx,
ry, rz]` places it against the hand bone: metres along the bone's own axes from its origin,
and a rotation vector in degrees (Unity's axes) on the bone's turn, and `[time, 2, x, y, z,
rx, ry, rz]` lays it the same way on its `on` object, where it stays whatever the hand does.
Times rise from 0 to 1; the key at or before a time decides, and a placed or laid key slides
and turns toward the next placed or laid one, the two blended where they are in the world
(round the loop for a looping state, held at the ends for another). The part is
placed from the state its layer plays (a layer at half weight or more, the latest such layer), or the one it fades into once
the fade is past half, or from the fade's start where the state it leaves has no keys for it
(a reload's slide held shut from the idle's last frame); a state without keys for it leaves
it alone. Placed, a part that rests
at a scale of 0 (kept unseen) is drawn at the prop's `scale` (1 unless given). It goes back to
where it rests once the main camera has drawn, with the hands. `HandTrack.PropParts` lists
the parts a track moves, so a mod can make them before it plays the track; `armory.status
hands` says where each is.
`HandTrack.Entries` lists its states. `HandAnimation.Evaluate(track, readings, side,
turns)` is the layer's own blend for a hand from what it read (`ReadLayers`), for checking
a recording against the track, and `TryRead` gives the turns it put on last frame.

Tracks are baked offline, never in play. Modstoke Armory's console makes the input:
`armory.status hands states <seconds>` watches the animator while the weapon is played and
keeps every state it plays, every fade from one to another and each float parameter's
range (`states-<code>.txt`), and `armory.status hands capture <label> [layers]
[parameter=least:most:values ...]` steps each of them key by key, the animator forced there
with `Animator.Play` and held still, writing the game's own pose at each key with the
weapon's triangles. With parameters it steps every key at every point of their grid,
holding them right before the animators update (`TryAddBeforeAnimation`) over the game's
own writes; the bake keeps a parameter only for the states whose hands it moves against the
weapon, and ties each key to its neighbours over the grid as over time.
Modstoke's bake tool (not shipped) solves every key with no frame budget, so that no point
of the hand is in the weapon, wrapping fingers rest on it, the trigger finger's pad rests on
the trigger where the game's is on it and the hand moves as little as that allows, then ties
each key to its neighbours (a loop's last to its first) so the track is smooth over time, and
brings the two states of each fade the watch saw to one grip where they join (a raise or a draw
to the loop it fades into or out of, two of a kind halfway), where that keeps the hand clear and
the keys smooth, so the fade does not carry the hand from one grip to another.
Natural play recorded with the track off (`armory.status hands off`, then `armory.status
hands <seconds> <label>`) keeps every frame's game pose with where the animator stood and
its float parameters, crossfades and all; the bake fits each key whose hand that play finds
in the weapon, in a crossfade's blend or the state alone, to every frame that plays it and
to its captured key, so the keys hold through the game's own blends, and gives a crossfade
whose blend still has the hand in the weapon keys of its own where they keep it clearer
without stepping more.
The carrying hand's move becomes turns of the upper arm, forearm and hand, the elbow kept on
its plane. `armory.status hands step` plays every state of the weapon's track key by key
and measures the hands in each; `armory.status hands pose <state> <time> [<deg> <mm>]` holds
one state still at a time with the track on, and a reworked part such as the bolt at that turn and travel (`off`
lets it all go), for photo mode to see from any side;
`armory.status hands on|off` compares with the game's own pose for the session.

`HandAnimation.TryClaim(id, side, weight, out handle, out status)` is for a mod that poses
a hand itself, such as Modstoke Optics' support hand on a scope's controls: while the
reader gives more than 0 the layer gives way by as much, and at 1 leaves the hand wholly to
the mod. A claim's id is refused while another claim has it.

`HandAnimation.Lead(side, game, drawn, turn, weight)` is for a part the game's animation
works by hand that a mod draws somewhere else, such as a bolt drawn the real rifle's length
or a string pulled the real draw. Call it each frame from a layer before 95 with where the
game put a point of the part, where it is drawn, how it is turned there against the game's
(all in the world), and how far into its motion it is (0 at rest, 1 well into it). A capture,
and natural play recorded with the track off, records it (`TryReadLead`), and the bake
starts the hand that works the part from the game's pose carried with it while its palm is
within 100 mm of the game's point (wholly within 50), in the captured keys and the natural
frames alike. Playing a track does not read it, so it need only be worked out while one of
those records: Modstoke Armory's bolts and cranks do it only then.

`TouchField.Build(vertices, triangles, voxel, band)` makes a part's solid from its mesh,
in the space of the transform that carries it, for measuring hands against it and baking
their tracks; call it on a worker (some tens of milliseconds for a long gun). Each
connected shell of the mesh is a solid of its own and the field is their union. A shell
with a few holes that stands alone and whose faces close on an inward volume (measured
about its middle) is turned right, as a watertight one is. A shell with open edges is
still solid while its holes are small against it (its faces' summed vector area, which is
its holes', under 15 % of its area), as a grip or stock modelled open where it meets the
frame is; a sheet, a cup or a channel is measured unsigned, as a thin skin. A point nearest
an open edge is measured unsigned too, and a holey shell's far inside is taken as outside,
more likely its inside seen through a hole. `Prepare(x, y, z, reach)` asks for every brick
in a box at once. `Sample` is the signed distance at a point, negative inside, for eight
byte reads; the lattice is worked out a brick at a time the first time a point near it is
asked for, by two workers shared by every field, and until then `Sample` returns NaN.
`Exact` is the same from the triangles, for measuring. `HandShape` has the hand's sizes
the bakes and measures share (`FingerRadius`, `ThumbRadius`, `Taper`, `WristRadius`,
`PadBack`). Modstoke Armory makes its weapons' solids only for its hand audit and photo
mode.

## Held item reflections

`HeldReflection` gives what the player holds a reflection of the real sky. The game lights
every surface with one time-of-day cubemap of a generic forest, dim and warm, so steel in the
hand reads bronze even in the open. Two HDRP reflection probes ride on the main camera,
spheres of 1.3 and 1.5 m that take in a long gun at arm's length and stay clear of the ground
under a standing player. The inner one carries HDRP's own sky cubemap, weighted by how much of
the sky reaches the player; the outer one carries the game's cubemap for the rest, from 0.4 of
its light under a full roof to all of it in the open, and 0.05 in a cave. Both take the game
probe's dimming under cloud, and the outer one its thinning under trees too. It is client
only; a dedicated server runs none of it.

- How much sky reaches the player is read from 13 rays upward (straight up and two rings of
  six, at 60 and 30 degrees, 40 m long, one a frame) against the terrain, objects and scenery
  and built structures, and from the standing trees within 8 m, counted four times a second,
  as canopy has no colliders: six or more leave 0.3 of the sky. In a cave it is 0.
- Players choose the look on the Graphics tab (Held items > Reflections): Surroundings, the
  default, or Original, which leaves the game's cubemap on everything.
  `held.reflection [surroundings | original]` switches the look at once until the game closes
  and reports it with the place's readings and the probes; the Graphics tab saves it.
- `HeldReflection.SkyView`: the share of the sky reaching the player while a world is loaded,
  whichever look is chosen (0 in a cave, 1 in the open), read whole as the world fades in and
  then following the place over about a second; 1 outside a world. `HeldReflection.Active`:
  true while held items reflect their surroundings (the Surroundings look, in a world). Both
  are set on the game thread.
