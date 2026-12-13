# Phasmophobia Private Server egg for Pelican

A Pelican egg that runs a private Phasmophobia server for modded play: a Photon-compatible relay plus stand-ins for the
Unity services the game calls (remote config, cloud code, leaderboards). Players need the matching client mod, which is
not part of this repository.

## Install the egg

1. In the panel: **Admin > Eggs > Import**, and import `egg-phasmophobia.json` (from a file, or by URL:
   `https://raw.githubusercontent.com/Trollmeneerr/pelican-phasmophobia-egg/main/egg-phasmophobia.json`).
2. Create a server with the egg and **one TCP port**, the primary port. Set **Public address** to the domain or IP
   players connect to.
3. The installer downloads this repository and builds the server into `app/` (`install.sh`, in the .NET 10 SDK
   image). The server runs in `ghcr.io/pelican-eggs/yolks:dotnet_10`.
4. Start it. Players type the address from the console (`Players connect to: <address>:<port>`) into the mod's one
   setting, **Mod Manager > Settings > Private server**. Nothing else to set up: there is no access key, and the mod
   accepts the server's own certificate. Anyone with the mod and the address can play.

**Updating:** reinstall the server. Only `app/` is replaced; the certificate, `remote-config.json`,
`badges.json`, `badge-unlocks.json` and `cloud-code/` stay. To build a fork, change **Source repository** and **Source branch** in the egg's variables.

## Files in the server's folder

- `server.pfx`: the HTTPS certificate, created on first start. (An `access-key.txt` from an older version is no longer
  used and can be deleted.)
- `remote-config.json`: active event, map rotation, Twitch drops and so on. It is read on every request, so edits apply
  at once. The [Phasmophobia Config plugin](https://github.com/Trollmeneerr/pelican-phasmophobia-config) edits it from the
  panel.
- `badges.json`: badges players earned on this server. They never reach an official account.
- `badge-unlocks.json`: created switched off (`"allPlayers": false`) with every badge name known from the official
  service. Set `"allPlayers": true` to give every player the listed badges plus every badge anyone earned here. Read
  again whenever it changes.
- `cloud-code/<Module>/<Function>.json`: what the game gets as `output` for that Cloud Code call. Paste a response
  captured from the official service here (only the part inside `"output"`) and it is used at once, no restart or
  rebuild. A file that doesn't parse is ignored (with a warning) and the built-in answer is used. Shipped:
  - `SeasonalEventModule/GetEventProgress.json`: the Holiday 2026 event as the official service sends it (tasks 100,
    101 and 200, trophy stages 100/800/1800/3300, ends 2027-01-05). Change `communityScore`, the tasks' `progress` and
    `endDate` to move the event along. Player scores and claimed rewards stay 0: rewards aren't handed out.
  - `PlayerModule/GetPlayerCosmetics.json`: `{"items": []}`. Not yet checked against an official response.

  `GetPlayerBadges` and `SetChallengeTrophy` keep state per player and can't be replaced by a file. Default files are
  only created when missing, so edits survive updates; delete a file to get the newest default after an update.

## Without Pelican

```
docker build -t phasmo-server .
docker run -d -p 16311:16311 -e PUBLIC_ADDRESS=your.domain -v phasmo-data:/data phasmo-server
docker logs <container> | grep "Players connect to"
```

## Development

- `server/`: the server (.NET 10). Calls it doesn't know are logged as `UNHANDLED`. For a Cloud Code call, a file in
  `cloud-code/` is enough (ship it as a default in `server/Defaults/cloud-code/`); otherwise add an answer to a module
  in `server/Services/Modules.cs`, or write a new `IServiceModule` and register it in `Program.cs`.
- `docs/client-mod.md`: what the client mod has to do to talk to this server.
- `smoketest/smoketest.py <address>:<port>`: two-player protocol test.
