# Dedicated server hosting

A Modstoke dedicated server can be driven by a hosting agent over its standard
input and output, which is what a Pelican/Wings console provides. The agent
writes command lines to stdin and reads one-line JSON replies and events from
stdout. Human log output is unchanged; machine lines start with `@modstoke `.

The desktop console pipe (`Modstoke/UserData/console-endpoint.json`) is a
Windows named pipe and is not reachable from outside Wine. Use stdin/stdout or
the optional TCP port described below.

All of this is active only on the dedicated server (`SonsOfTheForestDS.exe`).
On a game client nothing is written to stdout and no port is opened. Set
`MODSTOKE_HOST_STATUS=1` on a client to get the status and event files for
testing.

## Requests

```text
[#<id> ][confirm ]<command>[ <arguments>]
```

- `<id>` is 1 to 64 characters from `A-Z a-z 0-9 . _ : -`. A line that starts
  with `#<id>` always gets a machine reply carrying that id.
- Host commands, including those mods add through `ServerHosting.RegisterCommand`
  (named like `admin.kick`), also accept `--json` (reply with `"id":null`) and
  `--id <id>` anywhere in their arguments. Older mod console commands only reply
  in JSON when the line starts with `#<id>`.
- `--actor <label>` and `--actor-steam <steamid64>` name the panel user behind a
  request. The host asserts them; they are not authenticated. stdin and TCP
  carry the server owner's rights, and a mod may use the SteamID only to
  restrict a staff account, never to grant more.
- Lines longer than 2048 characters are rejected. Input is read as UTF-8.

```text
#r12 status
players --json --id r13
#r14 stop
```

## Replies and events

Every machine line is `@modstoke ` followed by one compact JSON object and
`\n`. Lines never exceed 1 MiB. Anything else on stdout is log output and
should be passed through to the operator as is.

```text
@modstoke {"id":"r12","ok":true,"command":"status","state":"ready",...}
@modstoke {"id":"r15","ok":false,"command":"save","error":"busy","detail":"A save is already running."}
@modstoke {"event":"join","ts":"2026-11-05T18:02:11.204Z","sessionId":"3f2b9c4e-8d1a-4c57-9e0b-2a6f1d7c5e90","name":"Player","steamId":"76561190000000001"}
```

- Property names are camelCase, SteamIDs are strings and timestamps are UTC in
  the form `yyyy-MM-ddTHH:mm:ss.fffZ`. A `sessionId` is a GUID string that
  stays the same for one connection.
- Mods and log text can put arbitrary characters on stdout, but never a line
  that starts with `@modstoke `, and events never carry `id`, `ok` or
  `command`. Only TCP replies come from an authenticated channel.
- A failed reply has `error` (a code) and `detail` (text for the operator).
- Error codes: `unknown-command`, `invalid-arguments`, `invalid-id`,
  `not-ready`, `unavailable`, `busy`, `failed`, `refused`, `timeout`,
  `too-large`, `unauthorized`.
- A request refused before it reaches the game thread (Loader not ready,
  queue full, bad id) gets a reply only if it carried `#<id>`. `save` and
  `stop` from the server console still get through when the queue is full.
- Replies are never dropped. If stdout cannot keep up, the oldest queued
  events are dropped first.

## Commands

| Command | Reply body |
| --- | --- |
| `status` | The host status object, the same as `host-status.json`. |
| `version` | `protocol`, `loader`, `game`, `runtime`. |
| `players` | `count`, `max` and `players`, each with `sessionId`, `steamId`, `name`, `clientKind` (`modstoke`, `vanilla` or `unknown`), `life` (`alive`, `downed`, `dead`), `pos` {x,y,z}, `area` (always null for now), `joinedAt` (UTC ms), `pingMs`, `role`, `flags` {gliding, inCave, inWater, inVehicle, onZipline} and the raw `lifeState`. Mods can add fields. |
| `mods` | One row per mod: id, name, version, author, description, minLoaderVersion, loader (`modstoke`, `redloader`, `bepinex`), status, load time, error, SHA-256 and client requirement. |
| `requirements generate [--name <text>]` | Writes `Modstoke/Runtime/server-requirements.json` and returns it. |
| `save` | `saved`, `at`, `slot`, `day`, `path` (relative to the game folder when the save is inside it), `directory`, `sizeBytes`, `durationMs`. |
| `stop [--no-save]` | `saved`, `exitCode`, `saveDetail`. Sent before the game quits. |
| `saves` | `saves` with `id`, `kind` (`multiplayer` or `singleplayer`), `inGameDay`, `lastModified` (UTC ms), `sizeBytes` and `isActive`, newest first; `skipped` slots with a reason. Read-only. |
| `saves history [<slot>]` | The slot's earlier saves (the running one by default; `1` means `0000000001`): `slot`, `kind`, `entries` newest first with `number`, `id`, `savedAt` (UTC ms), `day`, `sizeBytes`, `reason` (`save`, `load`, `restore` or `game-backup`) and `undo` (the copy a restore kept of what it replaced, whatever its reason), `damaged` copies kept apart with their `problem`, and `staged`, the restore waiting for the next start, or null. |
| `saves restore <number\|id> [<slot>]` | Stages that earlier save to be put back. A number is a line of the list the last `saves history` of that slot printed, so autosaves in between can't shift it; panels should send the `id`. It is put back when the server next starts, before the world loads; what the slot holds by then is kept as an earlier save first. `slot`, `id`, `savedAt`, `day`, `restored` (false) and `staged`. One restore waits at a time; `saves restore --cancel` drops it (`dropped`). |
| `broadcast <text>` | Sends one line of chat from the server to every player: `recipients`, `failed`. At most 512 characters, no `<` or `>`. |
| `perf [--seconds N]` | Times each mod's per-frame work for N seconds (default 10, at most 60) and replies when done: `frames`, `frameMs`, and per mod `msPerFrame`, `maxFrameMs`, `calls`, `share`, `hooks` (game methods it patches) and its top methods. `notCovered` says what is not measured. One session at a time. |
| `config check` | Each known config file with its path, format, reload mode and whether it parses. |
| `config get` | The parsed `dedicatedserver.cfg` as `settings`, with the password masked and `passwordSet`; `restartRequired` lists every key, since the server reads it only at startup. |
| `reload` | `applied` and `restartRequired` config ids. |

`status` and `mods` without `#<id>` or `--json` print the usual human
summary. `players`, `save`, `stop`, `saves` and `broadcast` exist only on a
dedicated server. `save`, `stop`, `reload`, `broadcast` and `saves restore` are
accepted from the server console, the TCP port and the desktop console, not from
the in-game console.

A restore is staged rather than done at once because the running world would
overwrite it: the next autosave or the save `stop` makes writes the world in memory
back over the slot. Staged, it lands at start-up before the game reads the slot, and
the stop save is kept as an earlier save, so nothing played since is lost for good.

A native mod may set `description` and `minLoaderVersion` in its manifest. A
mod whose `minLoaderVersion` is newer than the Loader is not loaded
(`loader-too-old`). A minimum without a prerelease tag ignores the Loader's own
tag, so `0.4.3` accepts a `0.4.3-dev` build.

Players see a mod by a short name and a plain version, such as `Optics 0.0.45`,
in the mods menu, the server browser, the multiplayer screen, the console's mod
lines and the notice a server sends when it refuses them over mods. The short
name is the manifest's optional `displayName`; without one, its `name` minus a
leading "Modstoke". A mod the player doesn't have is named from its id
(`modstoke.optics` reads "Optics"). Versions drop build labels and commit
hashes. A server that refuses a player over required packages now says what to
install, update or turn on (`Modstoke.Loader.ModNames` formats all of these).

`help` lists every command, including those added by mods.

## Stopping the server

Set the Pelican egg's stop command to `stop`. The server saves the world,
replies, emits `stop`, and quits with:

| Exit code | Meaning |
| --- | --- |
| 0 | Saved, or nothing needed saving (`--no-save`, or no world loaded). |
| 2 | Stopped, but the save failed or timed out. |
| 3 | The stop watchdog had to end the process. It emits a last `stop` event with `"watchdog":true` first. |
| 70 | An unhandled exception while the process was already going down. |

The game refuses saves for a while after a world loads. A `stop` in that window
exits 0 with `"saved":null,"reason":"unchanged"` when nobody has joined since the
load, because the world is still the one on disk; otherwise it waits up to 15 s
for the game to allow the save.

The save times out after 30 s. A watchdog ends the process 50 s after `stop`
or 15 s after the game starts quitting, whichever is first, so a stop always
finishes inside Pelican's 60 s grace period.

## Files

All paths are under the game folder.

| Path | Contents |
| --- | --- |
| `Modstoke/Runtime/host-status.json` | Current state, versions, uptime, performance, players, memory, mod load results, last save, pending config changes, file integrity and TCP state. On a dedicated server, `world` holds `activeSlot`, `inGameDay` (0 on the first day), `timeOfDay` (game minutes 0-1439), `dayStartedAt` (UTC ms), `dayCycleWhenEmpty`, `clockRunning` and `saving`; `lastSave` holds `at` (UTC ms), `slot`, `ok`, `durationMs` and `sizeBytes`. `frames` covers the last 10 s: `fps`, `frameMs` {avg, p95, max}, `tickLag` (frames over twice the median or 100 ms) and `gc` for the managed runtime. `modImpact` is the last `perf` result. Rewritten atomically every 2 s and soon after any change, and at least every 5 s while the game thread is busy loading or saving. |
| `Modstoke/Runtime/events.ndjson` | The event stream, one JSON object per line without the prefix. Rotates once to `events.previous.ndjson` at 4 MiB. |
| `Modstoke/Runtime/crash-yyyyMMddTHHmmssZ.json` | Written when an unhandled exception takes the server down: the exception, the mod it came from if known, recent Unity errors and the last 200 log lines. The newest 10 are kept. Game clients write the same report. |
| `Modstoke/Runtime/openacai-last-run.json` | The current run: its mods, whether a player has had a minute in a world, how many starts in a row before it closed before that, and how it ended (`quit`, or `crash` with the report and mod). The next start reads it and logs a crash, a Unity crash or a run that did not close. On a game client, two bad starts in a row bring the safe start: the next start leaves out the mods added since the last good start and asks on the title whether to turn them off (or `safestart off` / `safestart keep` in the console). A dedicated server only logs it. `MODSTOKE_SAFE_START=0` in the environment turns the safe start off. |
| `Modstoke/UserData/map/` | Map layers for the panel's 3D island: `layers.json`, models, placements and terrain patches that mods publish through `MapLayers` (see the [SDK reference](sdk.md#map-layers)). Written 20 s after the world loads, after world saves and after changes, at most every 30 s. An install not yet moved by Bootstrap uses `OpenACAI/UserData/map/`. |
| `Modstoke/UserData/Saves/History/` | Earlier saves of each slot, taken after every save and when the world loads: the newest 10, one a day for 7 days, at most 512 MB a slot (see the [SDK reference](sdk.md#save-history) for the settings). Damaged copies sit apart in `damaged/`; `restore.json` and `staged/` hold a restore waiting for the next start. The server's own saves stay where the game keeps them, `%USERPROFILE%\AppData\LocalLow\Endnight\SonsOfTheForestDS\Saves\DedicatedServer\Multiplayer\<slot>` unless `-userdatapath` moves them. |
| `Modstoke/Runtime/server-requirements.json` | The required-mods list built from the installed mods, rewritten each time a dedicated server becomes ready and by `requirements generate`. Admin enforces its own copy (`RequiredModsFile`); this one is for listings and the join flow. |

`state` in the status file is one of `starting`, `loading`, `ready`, `saving`,
`stopping` or `crashed`. The first time it reaches `ready` the server also
prints:

```text
@modstoke {"event":"ready","ts":"...","protocol":1,"loader":"...","game":"...","pid":1234,"players":0,"maxPlayers":8}
```

The status file stops being rewritten once the server quits, so treat the
server as running while `updatedAt` is less than 15 s old, and as stopped
after that. The host agent's own view of the process wins when it has one.
`pid` is the Windows process id inside Wine, not a Linux pid.

`pendingMods` lists the mod installs and removals the native installer
queued in `Modstoke/Runtime/pending/` while the server ran: `id`, `action`
(`install` or `remove`), `modId`, `version`, `archiveSha256`, `queuedUtc` and
`requestedBy`. The installer applies them before the next start; the Loader
only reports them.

## Events

| Event | Fields |
| --- | --- |
| `ready` | `protocol`, `loader`, `game`, `pid`, `players`, `maxPlayers` |
| `stopping` | `reason` |
| `stop` | `exitCode`, `saved` |
| `join` | `sessionId`, `name`, `steamId`, `clientKind`, `joinedAt` (UTC ms). Sent once the client kind is known, at most 20 s after connecting, and always before that player's chat or leave. |
| `leave` | `sessionId`, `name`, `steamId`, `reason` (`quit`, `timeout`, `kick`, `ban` or `unknown`; a client crash shows as `timeout`), `sessionMs` |
| `chat` | `channel` (`game`, `command`, or `server` for `broadcast`), `sessionId`, `name`, `steamId`, `text` |
| `saved` | `slot`, `day`, `sizeBytes`, `durationMs`, `reason` (`autosave`, `command` or `stop`), `path` |
| `save-failed` | `slot`, `reason`, `error` (`failed`, `timeout`, `refused`), `detail`. Also sent when a game save starts and has not finished after 30 s. |
| `save-damaged` | `slot`, `reason` (`save`, or `load` for a world loaded from a damaged save), `problem`. The damaged copy is kept apart; `saves history` lists the good ones. |
| `day` | `slot`, `day`, `at` (UTC ms), when the in-game day advances |
| `mod-error` | `id`, `name`, `loader`, `error` |
| `patch-removed` | `mod` (its id, when the Loader knows it), `assembly`, `method`, `failures`, `error`: a mod's patch on a game method failed 20 times and came off that method |
| `integrity` | `status`, `mismatches` |
| `crash` | `file`, `exceptionType`, `message`, `mod` |

Mods publish their own events with `Modstoke.Sons.ServerHosting.Emit`. Their
type always contains a dot, for example `admin.kick`. Each type may send a burst
of 100 and then 20 per second; the rest are dropped and counted in the status
file's `events.rateLimited`, next to `events.dropped` for lines a slow reader
missed. An outcome that arrives after a command's reply is an event carrying
the request id as `correlationId`.

## Mod commands

A mod adds a host command with
`ServerHosting.RegisterCommand(name, description, request => ServerHostReply.Ok(data))`.
The handler runs on the game thread, must not block, and returns exactly one
reply: `ServerHostReply.Ok(data, message)` or `ServerHostReply.Fail(code, detail)`
with a protocol error code. The request carries `Id`, `Command`, `Arguments`
(host flags removed), `Origin` (`stdin`, `tcp`, `pipe`, `game` or `other`),
`Confirmed`, `ActorLabel` and `ActorSteamId`. Extra player fields for
`players` come from the `ServerHosting.PlayerFields` event.

## TCP

Set both variables in the container to open a local port as well:

| Variable | Value |
| --- | --- |
| `MODSTOKE_HOST_PORT` | Port 1-65535. The server listens on 127.0.0.1 only. |
| `MODSTOKE_HOST_TOKEN` | Shared secret, at least 16 characters. |

The first line a client sends must be the token, within 10 s. The server then
answers `@modstoke {"id":null,"ok":true,"command":"auth","protocol":1}`, or
`unauthorized` and closes. After that the protocol is the same as stdin, every
request gets a JSON reply on its own connection, and events go to all
connected clients. At most two clients can be connected; a new connection
replaces one that has not authenticated yet, and is closed when both are
authenticated. A client that stops reading for 10 s is disconnected. The token
is never logged, and the server removes it from its environment so child
processes do not inherit it.

## Wine notes

- Check once that ordinary log lines reach the container console. BepInEx
  writes the log to its console handle (`CONOUT$`), while machine lines are
  written to the original stdout handle.
- Keep `Logging.Console.StandardOutType` in `BepInEx/config/BepInEx.cfg` at
  `Auto` or `StandardOut`. `ConsoleOut` can close the original stdout and the
  agent then sees no machine lines.
- On a dedicated server, RedLoader and SonsSdk message boxes are written to
  the log instead of opening a dialog, so nothing waits on a display.
