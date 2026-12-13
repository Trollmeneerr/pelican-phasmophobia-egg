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
4. Start it. The join code is in the console after each start. Don't share it with people you don't trust: it holds the
   access key.

**Updating:** reinstall the server. Only `app/` is replaced; the access key, certificate, `remote-config.json` and
`badges.json` stay. To build a fork, change **Source repository** and **Source branch** in the egg's variables.

## Files in the server's folder

- `access-key.txt`, `server.pfx`: created on first start. To lock everyone out, delete `access-key.txt` and restart:
  the join code changes.
- `remote-config.json`: active event, map rotation, Twitch drops and so on. It is read on every request, so edits apply
  at once. The [Phasmophobia Config plugin](https://github.com/Trollmeneerr/pelican-phasmophobia-config) edits it from the
  panel.
- `badges.json`: badges players earned on this server. They never reach an official account.
- `badge-unlocks.json` (optional): `{"allPlayers": true, "badges": ["..."]}` gives every player the listed badges plus
  every badge anyone earned here. Read again whenever it changes.

## Without Pelican

```
docker build -t phasmo-server .
docker run -d -p 16311:16311 -e PUBLIC_ADDRESS=your.domain -v phasmo-data:/data phasmo-server
docker logs <container> | grep "Join code"
```

## Development

- `server/`: the server (.NET 10). Calls it doesn't know are logged as `UNHANDLED`; add an answer to a module in
  `server/Services/Modules.cs`, or write a new `IServiceModule` and register it in `Program.cs`.
- `smoketest/smoketest.py <join code>`: two-player protocol test.
