# radio

Any number of **stations**. Each station plays its JSON playlist top to bottom (looping) on
its own live timeline: every listener of a station hears the same moment.

Three containers (`docker-compose.yml`), so the app can be updated without interrupting audio:

| Service | Folder | What |
|---|---|---|
| `radio` | `proxy/` | [Caddy](https://caddyserver.com/docs/caddyfile/directives/reverse_proxy): `/stream/*`, `/live/*` -> `audio`; the rest -> `api`. Rarely changes. |
| `api` | `api/` | .NET 10 [minimal API](https://learn.microsoft.com/aspnet/core/fundamentals/minimal-apis): pages, stations, votes, stats, playlist changes. Owns `/data`. |
| `audio` | `audio/` | [Liquidsoap 2.4](https://www.liquidsoap.info/doc-2.4.6/): decodes, encodes, clocks and serves the streams. Asks the API for each next track. |

`docker compose pull && docker compose up -d` restarts only changed images. An `api` update is
not heard: the engine keeps `PREFETCH` tracks downloaded ahead, and streams never pass through
the API. The API re-syncs the engine's stations every 5 s, so either can restart in any order.
Tests: `dotnet test api`.

```mermaid
flowchart LR
  B["Browser<br/>app.html + js"] -->|"pages, /stations, /nowplaying, /vote"| P
  B -->|"/stream/name (MP3)"| P
  W["Playlist pusher<br/>playlist.py, curl"] -->|"POST /playlist"| P
  J["jellytune"]:::ext -->|"POST /playlist/name/sync"| P
  S["Source client<br/>BUTT, broadcast page"]:::ext -->|"/live/name"| P
  P["radio (Caddy) :8000"] -->|"everything else"| A
  P -->|"/stream/*, /live/*"| L
  A["api (.NET 10) :8080<br/>core: stations, now playing<br/>extras: votes, mixes + tags, live clock"] -->|":8001 create, flush, skip, status"| L
  L["audio (Liquidsoap)"] -->|":8081 /internal/next, /internal/started"| A
  A --- D[("/data/stations<br/>JSON per station")]
  L -->|"downloads each track"| T[("track URLs")]
  classDef ext stroke-dasharray: 5 5
```

Dashed: optional extras (live broadcast, jellytune live clock). A station that uses neither never touches them.

| Path | What |
|---|---|
| `/` | home: Listening now, Mix stations, Band stations (one artist each, A-Z), Recently posted shows |
| `/listen/<name>` | player page for one station, in its color |
| `/stream/<name>` | 128 kbps MP3 stream |
| `/nowplaying/<name>` | `{name, color, tracks, listeners, title, artist, album, elapsed, duration, track, previous, upcoming, ...}` |
| `/stations` | the same for every station, as a list |
| `POST /playlist` | create or replace a station (`Authorization: Bearer <token>`) |
| `POST /playlist/<name>/append` | add tracks to the end (`[...]` or `{"tracks": [...]}`; same token). Nothing restarts |
| `POST /playlist/<name>/shuffle` | shuffle a station (no body; same token): the new order starts after the current song |
| `DELETE /playlist/<name>` | delete a station: stops it and removes its files (same token) |
| `POST /vote/<name>` | thumbs up/down on the current song (`{"session", "track", "vote"}`; no token) |
| `/autoskipped/<name>` | recordings the station now always passes over |
| `/show/<artist>/<show>` | play one show start to finish (see Shows) |
| `/history/<name>` | the last 100 songs it started, newest first: `[{at, title, artist, album, listeners}]` (not on the page) |
| `/broadcast/<name>` | browser page that sends your audio to a broadcast station |
| `/live/<name>` | source mount of a broadcast station (WebSocket or Icecast; password = token) |

## Building playlists

```sh
python playlist.py scrape https://any-site/page-with-mp3-links -o mix.json   # generic: url + title
python playlist.py shuffle acdc.json                                           # randomize in place
```

Playlist format: see `playlist.example.json` (`url` required; `title`, `artist`, `album`, `tags`
optional). Order = play order.

**Enrich** (tags, for mix stations): scrape -> enrich -> push. Tags each song with the studio album
it came from, in place; rerun after every scrape:

```sh
dotnet run tools/enrich.cs -- rush.json Rush
dotnet run tools/enrich.cs -- roger-waters.json "Roger Waters" "Pink Floyd"   # covers: list more bands
```

Each band's rules are `tags/<band>.json`: studio albums (name, year) and their songs, each with
optional extra regexes for bootleg spellings. A missing file is built from
[MusicBrainz](https://musicbrainz.org/doc/MusicBrainz_API) (studio albums only, earliest release);
an existing one is kept, so add aliases there by hand. A track whose title is one of those songs gets
`song:<slug>`, `album:<slug>`, `album-year:<year>` (e.g. `song:firth-of-fifth`,
`album:selling-england-by-the-pound`, `album-year:1973`); other tags on the track are kept. The tool
prints the most common untagged titles, to grow the alias lists. Matching rules: top of `tools/enrich.cs`.

## Player page

The station list and the player are one page (Preact + htm, vendored in
`api/Radio.Api/wwwroot/js/vendor`, no build step). The station you tune in keeps playing while
you browse: a **mini player** pinned to the bottom shows it (song, progress, thumbs, stop; tap
it for the full player). Opening another station does not switch the audio until you press
**Tune in** there. Tab title and the phone's lock screen show the song playing.

- **Visualizers**: a dropdown under the song picks Spectrum, Spectrogram, Oscilloscope,
  Vectorscope (stereo), Radial, Level meters, Milkdrop or Off (remembered per browser). All drawn
  in the listener's browser (Web Audio `AnalyserNode`); the server does nothing extra. Nothing is
  drawn while the tab is hidden. Volume is a Web Audio gain after the visualizers, so they don't
  shrink when the slider is low. Milkdrop is [butterchurn](https://github.com/jberg/butterchurn)
  (WebGL), loaded from unpkg only when picked; a new preset every 30 s, click it for the next.
- **Stays connected**: while tuned in, the page reconnects by itself when the stream drops
  (a `radio` or `audio` container update or restart: listeners hear a few seconds of silence, no
  click needed; an `api` update is not heard at all), when
  audio stalls for 8 s, or when it falls more than 15 s behind live. Pausing from outside the
  page (media keys, lock screen, headset) counts as Stop, so resuming rejoins live. Other players
  (VLC, ...) reconnect only if they do so themselves.
- **Thumbs**: anyone tuned in can vote 👍 or 👎 on the song playing, one vote per browser
  session per song (an incognito window is another vote, by design). 👎 is a skip vote: the song
  is skipped once **more than half of the current listeners** vote 👎 (at least 1, so a lone
  listener skips at once). 👍 is a tally and takes back your 👎. Votes name the song (`track`, a
  hash from `/nowplaying`), so a late vote can't land on the next song. Not on live or broadcast
  stations.
- **Auto-skip**: each recording (track URL) keeps `plays` (started with someone listening),
  `skips` (consensus skips) and `ups` in `/data/stations/<name>.stats.json`. A recording played
  **3+ times and skipped on more than half** of them is passed over from then on, and listed under
  "Auto-skipped recordings" on the station page (read-only; to undo, edit or delete the stats
  file and restart the `api` container). Re-pushing a playlist keeps the history. If every track is auto-skipped,
  the station plays them anyway.

## Stations

```sh
python playlist.py push https://radio.example.com acdc.json --name acdc --color "#8AFB17"
```

- `--name`: 1-40 of `a-z 0-9 -`. Pushing an existing name **replaces** its playlist (no warning);
  the current song finishes, then the new list starts from the top.
- `--color`: `#RRGGBB`. Optional: a new station gets a random one from a bright palette; a
  replaced station keeps its color unless you pass one.
- No rebuild or redeploy. Stations, playlists and play positions live in the `radio-data` volume
  (`/data/stations/<name>.json`, `.pos`, `.playing`), so restarts carry on where they were:
  an `api` restart is not heard; after an `audio` restart the song that was playing starts again
  from its beginning (the engine's downloaded-ahead tracks are not skipped).
- A bare JSON array POSTed without a name goes to the station `main`.
- Loudness is evened out between songs (playlist and mix stations, not broadcasts): each
  downloaded track is measured (integrated LUFS) and played at one fixed gain toward -16 LUFS,
  boost capped at +6 dB, with a -1 dBFS peak limiter (`audio/radio.liq`, `level`).
- Broken URLs are skipped. Delete a station: `python playlist.py delete <station-url> --name acdc` (`DELETE /playlist/<name>`, same token; stops it and removes its files).

### Mix stations

A **mix** owns no tracks: on every song it picks live from other stations' current playlists, so
edits, additions and deletions of the source stations apply from the next song.

```sh
python playlist.py push https://radio.example.com --mix classic.json --name classic
# (the file holds just the "mix" object below); or POST the whole body with curl:
#   curl -H "Authorization: Bearer $RADIO_TOKEN" -H "Content-Type: application/json" -d @classic-full.json https://radio.example.com/playlist
```

```json
{ "name": "classic", "color": "#8AFB17", "mix": {
    "stations": ["yes", "genesis"],
    "years": [null, 1979],
    "artist": "regex", "album": "regex", "title": "regex",
    "tags": ["album:foxtrot", "album:trespass"] } }
```

- `stations`: optional; omitted or empty = every eligible station but hidden ones. Live, broadcast
  and other mix stations are never sources; unknown names are ignored.
- `years`: optional `[min, max]` (inclusive, either may be `null`). The year comes from the album:
  a trailing `-MM-DD-YY` (`London-05-24-75`), else a leading 4-digit year (`1971 Demos`), else a
  leading 2-digit year before a space or `s` (`73 Soundboards`, `70s Demos`; 50+ = 19xx). Albums
  with no parseable year are excluded when `years` is set.
- `artist`, `album`, `title`: optional regexes (.NET syntax, `(?i)` for case-insensitive); all given
  must match. 100 ms match timeout; a timeout counts as no match.
- `tags`: optional; a track needs at least one of them (case-insensitive). Omitted or empty = no
  tag filter. Example: the prog-70s station = Camel + Genesis songs from their pre-1979 studio albums,
  from shows of any year: `{"stations": ["camel","genesis"], "tags": ["album:foxtrot", ...]}`.
- Each song: a source station is chosen uniformly among those with a match, then a random matching
  track. With `"balance": 0..1` an artist is chosen instead (across all sources), weighted
  tracks^(1 - balance): 0 = per track (an artist with 800x the tracks plays 800x as often), 0.5 = square
  root (28x), 1 = every artist equal; then one of their tracks. Each song is an independent draw, so an
  artist can play twice in a row. `"balance_by": "album"` weights each show (artist + album) the same
  way instead of each artist. Recent tracks (last 200) and the previous source are avoided when alternatives exist;
  tracks a source auto-skipped are excluded. A file on two sources is one track (URLs compared
  without scheme, `www.` or escaping), for that check and for the mix's track count.
- A mix's auto-skipped list (`/autoskipped/<mix>`) = its sources' auto-skips that it matches.
- **Band stations as mixes of the pool**: `python playlist.py to-mix <url> --name rush --artists Rush
  --balance 0.5 --by album` merges the station's plays, votes and auto-skips into the pool
  (`POST /playlist/<pool>/stats-from/<station>`, matched by URL without scheme, `www.` or escaping; once
  per pair unless `?again=1`), deletes the playlist and creates the mix with the same name and color.
  Listeners drop for a moment. Stats are then shared: a recording auto-skipped anywhere is skipped everywhere.
  The page lists a mix of exactly one artist under Band stations; every other station is a Mix station.
- **Hidden source**: push a playlist with `"hidden": true` (`playlist.py push ... --hidden`) to keep it
  off `/stations` and out of every mix that doesn't name it. Example: `shuffle-all` = a mix of the
  hidden `andymp3-all` (every artist), and `shuffle-stations` = the same pool filtered to the band
  stations' artists, each equally likely.
- **Refreshing a big source in one step**: upload the new list in chunks to a hidden staging playlist
  (`POST /playlist`, then `/append`), then `POST /playlist/<pool>/tracks-from/<staging>`: the pool's
  tracks become the staging list's at once and the staging station is deleted. The pool keeps its stats,
  color and hidden flag, so a failed upload never leaves the mixes on a half list.
- Plays and votes count toward the source station; the mix keeps no stats. Combining `mix` with
  `tracks`, `live`, `broadcast` or `fallback` is rejected, as is a bad regex or `years`.

### Visitor stations

Anyone can make a private mix at `/make` (no token): pick artists and, optionally, a year range. The
station is a hidden mix of the pool (a hidden playlist station, `VISITOR_POOL`, default
`andymp3-all`) filtered to those exact artist names: visitors never send URLs or regexes. It gets a
random name (`dusty-fiddle-86`); the player's Share button sends its link.

- Deleted if nobody tunes in within `VISITOR_START_SECONDS` (600) of creation, or
  `VISITOR_IDLE_SECONDS` (300) after the last listener leaves. A restart gives each one a fresh idle window.
- Limits: `VISITOR_MAX` (20) alive at once, `VISITOR_PER_IP_HOUR` (3) per client address (Cloudflare's
  `CF-Connecting-IP`, else the connection's), 1 alive per browser session, 50 artists.
- Making a station again from the same browser session updates it in place (same name and link; at most
  every 10 s; timers and the per-IP count unchanged). `/make` starts from its current choices
  (`GET /visitor/mine?session=...`).
- No pool station = off (`/make` says so). API: `GET /visitor/artists`, `POST /visitor`
  `{"session", "artists": [...], "years"?: [min|null, max|null], "balance"?: 0..1}` -> 201 `{name}`
  (new) or 200 `{name}` (updated); 429 = a limit.
- Mixes can use the same filter: `"artists": ["Rush", "Yes"]` (exact, case-insensitive).
- The builder's slider sets `"balance"` (default 0.5; see Mix stations).

### Shows

The home page lists the 30 shows posted most recently ("Recently posted": 10, then More); `/shows` picks any show
by artist. A show plays start to finish in order, then stops. Its address is
`/show/<artist>/<show>` (e.g. `/show/Rush/Charlotte-11-22-26`): opening it makes the show's station,
or joins it in sync if someone is already listening; once it has ended, opening it (or Play again)
starts it from the top for everyone tuned in. The station is hidden, shows under Listening now while
someone listens, and is deleted like a visitor station when nobody does. Plays and votes count on the
pool, so they are shared with every mix drawn from it.

- Newest and play order come from the pool's order: radio-refresh uploads it newest show first, each
  show's tracks in the maintainer's list order. Nothing else needs to keep shows.
- `GET /shows/recent`, `GET /shows/list?artist=<name>`: `[{artist, album, tracks, date}]`, newest added
  first. `date` comes from the show's name (`"1975-05-24"`, `"1971"` or null). `/shows` sorts an artist's
  shows by added or date, either way (undated shows last).
- `GET /shows/random[?artist=<name>]`: one show at random `{artist, album, tracks}`, nothing plays. `/shows`
  shows one (of the picked artist, if any) with Play and Next.
- `POST /show {"artist", "album"}` (no token) -> `{name}`: 201 made, 200 joined or restarted.
- Limits (env): `SHOW_MAX` alive (default 20, separate from visitor stations), `SHOW_PER_IP_HOUR`
  new show stations per IP per hour (default 10).

### Live stations (jellytune)

`"live": true, "start": <i>` in the POST makes a **live** station: hidden from `/` and
`/stations` (reachable only by its name), no looping, and `start` is the song playing right now.
A POST whose `start` song is already playing just swaps the queue; any other jumps to it.
Optional `fallback: [...]` loops when the queue runs out; an empty `tracks` switches to it at
once (jellytune's "Radio: off"). Omit `fallback` to keep the last one sent.
[jellytune](https://github.com/areaewhy/jellytune) uses this to mirror each user's queue.

**Following the client's clock** (optional): `"position": <seconds into the start song>,
"playing": <bool>` on the POST, then `POST /playlist/<name>/sync {"start", "position", "playing",
"url"?}` (same token, in memory only) about every 10 s and on pause / resume / seek. Then:
- tuning in joins the song where the client is (the engine starts the track at that point),
- the engine on another song, or more than 10 s off, jumps back to the client,
- pause = silence at once, the fallback after 30 s; resume jumps back,
- no report for 30 s (tab closed, phone off) = the fallback now,
- `sync` answers 409 when `start`/`url` doesn't match the station's queue: send the playlist again.

A station that never got a `position` behaves as before.

### Broadcast stations (send audio from your computer)

`{"name": "radio-live", "broadcast": true}` (no tracks) makes a **broadcast** station: hidden
like a live station, it plays whatever a source client sends to `/live/<name>`, and silence
when nothing is connected. `/nowplaying` adds `on_air` and shows the title the client sends.

```sh
curl -X POST -H "Authorization: Bearer $(cat ~/.config/radio/token)" \
  -d '{"name":"radio-live","broadcast":true}' https://radio.example.com/playlist
```

**Send from a browser:** open `/broadcast/<name>`, enter the token, press **Go live**. Nothing to
install; it sends over a WebSocket, which passes through Cloudflare live.

| Source | Chrome / Edge | Firefox |
|---|---|---|
| **Screen / tab audio**: *Entire screen* + *Share system audio* = everything you hear (Windows, ChromeOS); a tab + *Share tab audio* = that tab | yes | no |
| **Input device**: audio interface, *Stereo Mix*, a virtual cable | yes | yes |

Only the sound is sent (the screen video is dropped at once). Keep the tab open; the page
reconnects by itself after a network drop. With *Entire screen*, notifications and calls go out
too, and listening to your own station on the same computer echoes it back out.
[getDisplayMedia](https://developer.mozilla.org/en-US/docs/Web/API/MediaDevices/getDisplayMedia),
[getUserMedia](https://developer.mozilla.org/en-US/docs/Web/API/MediaDevices/getUserMedia).

**Or an Icecast source client** ([BUTT](https://danielnoethen.de/butt/), Mixxx, ffmpeg): mount
`/live/<name>`, user `source`, **password = your POST token**. Not through the normal Cloudflare
hostname: Cloudflare holds an HTTP upload until it ends, so listeners hear silence. Either send on
the box itself (`127.0.0.1:8688`) or add a TCP route through the tunnel
([docs](https://developers.cloudflare.com/cloudflare-one/applications/non-http/cloudflared-authentication/arbitrary-tcp/)):
a public hostname `live.<yourdomain>` -> `TCP` `radio:8000` (or `localhost:8688`), then on the
sending computer `cloudflared access tcp --hostname live.<yourdomain> --url 127.0.0.1:8005` and
point the client at `127.0.0.1:8005`, no TLS.

A station's kind can't change: a POST with tracks to a broadcast name (or `broadcast` to a
playlist name) is refused. Rotating the token means re-entering it on the broadcast page / client.

Source-server load: a station **only fetches tracks while someone is listening**. Idle, it
finishes what it already downloaded and plays silence; the first listener starts it again
(about 2 s). Each played track is one HEAD + one GET to the source, never one per listener.

### Token

Changing stations (`POST /playlist`, `DELETE /playlist/<name>`) needs a token. The radio only
stores its **MD5** (`PLAYLIST_TOKEN_MD5`): `api` checks it for changes, `audio` for broadcast
source clients. The token itself stays with whoever pushes playlists (`playlist.py`, jellytune).
Recovering a 256-bit random token from its MD5 is not practical. No hash configured = changes
return 403.

The image has no hash built in: every host sets its own.

```sh
# 1. A random token: keep it; this is what playlist.py and jellytune send
mkdir -p ~/.config/radio
python3 -c "import secrets; print(secrets.token_urlsafe(32))" > ~/.config/radio/token

# 2. Its MD5: this is what the radio checks
tr -d '\r\n' < ~/.config/radio/token | md5sum | cut -d' ' -f1
```

```sh
# 3. In .env next to docker-compose.yml (gitignored); the compose passes it to api and audio
PLAYLIST_TOKEN_MD5=<the md5 from step 2>
```

Then `docker compose up -d`. `playlist.py push` reads `~/.config/radio/token` (or `RADIO_TOKEN`);
jellytune takes the token as `RADIO_TOKEN`. Windows (PowerShell) for step 2:
`[BitConverter]::ToString([Security.Cryptography.MD5]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes((Get-Content ~\.config\radio\token -Raw).Trim()))).Replace('-','').ToLower()`

To rotate: new token in step 1, new hash in step 3, `docker compose up -d`, and update
`RADIO_TOKEN` wherever jellytune runs.

## Security notes

- The `radio` port binds to `127.0.0.1` only: reachable from the server itself (and cloudflared),
  not the LAN or the internet. `BIND=0.0.0.0` in `.env` opens it up if you really need that.
- Track URLs must be `http://` or `https://` (no `file://`, no local paths).
- `LOCAL_POST_ONLY=true`: `POST /playlist` is refused (403) for any request that came through
  Cloudflare (it carries `CF-Connecting-IP` / `CF-Ray`, which outside callers cannot strip), so only
  things on the box or LAN (jellytune, ssh) can change stations. Pushes from elsewhere then go
  through ssh: `python playlist.py push http://127.0.0.1:8688 ...` on the server.
  A TCP hostname (broadcast stations) carries no `CF-*` headers, so it gets around
  `LOCAL_POST_ONLY`; if you use both, put a [Cloudflare Access](https://developers.cloudflare.com/cloudflare-one/policies/access/)
  policy on that hostname.
- Station names are `a-z 0-9 -`, colors `#RRGGBB`; pages insert text with `textContent`.
- All containers run as non-root users; only `api` writes, to its `/data` volume (uid 100:101).
- The engine's control port (8001) and the API's callback port (8081) are not routed by the proxy.
- **No listener cap.** Liquidsoap's built-in server cannot limit or kick listeners. Each listener
  costs 128 kbps of upload; if that matters, cap the server's upload with your router's QoS, or
  put Icecast (which has `<max-listeners>`) in front.

## Run locally

```sh
export PLAYLIST_TOKEN_MD5=$(tr -d '\r\n' < ~/.config/radio/token | md5sum | cut -d' ' -f1)
docker compose up -d --build                       # http://localhost/
python playlist.py push http://localhost acdc.json --name acdc
```

## Capacity

Measured 2026-12-01 with `dotnet run tools/loadtest.cs` (fake listeners that stream and poll
like the page) against the local docker stack, 5 stations, on a 20-thread PC:

| Listeners | Result |
|---|---|
| 1,000 | everyone in real time, polls ~2 ms median |
| 2,000 | no drops, but some listeners slip below real time (min ~10 KB/s of 16) |
| 3,000 | breaks: listeners stall, polls take ~1-2 s |

The limit is Liquidsoap sending to each listener (~150-200% CPU at 1,000-2,000); Caddy and the
API are not (same curve with Caddy bypassed; the API answers polls from a 1 s status cache).
Your upload is the other limit: each listener costs ~135 kbps. Past ~1,000-1,500 listeners,
put a relay in front (e.g. Icecast on a VPS pulling one copy of each station).

## Host port

The compose publishes the proxy on host port **80** (`"${BIND:-127.0.0.1}:80:8000"`). If your
tunnel or host cloudflared points somewhere else (e.g. `http://localhost:8688`), change the middle
number to match, e.g. `"${BIND:-127.0.0.1}:8688:8000"`. A mismatch shows as Cloudflare error 502.

Upgrading from the old single-container compose: replace `docker-compose.yml` in the same folder
(so the `radio-data` volume is reused; no data changes), keep your host port, then
`docker compose pull && docker compose up -d --remove-orphans`.

## Host at home with a Cloudflare Tunnel (recommended)

No open ports on your router, your home IP stays hidden, and HTTPS is handled by Cloudflare.
[Cloudflare Tunnel docs](https://developers.cloudflare.com/cloudflare-one/connections/connect-networks/get-started/create-remote-tunnel/)

1. Cloudflare dashboard > Zero Trust > Networks > Tunnels > **Create a tunnel** (Cloudflared).
   Copy the token into `.env` next to `docker-compose.yml`: `TUNNEL_TOKEN=...` (`.env` is gitignored).
2. In the tunnel, add a **public hostname**: `radio.<yourdomain>` -> service `HTTP` `radio:8000`.
3. On the server: `docker compose --profile tunnel pull && docker compose --profile tunnel up -d`.
4. From your machine: `python playlist.py push https://radio.<yourdomain> acdc.json --name acdc`.

Images: `ghcr.io/areaewhy/radio:proxy`, `:api`, `:audio` (amd64 + arm64), built by
`.github/workflows/image.yml` on pushes to `main` after the API tests pass. Only a part whose
folder changed is rebuilt, so `docker compose pull && docker compose up -d` restarts only what
actually changed (a manual run of the workflow rebuilds all three). (`:latest` is the
old single-container image and no longer updated.) Quick test without an account: `cloudflared tunnel --url http://localhost:80`
gives a random `trycloudflare.com` URL.

Caveat: Cloudflare's [CDN terms](https://www.cloudflare.com/service-specific-terms-application-services/)
restrict serving large non-HTML media on non-Enterprise plans; a small hobby stream is a gray area.

## Windows / IIS (no Docker)

IIS takes Caddy's place and hosts the API; Liquidsoap runs as a Windows service next to it
(it has its own HTTP server and audio clock, so it can't live inside IIS).

| Piece | Runs as | Listens |
|---|---|---|
| API | IIS site, [in-process](https://learn.microsoft.com/aspnet/core/host-and-deploy/iis/in-process-hosting) | the site's port (80/443) |
| Audio | Windows service ([WinSW](https://github.com/winsw/winsw) or NSSM) running `liquidsoap.exe radio.liq` | 8000 streams, 8001 control |

1. **Install**: IIS with WebSockets (`Enable-WindowsOptionalFeature -Online -FeatureName IIS-WebServerRole,IIS-WebSockets,IIS-ManagementConsole -All`),
   [URL Rewrite](https://www.iis.net/downloads/microsoft/url-rewrite),
   [ARR 3.0](https://www.iis.net/downloads/microsoft/application-request-routing),
   the [.NET 10 Hosting Bundle](https://learn.microsoft.com/aspnet/core/host-and-deploy/iis/hosting-bundle),
   [Liquidsoap 2.4 for Windows](https://github.com/savonet/liquidsoap/releases).
2. **ARR proxy on, no buffering** (or streams stall), long timeout:
   ```powershell
   & $env:windir\system32\inetsrv\appcmd.exe set config -section:system.webServer/proxy /enabled:true /preserveHostHeader:true /responseBufferLimit:0 /timeout:"24:00:00" /reverseRewriteHostInResponseHeaders:false /commit:apphost
   ```
3. **Publish** `dotnet publish api/Radio.Api -c Release -o C:\radio\site` and point the site at it.
   In the generated `web.config`, add the audio route and the settings:
   ```xml
   <system.webServer>
     <rewrite><rules>
       <rule name="audio" stopProcessing="true">
         <match url="^(stream|live)/(.*)" />
         <action type="Rewrite" url="http://127.0.0.1:8000/{R:1}/{R:2}" />
       </rule>
     </rules></rewrite>
     <urlCompression doDynamicCompression="false" />
     <aspNetCore ...>
       <environmentVariables>
         <environmentVariable name="ENGINE_LOOPBACK" value="true" />
         <environmentVariable name="DATA_DIR" value="C:\radio\data\stations" />
         <environmentVariable name="AUDIO_URL" value="http://127.0.0.1:8001" />
         <environmentVariable name="PLAYLIST_TOKEN_MD5" value="..." />
       </environmentVariables>
     </aspNetCore>
   </system.webServer>
   ```
   `ENGINE_LOOPBACK=true`: IIS gives the app one port, so the engine callbacks (`/internal/*`)
   answer callers on this machine instead of port 8081, except requests carrying Cloudflare
   headers (a cloudflared on the same box connects from loopback too). Anything else on the box
   that forwards internet traffic to IIS without those headers would count as local.
4. **App pool** (the API runs background loops and writes `.pos` / `.playing` files):
   Start Mode *AlwaysRunning*, site *Preload enabled*, Idle timeout *0*, regular recycling off,
   `disableOverlappedRecycle=true` (two copies would write the same files). The pool identity
   needs write access to `C:\radio\data`.
5. **Audio service**: `liquidsoap.exe C:\radio\audio\radio.liq` with `API_URL=http://127.0.0.1`
   (through IIS; add a `127.0.0.1` binding if the site is bound to a hostname),
   `PLAYLIST_TOKEN_MD5`, `BITRATE=128`, `PREFETCH=3`.
6. **Firewall**: no inbound allow rules for 8000/8001 (Liquidsoap listens on all interfaces).

Differences from Docker: no ghost-listener reset (it reads `/proc/net/tcp`), so a disconnect the
engine never reports keeps a listener counted until the engine restarts. Untested: Icecast
source clients (BUTT) send a `SOURCE` request, which IIS/ARR may refuse; the browser broadcast
page uses a WebSocket.
