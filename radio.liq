# Radio: any number of named stations, each playing its playlist in order on
# its own live timeline. One HTTP port serves streams, pages and the POST API.
# Docs: https://www.liquidsoap.info/doc-2.4.6/

settings.log.stdout := true
settings.log.file := false

port = int_of_string(environment.get(default="8000", "PORT"))
bitrate = int_of_string(environment.get(default="128", "BITRATE"))
prefetch = int_of_string(environment.get(default="3", "PREFETCH"))# MD5 of the POST token, baked in at build time from a GitHub secret.
# Empty = POST /playlist disabled.
token_md5 = string.case(lower=true,
  string.trim(environment.get(default="", "PLAYLIST_TOKEN_MD5")))
# true: refuse POST /playlist for anything that came through Cloudflare (the public
# URL); only callers on the box / LAN (jellytune, ssh) can change stations.
local_post_only = environment.get(default="false", "LOCAL_POST_ONLY") == "true"
# Jellytune streams are extension-less Opus/WebM or M4A: tell the downloader.
settings.http.mime.extnames := list.append(
  [("audio/webm", "webm"), ("audio/mp4", "m4a")], settings.http.mime.extnames())
www_dir = "/radio/www"
stations_dir = "/data/stations"   # <name>.json (playlist) + <name>.pos

if not file.exists(stations_dir) then
  try file.mkdir(stations_dir) catch _ do () end
end
if not file.exists(stations_dir) then
  print("FATAL: cannot create #{stations_dir}. /data must be writable by uid 100 " ^
        "(the container's liquidsoap user). Use a named volume (radio-data:/data) " ^
        "or, for a host folder: sudo chown -R 100:101 <folder>")
  exit(1)
end

# Used when a POST gives no color. Bright enough to read on black.
palette = ["#8AFB17", "#FF5E5B", "#00CECB", "#FFD23F", "#C77DFF", "#FF8C42",
           "#3DDC97", "#4EA8DE", "#F15BB5", "#FEE440", "#00F5D4", "#FF70A6"]
def random_color() =
  list.nth(palette, random.int(min=0, max=list.length(palette)))
end

# --- parsing --------------------------------------------------------------
def parse_tracks(s) =
  let json.parse (t :
    [{url: string, title: string?, artist: string?, album: string?}]) = s
  t
end

# {name, color?, tracks, live?, start?, fallback?, broadcast?}; a bare array means the
# station "main". live: hidden from /stations, `start` is the track playing now, and when
# the queue runs out (or is empty) the station loops `fallback`. fallback absent = keep
# the old one. broadcast: no tracks; plays what a source client sends to /live/<name>.
def parse_post(s) =
  try
    let json.parse (p : {name: string, color: string?, live: bool?, start: int?,
      broadcast: bool?,
      tracks: [{url: string, title: string?, artist: string?, album: string?}]?,
      fallback: [{url: string, title: string?, artist: string?, album: string?}]?}) = s
    (string.case(lower=true, string.trim(p.name)), p.color ?? "", p.tracks ?? [],
     p.live ?? false, p.start ?? 0, p.fallback, p.broadcast ?? false)
  catch _ do
    ("main", "", parse_tracks(s), false, 0, null, false)
  end
end

def valid_name(n) = r/^[a-z0-9][a-z0-9-]{0,39}$/.test(n) end
def valid_color(c) = r/^#[0-9a-fA-F]{6}$/.test(c) end
def token_ok(given) = token_md5 != "" and given != "" and string.digest(given) == token_md5 end

# --- stations -------------------------------------------------------------
stations = ref([])

def read_int(f) =
  if file.exists(f) then
    int_of_string(default=0, string.trim(file.contents(f)))
  else 0 end
end

def make_station(name, color, initial, live, initial_fallback) =
  tracks = ref(initial)
  fallback = ref(initial_fallback)
  fpos = ref(0)
  color = ref(color)
  pos_file = "#{stations_dir}/#{name}.pos"
  pos = ref(read_int(pos_file))
  listeners = ref(0)
  now = ref([])
  votes = ref([])   # session ids voting to skip the current song; reset per song

  def set_pos(p) =
    pos := p
    file.write(data=string(p), pos_file)
  end

  def track_request(t) =
    meta = [("title", t.title ?? ""), ("artist", t.artist ?? ""), ("album", t.album ?? "")]
    meta = list.filter(fun (kv) -> snd(kv) != "", meta)
    meta = list.add(("radio_url", t.url), meta)   # identifies the playing track
    ann = string.concat(separator=",",
      list.map(fun (kv) -> "#{fst(kv)}=\"#{string.escape(snd(kv))}\"", meta))
    request.create("annotate:#{ann}:#{t.url}")
  end

  # Position counts tracks queued, so a restart skips the few prefetched tracks.
  # A live station plays its queue once, then loops its fallback (if any).
  def next() =
    n = list.length(tracks())
    if live and pos() >= n then
      m = list.length(fallback())
      if m == 0 then null else
        t = list.nth(fallback(), fpos() mod m)
        fpos := fpos() + 1
        track_request(t)
      end
    elsif n == 0 then null
    else
      t = list.nth(tracks(), pos() mod n)
      set_pos(if live then pos() + 1 else (pos() + 1) mod n end)
      track_request(t)
    end
  end

  # Only fetch new tracks while someone is listening: an idle station finishes
  # what it already downloaded, then plays silence. Keeps source-site load low.
  queue = request.dynamic(prefetch=prefetch, retry_delay=1.,
    available={listeners() > 0}, next)
  src = mksafe(queue)
  prev = ref([])
  src.on_metadata(synchronous=false, fun (m) -> begin
    cur = now()
    if m["radio_url"] != cur["radio_url"] then
      prev := cur
      votes := []
    end
    now := m
  end)

  # The song after this one, for listeners to peek at: the first downloaded-ahead
  # request, else the next one the queue/fallback would hand out.
  def peek_next() =
    q = queue.queue()
    if list.length(q) > 0 then request.metadata(list.hd(q))
    else
      n = list.length(tracks())
      m = list.length(fallback())
      t =
        if live and pos() >= n then (if m > 0 then [list.nth(fallback(), fpos() mod m)] else [] end)
        elsif n > 0 then [list.nth(tracks(), pos() mod n)]
        else [] end
      if list.length(t) == 0 then [] else
        x = list.hd(t)
        [("title", x.title ?? ""), ("artist", x.artist ?? "")]
      end
    end
  end
  out = output.harbor(
    %ffmpeg(format="mp3", %audio(codec="libmp3lame", b="#{bitrate}k")),
    port=port, mount="stream/#{name}", format="audio/mpeg", src)
  out.on_connect(synchronous=false, fun (_) -> listeners := listeners() + 1)
  out.on_disconnect(synchronous=false,
    fun (_) -> listeners := if listeners() > 0 then listeners() - 1 else 0 end)

  def replace(t, start, fb) =
    tracks := t
    if null.defined(fb) then
      fallback := null.get(fb)
      fpos := 0
    end
    queue.set_queue([])   # drop prefetched tracks
    if not live then
      set_pos(0)          # current song finishes, then the new list from the top
    elsif list.length(t) == 0 then
      set_pos(0)          # nothing live (or streaming switched off): fallback, now
      queue.skip()
    else
      start = if start < 0 or start >= list.length(t) then 0 else start end
      m = now()
      same = m["radio_url"] == list.nth(t, start).url
      playing = queue.is_ready() and same
      if playing then
        set_pos(start + 1)  # same song still on: just carry on with the new queue
      else
        set_pos(start)
        queue.skip()        # jump to the song being played now
      end
    end
  end
  # Consensus skip: more than half of the current listeners (at least 1 vote).
  # Live stations mirror jellytune, so their songs can't be voted off.
  def needed() = listeners() / 2 + 1 end
  def vote_skip(sid, tid) =
    m = now()
    if live then "unsupported"
    elsif not queue.is_ready() or m["radio_url"] == "" then "idle"
    elsif string.digest(m["radio_url"]) != tid then "changed"
    else
      if not list.mem(sid, votes()) then votes := list.add(sid, votes()) end
      if list.length(votes()) >= needed() then
        log.important("Station #{name}: skipped #{m['title']} (#{list.length(votes())} votes)")
        votes := []
        queue.skip()
        "skipped"
      else "counted" end
    end
  end
  log.important("Station #{name}: #{list.length(initial)} tracks#{if live then ' (live)' else '' end}")
  {name=name, color=color, tracks=tracks, listeners=listeners, now=now,
   replace=replace, live=live, fallback=fallback, broadcast=false, on_air={false},
   elapsed=queue.elapsed, duration=queue.duration, playing=queue.is_ready,
   prev=prev, peek_next=peek_next,
   votes=votes, needed=needed, vote_skip=vote_skip}
end

# A broadcast station: plays what a source client (BUTT, ffmpeg, ...) sends to
# /live/<name> with the POST token as its password; silence when nobody is sending.
# Always hidden. Same record shape as make_station, so it shares the HTTP code.
def make_broadcast(name, color, tracks, fallback) =
  color = ref(color)
  listeners = ref(0)
  now = ref([])
  prev = ref([])
  on_air = ref(false)
  # buffer: seconds held before playing; less = lower delay, more = rides out hiccups.
  live = input.harbor(port=port, "live/#{name}", buffer=4., max=10.,
    auth=fun (l) -> begin
      ok = token_ok(l.password)
      if not ok then log.important("Broadcast #{name}: refused #{l.address}") end
      ok
    end)
  live.on_connect(synchronous=false, fun (_) -> begin
    log.important("Broadcast #{name}: on air")
    on_air := true
  end)
  live.on_disconnect(synchronous=false, fun () -> begin
    log.important("Broadcast #{name}: off air")
    on_air := false
    now := []
  end)
  live.on_metadata(synchronous=false, fun (m) -> begin
    cur = now()
    if m["title"] != cur["title"] then prev := cur end
    now := m
  end)
  src = mksafe(live)
  out = output.harbor(
    %ffmpeg(format="mp3", %audio(codec="libmp3lame", b="#{bitrate}k")),
    port=port, mount="stream/#{name}", format="audio/mpeg", src)
  out.on_connect(synchronous=false, fun (_) -> listeners := listeners() + 1)
  out.on_disconnect(synchronous=false,
    fun (_) -> listeners := if listeners() > 0 then listeners() - 1 else 0 end)
  log.important("Station #{name}: broadcast")
  {name=name, color=color, tracks=tracks, listeners=listeners, now=now,
   replace=fun (_, _, _) -> (), live=true, fallback=fallback, broadcast=true,
   on_air=on_air,
   elapsed={-1.}, duration={-1.}, playing={false},
   prev=prev, peek_next={[]},
   votes=ref([]), needed={1}, vote_skip=fun (_, _) -> "unsupported"}
end

# [] or [station]
def find(name) =
  list.map(snd, list.filter(fun (kv) -> fst(kv) == name, stations()))
end

def save(name, color, tracks, live, fallback, broadcast) =
  file.write(data=json.stringify({name=name, color=color, tracks=tracks, live=live,
    fallback=fallback, broadcast=broadcast}), "#{stations_dir}/#{name}.json")
end

# Load saved stations.
list.iter(fun (f) -> begin
    if string.contains(suffix=".json", f) then
      try
        let (name, color, t, live, _, fb, bc) = parse_post(file.contents("#{stations_dir}/#{f}"))
        color = if valid_color(color) then color else random_color() end
        s = if bc then make_broadcast(name, color, ref(t), ref(fb ?? []))
            else make_station(name, color, t, live, fb ?? []) end
        stations := list.add((name, s), stations())
      catch err do
        log.severe("Skipping #{f}: #{err.message}")
      end
    end
  end,
  file.ls(sorted=true, stations_dir))

# --- HTTP -----------------------------------------------------------------
def send_json(res, code, v) =
  res.status_code(code)
  res.content_type("application/json")
  res.header("Cache-Control", "no-store")
  res.data(v)
end
def message(res, code, msg) = send_json(res, code, json.stringify({message = msg})) end

def info(s) =
  m = s.now()
  p = s.prev()
  nx = s.peek_next()
  # Read-only peek: listeners can see the previous and next song, not skip.
  before = {title = p["title"], artist = p["artist"]}
  after = {title = nx["title"], artist = nx["artist"]}
  # Seconds into / length of the current song; -1 when nothing is playing.
  el = if s.playing() then s.elapsed() else -1. end
  du = if s.playing() then s.duration() else -1. end
  {name = s.name, color = s.color(), tracks = list.length(s.tracks()),
   listeners = s.listeners(), title = m["title"], artist = m["artist"],
   album = m["album"], hidden = s.live, elapsed = el, duration = du,
   broadcast = s.broadcast, on_air = s.on_air(),
   # Opaque id of the playing song (a skip vote names it, so a late vote can't hit
   # the next song); a hash because a live station's URLs may carry credentials.
   track = if (m["radio_url"] ?? "") == "" then "" else string.digest(m["radio_url"]) end,
   can_skip = not s.live and not s.broadcast,
   votes = list.length(s.votes()), needed = s.needed(),
   previous = before, upcoming = after}
end

# Live stations are secret: only reachable by their (unguessable) name.
harbor.http.register(port=port, method="GET", "/stations", fun (_, res) ->
  send_json(res, 200, json.stringify(
    list.sort(fun (a, b) -> if a.name < b.name then -1 else 1 end,
      list.map(fun (kv) -> info(snd(kv)),
        list.filter(fun (kv) -> not snd(kv).live, stations()))))))

harbor.http.register(port=port, method="GET", "/nowplaying/:name", fun (req, res) -> begin
  s = find(list.assoc(default="", "name", req.query))
  if list.length(s) > 0 then send_json(res, 200, json.stringify(info(list.hd(s))))
  else message(res, 404, "no such station") end
end)

# POST /skip/<name>  {"session": "<random id per browser session>", "track": "<info.track>"}
# One vote per session; no token: anyone can vote, by design.
harbor.http.register(port=port, method="POST", "/skip/:name", fun (req, res) -> begin
  s = find(list.assoc(default="", "name", req.query))
  if list.length(s) == 0 then message(res, 404, "no such station") else
    s = list.hd(s)
    try
      let json.parse (v : {session: string, track: string}) = req.body()
      if not r/^[A-Za-z0-9-]{8,64}$/.test(v.session) then
        error.raise(error.invalid, "session must be 8-64 of A-Z a-z 0-9 -")
      end
      r = s.vote_skip(v.session, v.track)
      code = if r == "skipped" or r == "counted" then 200 elsif r == "changed" then 409 else 400 end
      send_json(res, code, json.stringify(
        {result = r, votes = list.length(s.votes()), needed = s.needed()}))
    catch err do
      message(res, 400, "bad vote: #{err.message}")
    end
  end
end)

harbor.http.register(port=port, method="GET", "/", fun (_, res) ->
  res.html(file.contents("#{www_dir}/index.html")))
harbor.http.register(port=port, method="GET", "/listen/:name", fun (_, res) ->
  res.html(file.contents("#{www_dir}/player.html")))
# Sender page for a broadcast station; the token is entered in the page, not here.
harbor.http.register(port=port, method="GET", "/broadcast/:name", fun (_, res) ->
  res.html(file.contents("#{www_dir}/broadcast.html")))

# POST /playlist  Authorization: Bearer <token>
# Body: {"name": "acdc", "color": "#8AFB17" (optional), "tracks": [...]}
# Same name overwrites. A bare array means the station "main".
# Live (jellytune): add "live": true, "start": <index of the song playing now>.
# Broadcast: {"name": ..., "broadcast": true}, no tracks; then stream to /live/<name>.
def set_playlist(req, res) =
  headers = list.map(fun (h) -> (string.case(lower=true, fst(h)), snd(h)), req.headers)
  auth = list.assoc(default="", "authorization", headers)
  given = string.trim(string.residual(prefix="Bearer ", auth) ?? "")
  # Cloudflare adds these to every request it forwards (tunnel or proxy), and an
  # outside caller cannot remove them: their presence means "came from the internet".
  cf = list.filter(fun (h) -> fst(h) == "cf-connecting-ip" or fst(h) == "cf-ray", headers)
  via_cloudflare = list.length(cf) > 0
  if local_post_only and via_cloudflare then
    message(res, 403, "updates are only accepted from the local network")
  elsif token_md5 == "" then
    message(res, 403, "updates disabled (no token configured)")
  elsif not token_ok(given) then
    message(res, 401, "bad token")
  else
    try
      let (name, color, t, live, start, fb, bc) = parse_post(req.body())
      if not valid_name(name) then
        error.raise(error.invalid, "name must be 1-40 of a-z, 0-9, - (got \"#{name}\")")
      end
      if color != "" and not valid_color(color) then
        error.raise(error.invalid, "color must be #RRGGBB (got \"#{color}\")")
      end
      # A live station may be emptied (it then plays its fallback); a playlist may not.
      if list.length(t) == 0 and not live and not bc then error.raise(error.invalid, "no tracks") end
      if bc and list.length(t) > 0 then error.raise(error.invalid, "a broadcast station has no tracks") end
      # Only web URLs: no file://, no other protocols or local paths.
      bad = list.filter(fun (x) -> not r/^https?:\/\/[^\s]+$/i.test(x.url),
        list.append(t, fb ?? []))
      if list.length(bad) > 0 then
        error.raise(error.invalid,
          "#{list.length(bad)} track url(s) not http(s), e.g. \"#{list.hd(bad).url}\"")
      end
      s = find(name)
      if list.length(s) > 0 then
        s = list.hd(s)
        if bc != s.broadcast then
          kind = if s.broadcast then "a broadcast" else "not a broadcast" end
          error.raise(error.invalid, "#{name} is #{kind} station")
        end
        if color != "" then s.color := color end
        s.replace(t, start, fb)
        save(name, s.color(), s.tracks(), s.live, s.fallback(), s.broadcast)
        message(res, 200, if bc then "#{name}: broadcast, #{s.color()}" else
          "#{name}: replaced, #{list.length(t)} tracks, #{s.color()}" ^
          (if s.live then ", #{list.length(s.fallback())} fallback"
           else "; starts after the current song" end) end)
      else
        c = if color != "" then color else random_color() end
        s = if bc then make_broadcast(name, c, ref(t), ref(fb ?? []))
            else make_station(name, c, t, live, fb ?? []) end
        if live and not bc then s.replace(t, start, null) end
        stations := list.add((name, s), stations())
        save(name, c, t, s.live, s.fallback(), bc)
        message(res, 201, if bc then "#{name}: created, broadcast at /live/#{name}, #{c}"
          else "#{name}: created, #{list.length(t)} tracks, #{c}" end)
      end
    catch err do
      message(res, 400, "bad playlist: #{err.message}")
    end
  end
end
harbor.http.register(port=port, method="POST", "/playlist", set_playlist)

# Keeps the process alive (and the HTTP API up) when no station exists yet.
output.dummy(blank())
