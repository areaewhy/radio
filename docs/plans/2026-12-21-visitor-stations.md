# Visitor stations (draft)

## Problem
Anyone can make a temporary, unlisted mix station from tracks we already host, tune in, and share
the link, without it becoming a way to spam the server.

## Requirements
- A visitor creates a **mix** (not a playlist) over the hidden `andymp3-all` pool.
- Filters offered: artists (pick from a list), year range. No tags (enrich coverage too thin).
- Unlisted (hidden flag); random name from a new generator in the API (adjective-noun-NN,
  e.g. `velvet-thunder-42`; retried on collision).
- Anyone can create (no token, no passphrase).
- UI: a builder page (artist picker + year range); the endpoint ships with it. The UI says nothing
  about the date-in-folder-name year limitation.
- Link works long enough to be shared: startup window 10 min to get a first listener, then deleted
  5 min after the last listener leaves.

## Anti-spam
- Visitors choose filters only, never URLs or regexes: the server builds the spec from the artist names.
- Max visitor stations alive at once: 20 (create refused when full).
- Per IP: 3 creates/hour (ASP.NET rate limiter).
- Per session: 1 alive at a time (the vote session id). This is for UX: it's easy to get around, and the IP limit is the real guard.

## Design notes
- Visitor mix filter = exact artist set + years, matched without regex (HashSet). User regex over 246k
  tracks per pick / per nowplaying poll is a CPU and ReDoS risk even with the 100 ms timeout.
- Track count for a visitor mix: computed once at create (and on pool change), not per poll.
- Station records a `visitor` flag + created-at + creator session/IP; a sweeper deletes on the timers above.
- Cold start: first tune-in to a fresh station must not 404 (seen once on the 246k station). Test it.

## Tasks
1. Name generator (API) + tests.
2. Visitor station model: visitor flag, created-at, creator session + IP; exact-artist/years filter; cached count.
3. POST /visitor (no token): validate artists against the pool, caps (20 alive, 3/IP/hour, 1/session), returns name + link.
4. Sweeper: delete after 10 min with no first listener, 5 min after last listener leaves.
5. Builder page: artist list (from the pool), year range, Create -> player page with a Share link.
6. Tests: caps, sweeper timers, cold-start tune-in on a fresh small station.

## Depends on
- Hidden stations + unique mix tracks (implemented, not yet committed/deployed).
- `andymp3-all` hidden pool on rdo.
