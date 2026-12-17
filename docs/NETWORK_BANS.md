# Network bans

Modstoke moderators can ban a player across every server that follows Modstoke's network ban list, and the player can
appeal on modstoke.com. A server only takes part if its owner opts in with a key. Without one the Loader never
contacts the site.

## Setting it up

1. Ask a Modstoke admin for a server key. They turn on following the list for your server and, if you want it,
   sending cases.
2. Put the key in `Modstoke/UserData/network-bans.json` on the server:

   ```json
   {
     "key": "<your server key>",
     "follow": true,
     "reports": false,
     "allowed": []
   }
   ```

3. Run `bans.reload` on the server console (or restart), then `bans.status` to see the list arrive.

| Setting | Default | What it does |
|---|---|---|
| `key` | none | The server key. Nothing below happens without it. |
| `follow` | `true` | Refuse players the list bans. |
| `reports` | `false` | Send cases about players your anti-cheat blocked (see below). |
| `allowed` | `[]` | SteamID64s you let in even while the list bans them. |

The key is never logged or shown by any command. Keep the file private: anyone with the key can fetch the list and
send cases in your server's name.

## What a banned player sees

The server refuses them as they join, with one line in the server's language: the reason, the end date or
"permanent", and the appeal link `https://modstoke.com/bans/appeal/#<ban id>`. A Modstoke client shows it in the
game's kick popup, titled "Network ban" in the player's language. A vanilla client only gets the game's generic kick
message.

The server log and the host event `bans.refused` name the player and the ban. Players already on the server are
checked again whenever the list or the `allowed` list changes, so a new ban also removes a listed player who is
playing. A ban stays on the list while it is under appeal, unless a moderator suspends it.

## The list

- Fetched every five minutes off the game thread, backing off up to an hour while the site can't be reached.
- Signed with Ed25519. The Loader ships the site's public keys and checks the signature over the exact bytes before
  reading anything. A list signed with an unknown key, or with a bad signature, is refused.
- Each list is good for 24 hours. A server that can't get a fresh one keeps enforcing the last until it expires and
  then refuses nobody. It never enforces an expired list, and never steps back to an older one.
- Kept across restarts in `Modstoke/UserData/network-bans.list.json`, checked again on load, and deleted once expired.

## Console

| Command | What it does |
|---|---|
| `bans.status` | Key set or not, the settings, the list held and how the last fetch went. |
| `bans.check <steamId>` | Whether the list bans a player, and whether you let them in. |
| `bans.allow <steamId>` | Let a listed player in anyway. Server console only. |
| `bans.disallow <steamId>` | Stop letting them in. Server console only. |
| `bans.reload` | Read `network-bans.json` again. Server console only. |
| `bans.refresh` | Fetch the list now. Server console only. |

## Cases

With `reports` on, a server's anti-cheat can send Modstoke's moderators a case about a player it blocked. A case is a
report for a person to read. It never bans anyone by itself, and a moderator needs the events, not just a note.

```csharp
// Each time an action is actually refused:
NetworkBans.Blocked(steamId, "DropItem", "412 m from the player");

// When the anti-cheat escalates, such as a jail after repeated blocks:
NetworkBans.Report(steamId, BanCategory.Items, "Jailed after 5 blocked attempts in 30 minutes.");
```

- Only refused actions count, never a passive or uncertain observation.
- Blocks are kept for a day, up to 200 a player. The same refusal again within a minute is one event with a count.
- SteamIDs in a detail are replaced with `[player]`.
- The site takes a limited number of new cases from a server each day (20 by default). One over the limit waits an
  hour and tries again, for up to a day. A report about a player whose case is still open joins that case.
- The log names each case number and, once moderators close it, whether a ban followed. Open case numbers are kept
  in `network-bans.cases.json`. Cases not yet sent are lost on a restart.
- Modstoke Admin reports a player when its guard jails them.

Mods can also read `NetworkBans.Enforcing`, `TryFind(steamId, out ban)` and `IsAllowed(steamId)`.

## Testing against a local stub

`"site": "http://127.0.0.1:<port>"` points the Loader at a stand-in on the same machine, and
`"testKeys": { "<key id>": "<base64 public key>" }` lets that stand-in sign lists with its own key. Both work only for
a site on the same machine. Any other site turns network bans off.
