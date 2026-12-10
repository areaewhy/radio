# Radio audio engine: decodes, encodes and clocks every station, and serves the
# streams (/stream/<name>) and broadcast ingest (/live/<name>) on PORT.
# Everything else (pages, playlists, votes, stats) is the .NET API, which drives
# this process through the internal port. Docs: https://www.liquidsoap.info/doc-2.4.6/

settings.log.stdout := true
settings.log.file := false

port = int_of_string(environment.get(default="8000", "PORT"))
# Internal control port: only the API calls it. Never route it from the proxy.
control_port = int_of_string(environment.get(default="8001", "CONTROL_PORT"))
api = environment.get(default="http://api:8081", "API_URL")
bitrate = int_of_string(environment.get(default="128", "BITRATE"))
prefetch = int_of_string(environment.get(default="3", "PREFETCH"))
# Bytes sent at once to a new listener (Liquidsoap default 65534). Chrome only starts
# playing after ~128 KB, so the default left ~4 s of "Connecting" on every tune in;
# 160 KB (~10 s at 128k) starts it at once, but starts ~10 s behind live and with the
# 15 s 'behind live' check in engine.js, slow machines loop reconnects. Back to the default.
burst = int_of_string(environment.get(default="65534", "BURST"))
# Seconds a playlist station keeps running after its last listener leaves (a page
# reload or reconnect finds it still up). After that it is shut down: no clock, no
# decode, no encode, no downloads, until someone tunes in again.
idle_grace = float_of_string(environment.get(default="60", "IDLE_GRACE"))
# MD5 of the token: a broadcast source client sends the token as its password.
token_md5 = string.case(lower=true,
  string.trim(environment.get(default="", "PLAYLIST_TOKEN_MD5")))
def token_ok(given) = token_md5 != "" and given != "" and string.digest(given) == token_md5 end
# Jellytune streams are extension-less Opus/WebM or M4A: tell the downloader.
settings.http.mime.extnames := list.append(
  [("audio/webm", "webm"), ("audio/mp4", "m4a")], settings.http.mime.extnames())

stations = ref([])

def track_request(t, gen) =
  # cue_in (live stations): seconds to start into the track, so a listener joins the
  # client's song where the client is. request.create applies liq_cue_in.
  meta = [("title", t.title ?? ""), ("artist", t.artist ?? ""), ("album", t.album ?? ""),
          ("liq_cue_in", t.cue_in ?? "")]
  meta = list.filter(fun (kv) -> snd(kv) != "", meta)
  meta = list.add(("radio_url", t.url), meta)   # identifies the playing track
  # Flush number when fetched: a request still downloading at a flush is queued after
  # it, so make_station skips any track from an earlier flush when it starts.
  meta = list.add(("radio_gen", gen), meta)
  ann = string.concat(separator=",",
    list.map(fun (kv) -> "#{fst(kv)}=\"#{string.escape(snd(kv))}\"", meta))
  request.create("annotate:#{ann}:#{t.url}")
end

# The API decides what plays next. 204 / error = nothing now (retried shortly);
# what is already queued keeps playing, so an API restart is not heard.
def next_from_api(name, gen) =
  try
    r = http.get(timeout=5., "#{api}/internal/next/#{name}")
    if r.status_code == 200 then
      let json.parse (t : {url: string, title: string?, artist: string?, album: string?, cue_in: string?}) = r
      track_request(t, "#{gen()}")
    else null end
  catch err do
    log.important("Station #{name}: next track unavailable (#{err.message})")
    null
  end
end

def report_started(name, track_url, listeners) =
  try
    ignore(http.post(timeout=3., headers=[("Content-Type", "application/json")],
      data=json.stringify({url=track_url, listeners=listeners}),
      "#{api}/internal/started/#{name}"))
  catch err do
    log.important("Station #{name}: could not report track start (#{err.message})")
  end
end

# Listeners ask for /stream/<name>, which wakes the station and redirects here
# (see the /stream/:name handler below): the mount only exists while it is awake.
def make_output(name, src, listeners, idle_since) =
  out = output.harbor(
    %ffmpeg(format="mp3", %audio(codec="libmp3lame", b="#{bitrate}k")),
    port=port, mount="stream/#{name}/on", format="audio/mpeg", burst=burst, src)
  # Logged to find which disconnects go unreported (grep "listener").
  out.on_connect(synchronous=false, fun (_) -> begin
    listeners := listeners() + 1
    log.important("Station #{name}: listener connected (#{listeners()})")
  end)
  out.on_disconnect(synchronous=false, fun (_) -> begin
    listeners := if listeners() > 0 then listeners() - 1 else 0 end
    if listeners() == 0 then idle_since := time() end
    log.important("Station #{name}: listener disconnected (#{listeners()})")
  end)
  out
end

# Even loudness between tracks (playlist and mix stations; broadcasts are left
# alone): each downloaded track is measured once (integrated LUFS) and played at
# a fixed gain toward settings.lufs.track_gain_target (-16 LUFS), so nothing
# pumps within a song. Boost is capped at max_boost dB so a crowd/tuning intro
# isn't blown up to song level. The limiter only catches peaks that a boosted
# track pushes over -1 dBFS; auto-level is off so it never changes the volume.
# Same as enable_lufs_track_gain_metadata() plus the cap.
max_boost = 6.
gain_tag = settings.normalize_track_gain_metadata()
decoder.metadata.add(reentrant=true, "lufs_track_gain", fun (~metadata, fname) -> begin
  if list.assoc.mem(gain_tag, metadata) then [] else
    measured = file.lufs(ratio=settings.lufs.decoding_ratio(), fname)
    if measured == null then [] else
      gain = settings.lufs.track_gain_target() - null.get(measured)
      [(gain_tag, "#{if gain > max_boost then max_boost else gain end} dB")]
    end
  end
end)
# Native peak limiter (compressor at 20:1, -1 dB), not ffmpeg's alimiter: a filter
# graph leaves ~15 threads behind every time a station sleeps, and copies every
# frame out to ffmpeg and back.
def level(s) =
  s = normalize_track_gain(s)
  a = track.audio.compress(threshold=-1., ratio=20., knee=0., attack=5.,
    release=50., source.tracks(s).audio)
  source({audio=a, metadata=track.metadata(a), track_marks=track.track_marks(a)})
end

# Calls the function a ref holds.
def call(r) =
  f = r()
  f()
end

# A playlist station only runs while someone listens: wake() builds its chain on
# the first tune in, sleep_if_idle() shuts it down idle_grace seconds after the
# last listener leaves. Asleep it costs nothing (26 always-on stations kept every
# clock behind real time: each one's frame work shares one core).
def make_station(name) =
  listeners = ref(0)
  now = ref([])
  prev = ref([])
  gen = ref(0)   # bumped by every flush
  idle_since = ref(time())
  awake = ref(false)
  # The running chain's controls; no-ops while asleep.
  shut = ref({()})
  q_skip = ref({()})
  q_clear = ref({()})
  q_peek = ref({[]})
  q_ready = ref({false})
  q_elapsed = ref({-1.})
  q_duration = ref({-1.})
  def wake() =
    if not awake() then
      awake := true
      idle_since := time()
      # Only fetch new tracks while someone is listening: in the grace period an
      # idle station finishes what it already downloaded, then plays silence.
      queue = request.dynamic(prefetch=prefetch, retry_delay=1.,
        available={listeners() > 0}, {next_from_api(name, gen)})
      src = mksafe(level(mksafe(queue)))
      src.on_metadata(synchronous=false, fun (m) -> begin
        if m["radio_gen"] != "#{gen()}" then
          # Fetched before the last flush (it was still downloading): not wanted any more.
          log.important("Station #{name}: skipping a track fetched before the last flush")
          queue.skip()
        else
          cur = now()
          if m["radio_url"] != cur["radio_url"] then
            prev := cur
            report_started(name, m["radio_url"], listeners())
          end
          now := m
        end
      end)
      out = make_output(name, src, listeners, idle_since)
      out.start()   # registers the mount now, before the redirect is followed
      shut := {out.shutdown()}
      q_skip := {queue.skip()}
      q_clear := {queue.set_queue([])}
      q_peek := fun () -> begin
        q = queue.queue()
        if list.length(q) > 0 then
          m = request.metadata(list.hd(q))
          [{title=m["title"], artist=m["artist"]}]
        else [] end
      end
      q_ready := queue.is_ready
      q_elapsed := queue.elapsed
      q_duration := queue.duration
      log.important("Station #{name}: awake")
    end
  end
  def sleep() =
    if awake() then
      awake := false
      call(shut)
      shut := {()}
      q_skip := {()}
      q_clear := {()}
      q_peek := {[]}
      q_ready := {false}
      q_elapsed := {-1.}
      q_duration := {-1.}
      listeners := 0
      log.important("Station #{name}: asleep")
    end
  end
  def sleep_if_idle() =
    if awake() and listeners() == 0 and time() - idle_since() >= idle_grace then sleep() end
  end
  def flush(skip) =
    gen := gen() + 1      # tracks still downloading now are dropped when they start
    call(q_clear)         # drop prefetched tracks
    if skip then call(q_skip) end
  end
  log.important("Station #{name}: up (asleep until someone tunes in)")
  {name=name, broadcast=false, listeners=listeners, now=now, prev=prev,
   playing={call(q_ready)}, elapsed={call(q_elapsed)}, duration={call(q_duration)},
   on_air={false}, peek={call(q_peek)}, flush=flush, skip={call(q_skip)},
   wake=wake, sleep_if_idle=sleep_if_idle,
   stop=sleep, reset={listeners := 0}}
end

# Plays what a source client (BUTT, ffmpeg, the broadcast page) sends to
# /live/<name> with the token as its password; silence when nobody is sending.
def make_broadcast(name) =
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
  # Always on: a source client can go on air at any time.
  out = make_output(name, mksafe(live), listeners, ref(0.))
  log.important("Station #{name}: broadcast")
  {name=name, broadcast=true, listeners=listeners, now=now, prev=prev,
   playing={false}, elapsed={-1.}, duration={-1.},
   on_air={on_air()}, peek={[]}, flush=fun (_) -> (), skip={()},
   wake={()}, sleep_if_idle={()},
   stop={out.shutdown()}, reset={listeners := 0}}
end

# [] or [station]
def find(name) =
  list.map(snd, list.filter(fun (kv) -> fst(kv) == name, stations()))
end

# --- internal control API (CONTROL_PORT) ----------------------------------
def send_json(res, code, v) =
  res.status_code(code)
  res.content_type("application/json")
  res.data(v)
end
def message(res, code, msg) = send_json(res, code, json.stringify({message = msg})) end
def valid_name(n) = r/^[a-z0-9][a-z0-9-]{0,39}$/.test(n) end

def status(s) =
  m = s.now()
  p = s.prev()
  {name=s.name, broadcast=s.broadcast, listeners=s.listeners(), playing=s.playing(),
   elapsed=if s.playing() then s.elapsed() else -1. end,
   duration=if s.playing() then s.duration() else -1. end,
   on_air=s.on_air(),
   now={url=m["radio_url"], title=m["title"], artist=m["artist"], album=m["album"]},
   previous={title=p["title"], artist=p["artist"]},
   next=s.peek()}
end

harbor.http.register(port=control_port, method="GET", "/internal/status", fun (_, res) ->
  send_json(res, 200, json.stringify(list.map(fun (kv) -> status(snd(kv)), stations()))))

# PUT /internal/stations/<name>  {"broadcast": bool}  creates it (idempotent).
harbor.http.register(port=control_port, method="PUT", "/internal/stations/:name",
  fun (req, res) -> begin
    name = list.assoc(default="", "name", req.query)
    try
      let json.parse (b : {broadcast: bool}) = req.body()
      s = find(name)
      if not valid_name(name) then message(res, 400, "bad name")
      elsif list.length(s) > 0 then
        if list.hd(s).broadcast == b.broadcast then message(res, 200, "#{name}: exists")
        else message(res, 409, "#{name}: exists as the other kind") end
      else
        s = if b.broadcast then make_broadcast(name) else make_station(name) end
        stations := list.add((name, s), stations())
        message(res, 201, "#{name}: created")
      end
    catch err do
      message(res, 400, "bad request: #{err.message}")
    end
  end)

harbor.http.register(port=control_port, method="DELETE", "/internal/stations/:name",
  fun (req, res) -> begin
    name = list.assoc(default="", "name", req.query)
    s = find(name)
    if list.length(s) == 0 then message(res, 404, "no station #{name}") else
      stations := list.filter(fun (kv) -> fst(kv) != name, stations())
      st = list.hd(s)
      st.stop()
      log.important("Station #{name}: stopped")
      message(res, 200, "#{name}: stopped")
    end
  end)

# POST /internal/stations/<name>/flush  {"skip": bool}: drop queued tracks (new
# playlist); skip = also end the current song now.
harbor.http.register(port=control_port, method="POST", "/internal/stations/:name/flush",
  fun (req, res) -> begin
    s = find(list.assoc(default="", "name", req.query))
    if list.length(s) == 0 then message(res, 404, "no such station") else
      try
        let json.parse (b : {skip: bool}) = req.body()
        st = list.hd(s)
        st.flush(b.skip)
        message(res, 200, "flushed")
      catch err do
        message(res, 400, "bad request: #{err.message}")
      end
    end
  end)

harbor.http.register(port=control_port, method="POST", "/internal/stations/:name/skip",
  fun (req, res) -> begin
    s = find(list.assoc(default="", "name", req.query))
    if list.length(s) == 0 then message(res, 404, "no such station") else
      st = list.hd(s)
      st.skip()
      message(res, 200, "skipped")
    end
  end)

# Listener counts are +1/-1 on harbor connect/disconnect, and some disconnects are
# never reported, so counts drift up for good (ghost listeners: skip votes need too
# many, idle stations keep downloading). output.harbor has no client count, so check
# the kernel: no stream socket open on PORT = nobody listening, reset every count.
# Can't correct a count while anyone is connected (one port for all stations).
def hex4(n) =
  d = "0123456789ABCDEF"
  def h(i) = string.sub(d, start=(n / i) mod 16, length=1) end
  h(4096) ^ h(256) ^ h(16) ^ h(1)
end
port_hex = hex4(port)
def open_sockets(proc) =
  # /proc/net/tcp line: "sl local_addr:PORT rem_addr:PORT st ...", st 01 = established
  def is_stream(line) =
    f = list.filter(fun (x) -> x != "", string.split(separator=" ", line))
    local = string.split(separator=":", list.nth(default="", f, 1))
    list.nth(default="", local, 1) == port_hex and list.nth(default="", f, 3) == "01"
  end
  try list.length(list.filter(is_stream, string.split(separator="\n", file.contents(proc))))
  catch _ do 0 end
end
thread.run(every=30., fun () -> begin
  ghosts = list.fold(fun (n, kv) -> n + snd(kv).listeners(), 0, stations())
  # No /proc (Windows): can't tell, so leave the counts alone rather than zero real listeners.
  if ghosts > 0 and file.exists("/proc/net/tcp") and open_sockets("/proc/net/tcp") + open_sockets("/proc/net/tcp6") == 0 then
    list.iter(fun (kv) -> snd(kv).reset(), stations())
    log.important("No open streams: reset #{ghosts} ghost listener(s)")
  end
end)

# Listener entry point: wake the station, then send the player to its mount. One
# handler for all stations; registered before any mount, so it sees /stream/<name>
# first (harbor tries handlers in order), and /stream/<name>/on goes to the output.
harbor.http.register(port=port, method="GET", "/stream/:name", fun (req, res) -> begin
  name = list.assoc(default="", "name", req.query)
  s = find(name)
  if list.length(s) == 0 then
    res.status_code(404)
    res.data("no station #{name}")
  else
    st = list.hd(s)
    st.wake()
    res.status_code(302)
    res.header("Location", "/stream/#{name}/on")
    res.header("Cache-Control", "no-store")
    res.data("")
  end
end)

thread.run(every=10., fun () -> list.iter(fun (kv) -> snd(kv).sleep_if_idle(), stations()))

# Keeps the process alive (and the HTTP servers up) when no station exists yet.
output.dummy(blank())
