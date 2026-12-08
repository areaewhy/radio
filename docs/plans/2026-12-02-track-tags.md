# Track tags: canonical song/album tags at playlist build time, mix stations filter on them

Status: BUILT 2026-12-03, not committed / deployed. Mix `tags` = ANY (union); empty = no filter.
Verified: 96/96 tests (2 new tag tests proven red with matching disabled); tools/tag.cs tags
camel 741/1502 + genesis 1211/2286 (1 more than the regex: "The Fountain Of Salmacise"), rerun
identical; local API on the tagged files reports prog-70s = 1,952 tracks.
Remaining: commit + push (CI image), redeploy api on the server, re-push camel + genesis
(tagged) and prog-70s (tags spec) to prod. Generator script removed: logic lives in tools/tag.cs,
lists in tags/*.json.

## Problem
Song-based mixes (e.g. "Camel + Genesis songs from pre-1979 studio albums, any show") need a
title regex today. For prog-70s that regex is ~5.3 KB, generated from per-band song lists plus
~35 bootleg misspellings, unreadable, and costs ~7.7 ms per full scan of 3,788 titles (Verified,
Release, interpreted as the server builds it). The alias work is done once per band; tag the
tracks with it up front when building the playlist, so every later mix reuses it.

## Requirements
1. Each track may carry `tags` (string list), e.g. `song:firth-of-fifth`, `album:selling-england`,
   `album-year:1973`.
2. Tagging is a build step: scrape -> tag -> push. A re-scrape cannot lose tags because the tag
   step always reruns before a push.
3. Tag tool reports untagged titles (to grow the alias lists).
4. Mix spec gains `"tags": [...]`: a track matches if it has ANY listed tag (union). Combines
   (AND) with stations / years / artist / album / title as today.
5. Tracks without tags and mixes without `tags` behave exactly as today.

## Constraints
- A push replaces the whole playlist (POST /playlist), so tags live in the local `<band>.json`.
- Per band, the song + alias list is still hand work; tags don't remove it, they make it reusable.
- Plays / votes still count on the source station (no change).

## Design
- **Rules file per band** `tags/<band>.json`:
  `[{"album": "Foxtrot", "year": 1972, "songs": {"Watcher of the Skies": ["Wathcer Of The Skies", "Watcher in the skies"], ...}}, ...]`
  Matching: case-insensitive, optional leading track number / "The" / "A", separators
  `[\s\-_.,]`, apostrophe optional, "and" = "&", no word char after the title, titles
  containing "story" skipped (spoken intros). Logic = the generator script, see Assets.
- **`tools/tag.cs`** (.NET 10 file-based): `dotnet run tools/tag.cs -- genesis.json tags/genesis.json`
  writes `tags` onto matching tracks in place, prints untagged titles by frequency.
- **Server** (api):
  - `Track` gets optional `Tags` (persisted with the station).
  - `MixSpec` gets `Tags`; `ParseMix` validates (array of non-empty strings).
  - `MixState.Matches`: `Tags` set -> track must share at least one tag (HashSet lookup).
- **prog-70s** becomes `{"stations": ["camel","genesis"], "tags": ["album:camel", "album:mirage", ..., "album:and-then-there-were-three"]}` (~16 album tags).

## Tasks
1. Rules files `tags/camel.json`, `tags/genesis.json` from the lists + aliases in the asset script.
2. `tools/tag.cs`; tag `camel.json`, `genesis.json`; expect 741 + 1,210 = 1,951 tagged (the
   regex's counts) -- differences are the check.
3. API: Track.Tags, MixSpec.Tags, ParseMix validation, Matches.
4. Tests: tags survive save + reload; mix tag union; bad `tags` rejected; tags AND regex filters.
5. README: track `tags`, mix `tags`, tag tool.
6. Re-push camel + genesis (tags), re-push prog-70s with tags; confirm 1,951 tracks on prod.

## Open decisions
- Mix `tags` = ANY (proposed). ALL (e.g. `album:foxtrot` + `soundboard`) could be a second field later.
- Tag ranges (`album-year<=1978`) skipped for now; revisit if album lists get long.
- Commit/push OK still owed (covers this + the items below).

## State when paused (2026-12-02)
- prog-70s LIVE on prod as a title-regex mix (camel + genesis, 1,951 tracks); spec in
  `prog-70s.json` (uncommitted).
- `api/Radio.Api/wwwroot/js/app.js`: "Mix stations" section on the home page (uncommitted, not
  deployed; 88/88 tests pass, syntax checked, not seen in a browser).
- Also open: cache mix match count (MixMatchCount runs per /stations + /nowplaying request under
  the store lock); rename "All stations"?

## Assets
- `docs/plans/2026-12-02-track-tags-titles.cs`: the generator script (song lists per album,
  alias patterns, regex builder, hit/miss report). Run:
  `dotnet run docs/plans/2026-12-02-track-tags-titles.cs -- <repo-root> <out-rx.txt>`
- Album sources: https://en.wikipedia.org/wiki/Genesis_discography ,
  https://en.wikipedia.org/wiki/Camel_discography
