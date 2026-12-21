# Band stations as mixes of the pool (draft)

## Problem
Band stations are playlists, each updated by hand from allfile.txt. Make them mixes of the hidden
`andymp3-all` pool so one pool refresh updates every station, and artist/album balance works on all of
them, keeping play counts, votes and auto-skips.

## Decisions (Maniac)
- Occasional repeats are OK (a mix avoids recent tracks only; no full no-repeat shuffle).
- Votes, plays and auto-skips are shared: they live on the pool, so a recording auto-skipped on
  `rush` is skipped everywhere it appears.

## Requirements
- Each band station keeps its name and color, and becomes `{"artists": [<folder>...], "balance_by": "album", "balance": B}`.
- Existing stats carry over: each station's `.stats.json` merged into the pool's, matched by normalized
  URL (MixState.Key) and rewritten to the pool's URL; the same recording on two stations is summed.
- Auto-skipped list on the player for a mix = the pool's auto-skipped recordings that the mix matches.
- `robot-dj` (hand-picked), live and broadcast stations stay as they are.

## Tasks
1. Mix track count: cache for every mix against the sources' size (today only visitor mixes).
2. `balance_by`: "artist" (default) | "album" (the key a balance groups by).
3. Recent window scales with the mix: max(200, 5% of candidates), so a big mix repeats less.
4. `POST /playlist/<to>/stats-from/<from>` (token): merge one station's stats into another by
   normalized URL (sum plays/skips/ups; keep the target's URL). Idempotency: refuse a second merge of the
   same from/to unless `?again=1` (else counts double).
5. `/autoskipped/<mix>`: the sources' auto-skips that the mix matches.
6. Convert script (playlist.py or tools/): per station: merge stats -> delete playlist -> create mix with
   same name/color. Trial: `rush` first, then the rest after Maniac listens.
7. Refresh flow: `andymp3.py` builds the whole pool; append only new tracks to `andymp3-all`.

## Open
- Balance value per station (album balance): 0.5 for all?
- Step 3: is the scaled window wanted, or keep 200?

## Risks
- A merge run twice doubles counts (task 4 guard).
- Per pick, a band mix scans the 246k pool (artist filter is a HashSet; ~tens of ms per song). Unmeasured.
