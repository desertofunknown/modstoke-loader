# Modstoke Loader UI Runtime Strategy

Last updated: 2026-11-02

Developer: Alex Cooper

## Decision

Use the game's native Unity UI style as the primary player-facing mod menu path.
Keep Unity IMGUI only as a transitional fallback. Treat Dear ImGui as a future
optional developer/admin tooling backend, not as the default in-game mods menu.

This keeps the mod menu looking like Sons Of The Forest shipped with it, while
still leaving a route for high-density diagnostics and admin tooling later.

## Terminology

- Dear ImGui is the C++ immediate-mode UI project at
  `https://github.com/ocornut/imgui`. It is renderer/backend driven and outputs
  vertex buffers/command lists.
- Unity IMGUI is Unity's `OnGUI` / `GUI.*` immediate-mode system. It is provided
  by `UnityEngine.IMGUIModule.dll`.
- uGUI / Unity UI is the GameObject/component-based runtime UI system used with
  `Canvas`, `Image`, `Button`, `ScrollRect`, and TextMeshPro.
- UI Toolkit is Unity's newer retained UI system using visual elements, USS, and
  UI documents.

The loader's [fallback renderer](../src/Modstoke.Loader/UI/Menus/ModMenuFallback.cs)
uses Unity IMGUI, not Dear ImGui. Source paths below are relative to
[Loader Core](../src/Modstoke.Loader).

## Local Sons UI Facts

The current Sons Of The Forest install exposes these relevant interop assemblies:

- `UnityEngine.UIModule.dll`
- `UnityEngine.UI.dll`
- `UnityEngine.IMGUIModule.dll`
- `UnityEngine.UIElementsModule.dll`
- `Sons.UiElements.dll`
- `Unity.TextMeshPro.dll`

OpenACAI's native mods menu currently uses Unity UI and TextMeshPro, creates a
screen-space `Canvas`, and searches native Sons fonts/materials/sprites so the
menu can reuse the game's existing visual language.

## Backend Assessment

### Native Unity UI / TextMeshPro

Best default for player-facing menus.

Pros:

- Closest to the Sons options/menu look.
- Can reuse native fonts, sprites, materials, tooltip behavior, and panel
  textures.
- Works with the same Unity UI stack the game already ships.
- Does not add native renderer hooks beyond what the loader already needs.
- Easier to integrate with title/pause menu button clones.

Cons:

- More stateful than immediate-mode tooling.
- Requires careful object lifetime management across scene loads.
- More work to build complex table/filter/editor controls.

Use for:

- Main mods menu.
- Mod config screen.
- Credits/about screen.
- Player-visible loader status.

### Unity IMGUI

Good fallback and debug path, poor default player UI.

Pros:

- Already available in the shipped game.
- Very small integration surface.
- Useful when native UI creation fails.

Cons:

- Unity documents IMGUI as mainly intended for programmer tools/debug displays,
  not normal player-facing in-game UI.
- Runs through `OnGUI` and is easy to make visually inconsistent with the game.
- Harder to make feel like Sons' native options screen.

Use for:

- Emergency fallback.
- Temporary diagnostics when the native menu fails.

Do not use for:

- The default mod menu experience.

### Dear ImGui

Potentially excellent for developer/admin tools, but expensive and risky as the
default in-game mod menu.

Pros:

- Mature, actively maintained, and very strong for debug/admin/tooling UIs.
- Good for dense tables, inspectors, logs, live variables, profiler-like panels,
  and short-lived tools.
- MIT-licensed, so it is compatible with the public GPL loader from a licensing
  standpoint.

Cons:

- It is not Unity IMGUI. It is a C++ library that needs platform and renderer
  backends.
- In this IL2CPP Unity game, integration likely means a native plugin plus
  DirectX/Win32 or Unity render-event/input bridging.
- That adds native hook surface area, DLL packaging, signing, crash risk, and
  anti-cheat compatibility risk.
- It will not naturally look like the Sons options menu unless heavily themed.
- C# bindings still require native Dear ImGui/cimgui-style runtime pieces.

Use for:

- Optional admin/developer overlay.
- Private diagnostics and protected-server operator tooling.
- Future high-density client companion panels if native UI becomes too awkward.

Do not use for:

- The main public mods menu until the native Unity UI path is proven impossible.

### UI Toolkit

Possible future renderer, but not the immediate target.

Pros:

- Available in the local interop set.
- Modern retained UI system with styling/layout advantages.
- Unity positions UI Toolkit as an alternative runtime overlay UI system.

Cons:

- Sons' existing menus and the current OpenACAI clone work are closer to
  uGUI/TextMeshPro.
- Runtime UI Toolkit in a modded IL2CPP game may require more asset/document
  setup than the current object-built native menu.
- It does not automatically solve reuse of existing Sons menu sprites/materials.

Use for:

- Future companion-style UI if we need advanced retained layout and can prove it
  is stable in Sons.

## Architecture Direction

Separate menu data/controllers from renderer backends:

- `LoaderConfig` owns config file parsing and saving.
- `UiState` owns surface visibility and tooltip state.
- `Timings` owns timings.
- `ModInventoryState` owns inventory data.
- `MenuState` owns the shared menu inventory, the open page and provider,
  provider snapshots, the selected config document, edit mode, config text,
  drafts, status, save, and revert state. Its `ViewState` keeps the session's
  last page, page history, filter, search text, folded groups and sections,
  and scroll offsets per view.
- `MenuViewBuilder` turns that state and the `MenuRegistry` snapshots into the
  Unity-free view model in `MenuView.cs`, and `MenuText` holds the display text
  and status tones both renderers share.
- Renderers draw that view model and send user actions back through
  `MenuState` intents instead of owning core state or calling providers
  directly.

Renderer layout under `UI/Menus`:

- `MenuController.cs`: Mods screen lifecycle, keybinds, and live controls
  (MOD SETTINGS and MOD ACTIONS) with their resume.
- `ModMenuDispatcher.cs`: native/fallback renderer selection, input focus,
  and the open/hide timing wrapper.
- `ModMenuState.cs`: `MenuState`, the shared controller state and intents.
- `MenuView.cs`, `MenuViewBuilder.cs`, `MenuText.cs`: the shared view model,
  its builder, and shared text.
- `ModMenuRenderer.cs`: primary native Unity UI / TextMeshPro renderer, with
  `MenuRows.cs` (pooled row views), `MenuScroll.cs` (scroll panes), and
  `Sons/UI/MenuTheme.cs` (captured Sons fonts, sprites, and colours).
- `ModMenuFallback.cs`: Unity IMGUI emergency fallback.
- Future `OpenACAIDearImGuiOverlay` or similar: optional developer/admin
  overlay only, behind a capability flag and separate package/native DLL.
- Future `OpenACAIUiToolkitRenderer`: experiment only if UI Toolkit proves more
  stable or maintainable in Sons.

## Mods Menu Structure

Both renderers show the same view model.

- **Nav:** Home, then the groups PINNED, MODS, MOD PAGES, LOADER,
  DIAGNOSTICS (folded by default), and ABOUT. A provider page with an owning
  mod is nested under that mod in MODS. A page whose mod is filtered out moves
  to MOD PAGES. Groups fold, and search opens every group with a match.
- **Filter chips:** All, Modstoke, RedLoader, BepInEx, Libraries, and Issues,
  with counts. Chip labels come from the built-in tab providers.
- **Pages:** Home (summary, issues, pinned pages, last visited), a mod page
  (issue, settings from its config mirrors, config file, live controls, its
  pages, details), a provider page (settings, forms, content sections,
  actions), and About (credits and licensing). Titled sections fold from
  their header.
- **Config file:** opens from the mod page. The native editor has FRIENDLY and
  TEXT modes and asks before unsaved edits are dropped. The fallback edits the
  raw text only, with SAVE and REVERT.
- **Session memory:** the last page, filter, search, folds, and scroll
  position carry over between opens. BACK walks the page history and closes
  the menu from Home.

The native renderer uses two panes: nav on the left and the page on the
right, under a header with the breadcrumb and a status strip. The IMGUI
fallback draws one scrolled column, the nav list followed by the open page,
scaled from a 1080-line layout to the screen height. It rebuilds the view
only when the state changes or on the 0.5 s provider poll, not on every
`OnGUI` pass.

## Front-end screens over the world

`Sons/UI/FrontEnd` screens normally fill the screen. `SettingsScreen` also has
a docked layout (`SettingsLayout.Docked`): a narrow panel at the side with a
veil on that side only, tabs that fold into a pager with a mark per tab when
they don't fit, and what the focused row does under the list. The panel's foot
(main action, its note and the row's description) stands on the prompt bar and
the list takes the height left, so it holds at every menu size; the pager's
key tags take clicks, and left and right on the open tab turn the page. Photo
mode (`Sons/UI/PhotoMode`) is the first screen to use it. A screen can hide the
prompt bar (`FrontScreen.ShowsPrompts`), stay out of sight through its arrival
fade (`FrontScreen.Hidden`) and give the left stick or Space another job
(`FrontInput.StickNavigates`, `FrontInput.SpaceConfirms`), as photo mode's
camera does; `FrontEnd.Clear` turns both back on.

A screen opened over and over can be kept (`FrontScreen.Kept`): closing it only
fades it out, still awake, and the next push shows it as built while the screen
size and language are the same, so none of its graphics wake again.
`FrontEnd.Prepare` builds one ahead, hidden, as photo mode's panel is under the
first world's loading screen, on a visit that never opens (its rows read the
open visit through a delegate). `FrontEnd.OverPause(open, alone: true)` opens a
screen straight on the paused world with no pause screen under it, for one
whose every way out returns to play, as photo mode from its key does. It opens
the frame after the game's pause menu came up, which takes a frame of the game's
own, and Escape is held for it as for any screen over the pause screen. A prompt
bar the same as the last one is kept and only takes the new screen's actions.

Screen canvases put away for photo mode and the mods menu (`ScreenCanvases`)
are sent to a display the game never shows when they are overlays, and
switched off otherwise: switching an overlay off and on had every graphic under
it register again, 3-5 ms for the game's HUD each time.

Options > Controls > Keys and buttons is `BindingsScreen`, at the title and in
the pause menu alike. Each of the game's changeable binding definitions is a
row with a keyboard-and-mouse cell and a controller cell (the menus' own are
read only to warn about clashes); one column holds focus down the list. A row
can build and paint its own control through `SettingsScreen`'s
`BuildControl`/`PaintControl`/`ActivateControl`/`AdjustControl` hooks, and a
list can carry a header strip (`ListHeaderHeight`). Capturing a press is
`BindingListener`: it switches the game's input to its own binding state, holds
Modstoke and SDK keybinds through an `InputBindings` focus lease and silences
the menus with `FrontInput.Listening`; `FrontEnd.Tick` ends a capture nobody
steps any more. The press is left in the devices' state, and when a capture
ends `FrontInput.AwaitRelease` keeps the menus quiet until it is let go.
`GameBindings` applies changes through the game's own model (every action path
of the definition, then its save), refreshes HUD prompts already on screen, and
warns only about clashes between maps the game turns on together. Where an install's bindings can't be read, the Options row opens the
game's own controls screen instead and the log says why.

Mods add Options sections through `ModOptions` (see the SDK's Options sections).
`OptionsCatalog.Tab` appends them after a tab's own, as ordinary `ChoiceRow`,
`SwitchRow` and `NumberRow`s carrying their own text in `OptionRow.Name` and
`About`. `OptionsScreen` reads the tabs once per opening and remembers the last one by id.

The Accessibility tab is always listed; its own rows come before any mod's sections:

- **Menu narration** (`narration`, `narrationSpeed`, `narrationDetails`, `narrationMessages`, `narrationLook`). `Speech` drives a Windows SAPI voice
  through COM late binding on its own thread. It picks the voice for the menu language along the culture's parent
  chain, and the log says which voice it chose or that none fits. `Narration` reads what changed each frame:
  - a screen's `SpokenTitle` as it comes up, the focused item's texts in reading order, then `SpokenDetail` (a
    setting's description and default);
  - only the new words when a value steps;
  - after a rebuild for size, contrast or language, only what reads differently.
  Anything newer cuts off what is still being read. Mod screens built on `FrontScreen` and `SettingsScreen` are
  read with no work of their own. In play, `narrationMessages` (on by default once narration is on) has
  `Narration.Message` read the HUD's messages: a toast once its words have held still for 0.3 s, with the key or
  button it names (`hud.readKey`, `hud.readButton`), and a banner's title and line as it comes up. The same words
  within 4 s are not read again, a third message within 2 s cuts off what is still being read, and nothing is read
  over a menu being narrated. Mod toasts and banners from `Hud.Toast` and `Hud.Banner` are read the same way.
  `narrationLook` (also on by default) has `LookNarration` read what the interact key would act on: the game's
  `Grabber` focus, once the view has rested on it for 0.3 s, so a sweep across sticks and stones reads only where it
  stops. A pickup is read by its item's localized title (`ItemUiData.GetTitleLocalized`, "Rope"), with "Full"
  after it when the player can carry no more, as the label beside the prompt shows; anything else by the words
  `PromptLabel` puts beside its prompts, left to right as drawn ("Open"; "Save, Sleep" at a tent). Looking away
  says nothing, looking back reads it again, and a new look cuts off the last one but waits for a message. The
  console's `narration` prints the state and the last lines read; `narration say <text>` reads a line; `narration
  look` shows what looking reads now and the game's marks near the view, with their angles and the components they
  sit on; `narration marks` lists every kind of mark the game keeps now (`marks all` every one loaded, `marks all
  <word>` each mark of the kinds containing the word).
- **Menu size** (`menuScale`, 90 to 130%).
- **High contrast** (`highContrast`). `MenuKit`'s secondary colours, lines and surfaces and the veils behind screens
  are properties that read `Access.HighContrast`; a change rebuilds the screens. It reaches the HUD too: toasts and
  the discs under status badges sit on `MenuKit.HudPlate` (the world at about a fifth, nearly none in high contrast),
  the toasts' quiet edge and time meter firm up (`QuietEdge`, `Meter`), and `GlowBehind` halos deepen. `HudComposer` and `HudToasts`
  build again when the setting changes, and spare toast plates built under the other setting are dropped.
- **Reduce menu motion** (`reduceMotion`). `Moving.Reduced` makes the glide, eases and cascades land at once, turns
  the focus glitch off, stops screens rising as they appear, and holds the loading picture and bar sheen still.

The Mods key opens `ModsScreen` at the title, in the pause menu and in the world.
In the world it brings up the game's pause menu through `PauseHost.TryOpen` (the
game's own `CanBeOpened` check for its pause key) and stands straight over it,
as the photo key does (`FrontEnd.OverPause`): single player pauses, the game puts
its HUD away and frees the cursor, and online play carries on. Back on that
screen, and the Mods key from any page opened from it, return to play. A mod
page (`ModPageScreen`) opens its config file on `ConfigScreen` (the file's simple
settings, Save, Revert and a question before unsaved edits are dropped; the
whole file goes to the classic editor's TEXT mode) and its live settings or
actions straight in the mod's panel, with the front end hidden until it closes.
`ModMenuRenderer` and the IMGUI fallback remain for classic menus, a failed front
end, and moments the pause menu can't open (a seat, device or the inventory
holding the game's controls, a cutscene).

World loads show `Sons/UI/Loading`'s screen in place of the game's: a
DontDestroyOnLoad canvas at sort order 4550, built hidden at the title and
raised by the menu that starts the load (`LoadingScreen.Intend`), or by the
loading scene itself for starts no Modstoke menu saw. It switches the game's
`TitleGui` canvas off, shows the player's photos of the world being loaded (photo
mode files them under the save; `LoadingScreen.Entered` keeps the slot the game
clears once the world is in), then the curated pictures in
`Modstoke/Runtime/Art/Loading` matched by season and light, and lowers when the
game starts its opening. Progress comes from field reads of the game's loader,
weighted by the last five loads of the same kind (`UserData/loading-screen.json`);
pictures are decoded on workers and uploaded only while the menu is idle. Any
exception turns the game's own loading screen back on. Options > Modstoke >
Menus has `loadingScreen` and `loadingArt`.

Before Unity can draw anything, the startup screen (`Modstoke.Console`'s
`StartupWindow`) covers the wait in the same composition: one of the
`startup-*.jpg` pictures in `Modstoke/Runtime/Art/Loading`, cropped at its focus
from `loading-art.json`, under the same veils, type and progress line. The
Bootstrap opens it as the preloader starts, as a card in the middle of the main
screen; it covers the game's window once Unity has one. The Bootstrap, the
Preloader and the Loader report their stages through `StartupWindow.Report`
(mods by name as they load). The line is drawn by time against the last start's
pace (`UserData/startup-pace.json`; the long first start after an update is not
kept), so it moves steadily rather than jumping between reports. After the
Loader's `Finish` the window stays until the game's window takes messages again,
handing over to the game's first frames rather than to the black window the game
freezes on while it loads its first scene. Its words follow the Loader's
`language` setting, else the game's language, else Windows'. It draws on a
thread of its own into a layered window (GDI+, changed rows only), never takes
focus or input, hides while another program is in front, drops its motion when
Windows' animations are off, and does not open on a dedicated server or a
windowless start.

The game's message list at the bottom left (`HudGui._taskMessagesContainer`:
tutorial hints, pickups, "can't carry" lines and every `DisplayGeneralMessage`,
so mods' `SonsTools.ShowMessage` and server notices too) is drawn by
`Sons/UI/Hud` as toasts on a canvas at sort order 120. The game keeps deciding
what shows, for how long and in what order: hooks on
`AnimateSidebarElement.OnEnable` and `SlideIn` (an entry slid back in while
still on, as another pickup of the same item does) hide its list under a
CanvasGroup of Modstoke's before an entry first draws, and each toast follows
one entry, in at the entry's arrival, out when its `_isActive` drops (struck
through first when the game strikes it out; a faded toast stays parked until the
game puts its entry away), its text from the entry's label and its key from the
entry's `DynamicInputIcon` action through `GameBindings`, so the device in use
and rebinds show. A frame with no toast and no new entry does nothing. Toasts
hide with the list (the game's HUD and Tutorials switches act on it) and under
photo mode, the pause and mods menus and dialogs. With classicMenus, a failed
front end or any exception, the CanvasGroup goes and the game's own list shows.
`game hint <name> [off|done]` and `game message <text>` on the desktop console
show each kind through the game's own calls.

The round picker (Combat's `RoundPicker`, HUD widget `modstoke.combat.rounds`)
is a list in the centre region 64 units right of the crosshair: the held gun's
carried rounds with their counts, the loaded one tagged. The chosen row takes
the front end's focus style (light plate, red edge, dark text). It fades in over
0.08 s and out over 0.15 s, its plate glides between rows (snapping under
Reduce Motion), and it holds the SDK input focus while open. Holding reload
0.3 s opens it (R or the pad's West button, rebindable); the wheel, Up and Down
or the bumpers move it; letting go loads the chosen round. A weapon change,
death, the inventory, pause or photo mode close it.

## Next UI Refactor Slices

1. Done: `UI/Menus/ModMenuDispatcher.cs` owns native/fallback renderer
   selection for show/hide, falls back around native renderer dispatch
   failures, and records menu timing/state refreshes.
2. Done: `UI/Menus/ModMenuState.cs` owns the shared menu state for both
   renderers, and `MenuViewBuilder` builds the view model they both draw.
3. Done: `MenuController` lives in `UI/Menus/MenuController.cs`, so
   `UI/Menus/ModMenuFallback.cs` contains only fallback rendering.
4. Keep native Unity UI as the default player-facing renderer.
5. Keep Unity IMGUI fallback available but minimize its visual feature work.
6. Prototype Dear ImGui only as a separate optional diagnostic/admin overlay
   after the loader's native hook and signing path is stable.

## Sources

- Dear ImGui upstream: `https://github.com/ocornut/imgui`
- Dear ImGui FAQ: `https://github.com/ocornut/imgui/blob/master/docs/FAQ.md`
- Unity IMGUI introduction: `https://docs.unity3d.com/Manual/GUIScriptingGuide.html`
- Unity IMGUI basics: `https://docs.unity3d.com/Manual/gui-Basics.html`
- Unity UI systems comparison: `https://docs.unity3d.com/Manual/UI-system-compare.html`
- Unity uGUI package notes: `https://docs.unity3d.com/Manual/com.unity.ugui.html`
- Unity UI Toolkit notes: `https://docs.unity3d.com/Manual/UIElements.html`

