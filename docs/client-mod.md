# Client mod: what it needs from this server

The mod itself is not in this repository. This page lists what the server expects from the mod, so the two stay in step.

## TL;DR of the latest server update

- **No access key and no certificate pinning any more.** The player only enters `address:port`. The server ignores the
  Photon app ID and the `X-Private-Key` header; a fresh container works with no setup. The mod accepts the server's
  self-signed certificate for the requests it redirects to that server (and only those).

- The URL rewrite and Photon roles are unchanged.
- **GetEventProgress** now returns the official Holiday 2026 layout instead of an empty event: tasks 100 and 101 are
  community goals (`kind` 2, thresholds 70M and 140M), task 200 is a personal goal (`kind` 1, threshold 200), trophy
  stages are 100/800/1800/3300, and the event ends `2027-01-05T23:59:59Z`. Player scores and claimed rewards are
  always 0. If the mod patches or hides the event UI because the server used to send an empty event, that workaround
  can go.
- **Every Cloud Code answer can now come from a file.** On the server that is `cloud-code/<Module>/<Function>.json`.
  It holds only the part inside `"output"`, is picked up live, and needs no rebuild. To support a new call or fix a
  response format, capture the official response and drop it in. No server release is needed.
- **Badges:** `badge-unlocks.json` now ships with the 62 known official badge names and is switched off. Setting
  `"allPlayers": true` gives every player all of them. The response format is unchanged: a plain array of names.
- **Still unverified, please capture:** the official responses of `PlayerModule/GetPlayerCosmetics` (the server
  guesses `{"items": []}`), plus the request **and** response bodies of `SeasonalEventModule/AddSeasonalEventScore`,
  `AddEventScores`, `ClaimEventReward` and `GetLoginRewards`. With those, the server can track event scores per player.

## Connection

- The player enters `<address>:<port>`; the console shows it as `Players connect to: ...`.
- HTTPS and Photon share that one TCP port. The first byte decides: `0xFB`/`0xF0` is Photon, anything else is TLS.
- The certificate is self-signed. Accept it for requests sent to this server; don't use CA validation.

## Unity services (HTTPS)

Rewrite `https://<host>/<path>` to `https://<address>:<port>/<host>/<path>`, with the original method and body. A call the server doesn't know gets `404` with Unity's error
format (`code` 54), and the server logs it as `UNHANDLED`.

Hosts to redirect:

| Host | Served |
| --- | --- |
| `player-auth.services.api.unity.com` | `external-token/steampowered.com`, `session-token`, `anonymous` |
| `social.services.api.unity.com` | `/v1/names/{id}` (GET/POST) |
| `config.services.api.unity.com` | `/settings`, the server's `remote-config.json` |
| `cloud-code.services.api.unity.com` | `/v1/projects/{id}/modules/{Module}/{Function}`, see below |
| `leaderboards.services.api.unity.com` | `GET .../scores`, always empty |

Sign-in: the session token the server hands out starts with `private-`. Official session tokens are refused with
`401`, so the game signs in again. Keep the official tokens apart from the private-server ones.

### Cloud Code

The request body is `{"params": {...}}` and the response is `{"output": <value>}`, as with the official service. The
project ID in the path is ignored.

| Function | Answer |
| --- | --- |
| `PlayerModule/GetPlayerBadges` | Badge names earned on this server, plus `badge-unlocks.json` when switched on. Reads `params.unityID`; without one, the token's `sub`. |
| `PlayerModule/SetChallengeTrophy` | Keeps `params.eventName` for the caller (from the `Authorization` token). Always `true`. |
| `SeasonalEventModule/GetEventProgress` | File, Holiday 2026 layout (above). |
| `PlayerModule/GetPlayerCosmetics` | File, `{"items": []}` (unverified). |
| `PlayerModule/PlayerAuthenticate` | `{"banStatus": false, "banReason": 0, "banExpireUnixTimestamp": 0}` |
| `PlayerModule/GetPlayerPlatforms`, `GetMessages`, `GetSaveCommands` | Empty lists |
| `PlayerModule/AcknowledgeMessage`, `AcknowledgeSaveCommands` | `true` |
| `PlayerModule/CheckForceBackup`, `IsReservedName` | `false` |
| `LegacyProgressionModule/GetLegacyBadge`, `SetLegacyBadge`, `SetLegacyLevel` | Neutral values |
| `ModerationModule/ReportPlayer`, `SelfPlayerReport` | `false` |
| `SeasonalEventModule/AddSeasonalEventScore`, `AddEventScores` | No score change, everything 0 |
| `SeasonalEventModule/GetLoginRewards` | `{"rewards": []}` |
| `SeasonalEventModule/ClaimEventReward` | `false` |
| `TwitchDropsModule/CheckTwitchConnection`, `GetEntitlements` | Not connected, no rewards |

A file in `cloud-code/` overrides every row except the first two.

## Photon

The server plays the name, master and game roles on the same port. The mod names the role in the first message, where
Photon normally puts the app ID (`private-name`, `private-master`, ...). Logging in to the name server is open: the app ID
is ignored. Later roles accept the token from the previous one. Addresses the server hands out use a placeholder
host: the mod reads the role from it and connects to the server the player chose.

## Capturing a response

Call the official endpoint with a signed-in player's token, as the game does, and copy only the value of `"output"` into
`cloud-code/<Module>/<Function>.json` on the server. Leave out anything personal, such as Steam IDs, Unity IDs or names.
Only the format matters.
