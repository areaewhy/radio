// Radio app: one page for the station list and the player, so the station you tuned in
// keeps playing (mini player at the bottom) while you browse.
// Preact + htm, no build step: https://preactjs.com/guide/v10/getting-started/#no-build-tools-route
import { h, render } from 'preact';
import { useState, useEffect, useRef } from 'preact/hooks';
import htm from 'htm';
import * as engine from './engine.js';
import { MODES, savedMode, mountViz } from './viz.js';

const html = htm.bind(h);
const label = t => t && t.title ? [t.title, t.artist].filter(Boolean).join(' — ') : '';
const fmt = s => Math.floor(s / 60) + ':' + String(Math.floor(s % 60)).padStart(2, '0');
// What a visitor station plays: "Rush, Yes · up to 1980". short: two artists, then "+N more".
function describe(s, short) {
  if (!s?.visitor || !s.mix) return '';
  const a = s.mix.artists || [];
  const who = short && a.length > 2 ? `${a.slice(0, 2).join(', ')} +${a.length - 2} more` : a.join(', ');
  const lo = s.mix.min_year, hi = s.mix.max_year;
  const when = lo && hi ? (lo === hi ? `${lo}` : `${lo}–${hi}`) : lo ? `from ${lo}` : hi ? `up to ${hi}` : '';
  return [who, when].filter(Boolean).join(' · ');
}

// ---- routing ---------------------------------------------------------------------
function go(path) {
  if (path === location.pathname) return;
  history.pushState(null, '', path);
  dispatchEvent(new PopStateEvent('popstate'));
  scrollTo(0, 0);
}
function usePath() {
  const [path, setPath] = useState(location.pathname);
  useEffect(() => {
    const f = () => setPath(location.pathname);
    addEventListener('popstate', f);
    return () => removeEventListener('popstate', f);
  }, []);
  return path;
}
const stationOf = path => path.startsWith('/listen/') ? decodeURIComponent(path.slice(8).replace(/\/+$/, '')) : '';
function Link({ href, children, ...rest }) {
  const click = e => {
    if (e.button || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;   // new tab etc.
    e.preventDefault(); go(href);
  };
  return html`<a href=${href} onClick=${click} ...${rest}>${children}</a>`;
}

// ---- data ----------------------------------------------------------------------------
// Now playing per station, shared by every view that shows it, polled only while shown.
const np = new Map();   // name -> { data, at, subs, timer }
function pollNow(name) {
  const e = np.get(name);
  if (!e) return;
  clearTimeout(e.timer);
  fetch('/nowplaying/' + encodeURIComponent(name), { cache: 'no-store' })
    .then(r => r.status === 404 ? { missing: true } : r.json())
    .then(d => {
      e.data = d; e.at = Date.now();
      // Poll again right after this song should end so the next title shows promptly;
      // votes in progress: faster, so everyone sees the count move.
      const left = d.duration > 0 && d.elapsed >= 0 ? (d.duration - d.elapsed) * 1000 + 1500 : 10000;
      // Tuned in and the first song isn't on yet: every second, so its title shows as it starts.
      const starting = engine.state.wanted && engine.state.station === name && !d.title && !d.broadcast;
      e.timer = setTimeout(() => pollNow(name),
        starting ? 1000 : Math.max(1500, Math.min(d.downs ? 3000 : 10000, left)));
      e.subs.forEach(f => f());
    })
    .catch(() => { e.timer = setTimeout(() => pollNow(name), 10000); });
}
function watchNow(name, f) {
  let e = np.get(name);
  if (!e) np.set(name, e = { data: null, at: 0, subs: new Set(), timer: 0 });
  e.subs.add(f);
  if (e.subs.size === 1) pollNow(name);
  return () => { e.subs.delete(f); if (!e.subs.size) clearTimeout(e.timer); };
}
function useNowPlaying(name) {
  const [, bump] = useState(0);
  useEffect(() => name ? watchNow(name, () => bump(x => x + 1)) : undefined, [name]);
  const e = name && np.get(name);
  return e ? { ...e.data, at: e.at } : null;
}

function useStations() {
  const [list, setList] = useState(null);
  useEffect(() => {
    let timer = 0, alive = true;
    const load = () => fetch('/stations', { cache: 'no-store' }).then(r => r.json())
      .then(l => alive && setList(l)).catch(() => {}).finally(() => { if (alive) timer = setTimeout(load, 10000); });
    load();
    return () => { alive = false; clearTimeout(timer); };
  }, []);
  return list;
}

// Tuning in to an idle station: the stream connects at once, but the server takes a few
// seconds to fetch the first song. Say which step it's on so the page doesn't look frozen.
const waiting = (m, eng, name) => !eng.wanted || eng.station !== name ? ''
  : eng.reconnecting ? 'Reconnecting' : eng.connecting ? 'Connecting'
  : m && !m.missing && !m.title && !m.broadcast && !m.show?.ended ? 'Fetching the first song' : '';
const Dots = () => html`<span class="dots" aria-hidden="true"><i>.</i><i>.</i><i>.</i></span>`;

function useEngine() {
  const [, bump] = useState(0);
  useEffect(() => engine.subscribe(() => bump(x => x + 1)), []);
  return engine.state;
}

// ---- votes -----------------------------------------------------------------------------
// One vote per browser session per song. Down is a skip vote (skipped once more than half
// of the current listeners vote down); up is a tally and takes back your down. Votes name
// the song, so a late one doesn't land on the next song. Only listeners of the station vote.
const sid = sessionStorage.radioSid || (sessionStorage.radioSid = crypto.randomUUID());
let mine = { track: '', vote: '' };
async function vote(name, track, kind, redraw) {
  mine = { track, vote: kind };
  redraw();
  try {
    const r = await fetch('/vote/' + encodeURIComponent(name), { method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ session: sid, track, vote: kind }) });
    const v = await r.json();
    const e = np.get(name);
    if (v.result === 'counted' && e?.data) { Object.assign(e.data, { ups: v.ups, downs: v.downs, needed: v.needed }); e.subs.forEach(f => f()); }
  } catch { /* next poll shows the real count */ }
  setTimeout(() => pollNow(name), 1200);
}
function Thumbs({ name, m, tunedHere }) {
  const [, bump] = useState(0);
  if (!m?.can_skip || !m.track) return null;
  const my = mine.track === m.track ? mine.vote : '';
  const press = kind => vote(name, m.track, kind, () => bump(x => x + 1));
  return html`<span class="thumbs">
    <button type="button" class=${my === 'up' ? 'mine' : ''} disabled=${!tunedHere || my === 'up'}
      aria-label="Thumbs up" onClick=${() => press('up')}>👍${m.ups ? ' ' + m.ups : ''}</button>
    <button type="button" class=${my === 'down' ? 'mine' : ''} disabled=${!tunedHere || my === 'down'}
      aria-label="Thumbs down, vote to skip" onClick=${() => press('down')}>👎${m.downs ? ` ${m.downs}/${m.needed}` : ''}</button>
  </span>`;
}

// Song position: the server's, advanced locally between polls.
function useSongPos(m) {
  const [, bump] = useState(0);
  useEffect(() => { const t = setInterval(() => bump(x => x + 1), 1000); return () => clearInterval(t); }, []);
  if (!m || !(m.duration > 0) || !(m.elapsed >= 0)) return null;
  return { pos: Math.min(m.duration, m.elapsed + (Date.now() - m.at) / 1000), len: m.duration };
}

// ---- list ------------------------------------------------------------------------------
function Card({ s, busy }) {
  const meta = busy ? s.listeners + (s.listeners === 1 ? ' listener' : ' listeners')
    : s.tracks.toLocaleString() + ' tracks' + (s.listeners ? ' · ' + s.listeners + ' listening' : '');
  const href = s.show ? showPath(s.show.artist, s.show.album) : '/listen/' + encodeURIComponent(s.name);
  const desc = s.show ? s.show.album : s.visitor && describe(s, true);
  return html`<li><${Link} href=${href} class="card" style=${{ '--c': s.color }}>
    <span class="dot"></span>
    <div class="mid"><div class="name">${s.show ? s.show.artist : s.name}</div>${desc && html`<div class="desc">${desc}</div>`}<div class="now">${label(s) || 'Idle'}</div></div>
    <div class="meta">${meta}</div>
  <//></li>`;
}
function StationList() {
  const stations = useStations();
  // Most listeners first; the full list below stays alphabetical.
  const busy = (stations || []).filter(s => s.listeners > 0)
    .sort((a, b) => b.listeners - a.listeners || a.name.localeCompare(b.name));
  // Visitor stations come in only while someone listens: Listening now, never the lists below.
  // A mix of one artist (a band station drawn from the pool) is listed with the plain stations.
  const blend = s => s.mix && !(s.mix.artists?.length === 1);
  // Visitor and show stations come in only while someone listens, under Listening now.
  const own = s => s.visitor || s.show;
  const mixes = (stations || []).filter(s => blend(s) && !own(s)), plain = (stations || []).filter(s => !blend(s) && !own(s));
  return html`<main class="list">
    <h1>Radio</h1>
    <p class="makeit"><${Link} href="/make">Make your own station →<//> <${Link} href="/shows">Play a show →<//></p>
    ${busy.length > 0 && html`<section id="live">
      <h2><span class="pulse"></span>Listening now</h2>
      <ul>${busy.map(s => html`<${Card} key=${s.name} s=${s} busy />`)}</ul>
    </section>`}
    ${mixes.length > 0 && html`<section id="mixes">
      <h2>Mix stations</h2>
      <ul>${mixes.map(s => html`<${Card} key=${s.name} s=${s} />`)}</ul>
    </section>`}
    <section id="all">
      <h2>All stations</h2>
      <ul>${stations === null ? html`<li class="empty">Loading…</li>`
        : plain.length ? plain.map(s => html`<${Card} key=${s.name} s=${s} />`)
        : html`<li class="empty">No stations yet.</li>`}</ul>
    </section>
    <${Recent} />
  </main>`;
}

// ---- shows (one show from the pool, start to finish, once; shared by everyone who opens it) -----
// A show's lasting address is /show/<artist>/<show>: opening it makes (or joins) its station.
const showPath = (artist, album) => '/show/' + encodeURIComponent(artist) + '/' + encodeURIComponent(album);
const showOf = path => {
  const m = path.match(/^\/show\/([^/]+)\/([^/]+)\/?$/);
  return m ? { artist: decodeURIComponent(m[1]), album: decodeURIComponent(m[2]) } : null;
};
async function openShow(artist, album) {
  const r = await fetch('/show', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ artist, album }) });
  const d = await r.json().catch(() => ({}));
  if (!r.ok) throw new Error(d.message || 'Something went wrong');
  return d.name;
}
function useJson(url) {
  const [d, setD] = useState(null);
  useEffect(() => {
    setD(null);
    if (!url) return;
    fetch(url, { cache: 'no-store' }).then(r => r.ok ? r.json() : []).then(setD).catch(() => setD([]));
  }, [url]);
  return d;
}
function ShowRows({ list }) {
  if (!list.length) return html`<p class="empty">No shows.</p>`;
  return html`<ul class="shows">${list.map(e => html`<li><${Link} href=${showPath(e.artist, e.album)}>
    <span class="artist">${e.artist}</span><span class="album">${e.album}</span><span class="n">${e.tracks} tracks</span><//></li>`)}</ul>`;
}
function Recent() {
  const list = useJson('/shows/recent');
  const [all, setAll] = useState(false);
  if (!list?.length) return null;
  const shown = all ? list : list.slice(0, 10);   // 10, then More for the rest of the 30
  return html`<section id="recent">
    <h2>Recently posted</h2>
    <${ShowRows} list=${shown} />
    ${shown.length < list.length && html`<p class="more"><button type="button" onClick=${() => setAll(true)}>More</button></p>`}
  </section>`;
}
// An artist's shows come newest added first; date = from the show's name ("1975-05-24", "1971" or none).
const SORTS = [['added-desc', 'Newest added'], ['added-asc', 'Oldest added'], ['date-desc', 'Newest date'], ['date-asc', 'Oldest date']];
function sortShows(list, how) {
  if (how === 'added-desc') return list;
  if (how === 'added-asc') return [...list].reverse();
  const dir = how === 'date-asc' ? 1 : -1;   // undated shows last either way; ties keep the added order
  return [...list].sort((a, b) => !a.date || !b.date ? (!a.date) - (!b.date) : dir * (a.date < b.date ? -1 : a.date > b.date ? 1 : 0));
}

// One show picked at random to look at; Next picks another, Play opens it. Nothing plays until then.
function RandomShow({ artist }) {
  const [n, setN] = useState(0);
  const got = useJson('/shows/random' + (artist ? '?artist=' + encodeURIComponent(artist) : '') + (n ? (artist ? '&' : '?') + 'n=' + n : ''));
  const last = useRef(null);
  if (got?.album) last.current = got;   // keep the last one on screen while the next loads
  const e = last.current;
  if (!e) return null;
  return html`<div class="random">
    <span class="label">${artist ? 'Random ' + artist + ' show' : 'Random show'}</span>
    <div class="what"><span class="artist">${e.artist}</span><span class="album">${e.album}</span><span class="n">${e.tracks} tracks</span></div>
    <div class="acts">
      <${Link} class="play" href=${showPath(e.artist, e.album)}>Play<//>
      <button type="button" onClick=${() => setN(x => x + 1)}>Next</button>
    </div>
  </div>`;
}
function ShowBrowser() {
  const artists = useJson('/visitor/artists');
  const [q, setQ] = useState(''), [artist, setArtist] = useState(''), [sort, setSort] = useState('added-desc');
  const shows = useJson(artist ? '/shows/list?artist=' + encodeURIComponent(artist) : '');
  const shown = (artists || []).filter(a => a.name.toLowerCase().includes(q.trim().toLowerCase()));
  return html`<main class="list builder">
    <${Link} class="back" href="/">← all stations<//>
    <h1>Play a show</h1>
    <p class="intro">Pick an artist, then a show: it plays start to finish, then stops. Anyone who opens
      the same show hears it with you.</p>
    <${RandomShow} artist=${artist} />
    ${artist ? html`<div class="showbar"><div class="chips"><button type="button" class="chip" aria-label=${'Back to all artists'}
        onClick=${() => setArtist('')}>${artist} ×</button></div>
        <label class="sort">Sort <select value=${sort} onChange=${e => setSort(e.target.value)}>
          ${SORTS.map(([v, l]) => html`<option value=${v}>${l}</option>`)}</select></label></div>
      ${shows === null ? html`<p class="empty">Loading…</p>` : html`<${ShowRows} list=${sortShows(shows, sort)} />`}`
    : artists === null ? html`<p class="empty">Loading…</p>`
    : !artists.length ? html`<p class="empty">Shows are off right now.</p>`
    : html`<input type="search" placeholder="Find an artist" aria-label="Find an artist" value=${q} onInput=${e => setQ(e.target.value)} />
      <ul class="artists">${shown.map(a => html`<li><button type="button" class="pick" onClick=${() => setArtist(a.name)}>
        <span>${a.name}</span><span class="n">${a.tracks.toLocaleString()} tracks</span></button></li>`)}</ul>`}
  </main>`;
}
function ShowPage({ artist, album }) {
  const [name, setName] = useState(''), [err, setErr] = useState('');
  useEffect(() => { openShow(artist, album).then(setName, e => setErr(e.message)); }, [artist, album]);
  if (name) return html`<${Player} key=${name} name=${name} />`;
  return html`<main class="player">
    <${Link} class="back" href="/">← all stations<//>
    <h1>${artist}</h1><p class="desc">${album}</p>
    <p class="title">${err || 'Loading…'}</p>
  </main>`;
}

// ---- make a station (visitor stations: a hidden mix of the artists you pick) -------------------
function Builder() {
  const [artists, setArtists] = useState(null);
  const [q, setQ] = useState('');
  const [picked, setPicked] = useState([]);
  const [from, setFrom] = useState(''), [to, setTo] = useState('');
  const [balance, setBalance] = useState(0.5);
  const [busy, setBusy] = useState(false), [err, setErr] = useState(''), [mine, setMine] = useState('');
  useEffect(() => {
    fetch('/visitor/artists', { cache: 'no-store' }).then(r => r.ok ? r.json() : null)
      .then(l => setArtists(l || [])).catch(() => setArtists([]));
    // Already have a station: start from its choices; Make becomes Update (same name and link).
    fetch('/visitor/mine?session=' + encodeURIComponent(sid), { cache: 'no-store' }).then(r => r.ok ? r.json() : null)
      .then(m => {
        if (!m) return;
        setMine(m.name); setPicked(m.artists);
        setFrom(m.years?.[0] ?? ''); setTo(m.years?.[1] ?? '');
        if (m.balance != null) setBalance(m.balance);
      }).catch(() => {});
  }, []);
  const toggle = n => setPicked(p => p.includes(n) ? p.filter(x => x !== n) : [...p, n]);
  const shown = (artists || []).filter(a => a.name.toLowerCase().includes(q.trim().toLowerCase()));
  const tracks = (artists || []).filter(a => picked.includes(a.name)).reduce((n, a) => n + a.tracks, 0);
  async function create(e) {
    e.preventDefault();
    setBusy(true); setErr('');
    const body = { session: sid, artists: picked, balance };
    if (from || to) body.years = [from ? +from : null, to ? +to : null];
    try {
      const r = await fetch('/visitor', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
      const d = await r.json();
      if (r.status === 201 || r.status === 200) return go('/listen/' + encodeURIComponent(d.name));
      setErr(d.message || 'Something went wrong');
    } catch { setErr('Something went wrong'); }
    finally { setBusy(false); }
  }
  return html`<main class="list builder">
    <${Link} class="back" href="/">← all stations<//>
    <h1>Make a station</h1>
    <p class="intro">Pick artists; your station plays a random mix of their shows. It's unlisted: share the
      link to let someone listen. While someone is listening it also shows under Listening now. It goes
      away when nobody has listened for a few minutes.</p>
    ${artists === null ? html`<p class="empty">Loading…</p>`
    : !artists.length ? html`<p class="empty">Making stations is off right now.</p>`
    : html`<form onSubmit=${create}>
      <input type="search" placeholder="Find an artist" aria-label="Find an artist" value=${q} onInput=${e => setQ(e.target.value)} />
      ${picked.length > 0 && html`<div class="chips">${picked.map(n => html`<button type="button" class="chip"
        aria-label=${'Remove ' + n} onClick=${() => toggle(n)}>${n} ×</button>`)}</div>`}
      <ul class="artists">${shown.map(a => html`<li><label>
        <input type="checkbox" checked=${picked.includes(a.name)} onChange=${() => toggle(a.name)} />
        <span>${a.name}</span><span class="n">${a.tracks.toLocaleString()}</span></label></li>`)}</ul>
      <div class="years">
        <label>From year <input type="number" min="1900" max="2100" placeholder="any" value=${from} onInput=${e => setFrom(e.target.value)} /></label>
        <label>To year <input type="number" min="1900" max="2100" placeholder="any" value=${to} onInput=${e => setTo(e.target.value)} /></label>
      </div>
      ${picked.length > 1 && html`<label class="balance">How often each artist plays
        <input type="range" min="0" max="1" step="0.25" value=${balance} onInput=${e => setBalance(+e.target.value)} />
        <span class="ends"><span>More tracks, more plays</span><span>All artists equal</span></span></label>`}
      <button type="submit" class="tune" disabled=${busy || !picked.length}>
        ${busy ? (mine ? 'Updating…' : 'Making…') : !picked.length ? 'Pick an artist'
          : (mine ? `Update ${mine}` : 'Make station') + (from || to ? '' : ` (${tracks.toLocaleString()} tracks)`)}</button>
      ${mine && html`<p class="mine">Your station: <${Link} href=${'/listen/' + encodeURIComponent(mine)}>${mine}<//>.
        Updating keeps its name and link.</p>`}
      ${err && html`<p class="err" role="alert">${err}</p>`}
    </form>`}
  </main>`;
}

// Share: the system share sheet where there is one (phones), else copy the link.
function Share({ name, path }) {
  const [msg, setMsg] = useState('');
  const url = location.origin + (path || '/listen/' + encodeURIComponent(name));
  async function share() {
    try {
      if (navigator.share) return await navigator.share({ title: name, url });
      await navigator.clipboard.writeText(url);
      setMsg('Link copied');
    } catch (e) { if (e?.name !== 'AbortError') setMsg(url); }
    setTimeout(() => setMsg(''), 4000);
  }
  return html`<p class="share"><button type="button" onClick=${share}>Share</button>
    <span aria-live="polite">${msg}</span></p>`;
}

// ---- full player ---------------------------------------------------------------------------
function Viz({ name }) {
  const viz = useRef(), mviz = useRef(), ctl = useRef();
  const [mode, setMode] = useState(savedMode());
  const [milkOk, setMilkOk] = useState(true);
  const change = m => { localStorage.radioViz = m; setMode(m); ctl.current?.setMode(m); };
  useEffect(() => {
    ctl.current = mountViz(viz.current, mviz.current, mode,
      () => engine.isPlaying() && engine.state.station === name,
      () => { setMilkOk(false); change('spectrum'); });
    return () => ctl.current.stop();
  }, [name]);
  return html`<div id="vizbox" data-mode=${mode}>
    <canvas ref=${viz} id="viz" aria-hidden="true" hidden=${mode === 'milkdrop'}></canvas>
    <canvas ref=${mviz} id="mviz" aria-hidden="true" title="Click for the next preset" hidden=${mode !== 'milkdrop'}></canvas>
    <select id="vizmode" aria-label="Visualizer" value=${mode} onChange=${e => change(e.target.value)}>
      ${Object.entries(MODES).map(([k, v]) => html`<option value=${k} disabled=${k === 'milkdrop' && !milkOk}>${v}</option>`)}
    </select>
  </div>`;
}

function AutoSkipped({ name, track }) {
  const [list, setList] = useState([]);
  useEffect(() => {
    fetch('/autoskipped/' + encodeURIComponent(name), { cache: 'no-store' })
      .then(r => r.ok ? r.json() : []).then(setList).catch(() => {});
  }, [name, track]);
  if (!list.length) return null;
  return html`<details><summary>Auto-skipped recordings</summary>
    <ul>${list.map(e => html`<li>${e.title || '?'} — ${e.album} (skipped ${e.skips} of ${e.plays})</li>`)}</ul>
  </details>`;
}

function Player({ name }) {
  const m = useNowPlaying(name);
  const eng = useEngine();
  const [vol, setVol] = useState(engine.getVolume());
  const tunedHere = eng.wanted && eng.station === name;
  const p = useSongPos(m);
  const wait = waiting(m, eng, name);
  if (m?.missing) return html`<main class="player"><${Link} class="back" href="/">← all stations<//>
    <h1>${name}</h1><p class="title">No such station</p></main>`;
  const ended = !!m?.show?.ended;
  const title = ended ? 'Show ended' : m?.title || (m ? (m.broadcast ? (m.on_air ? 'On air' : 'Off air') : m.listeners ? 'Loading…' : 'Tune in to start') : ' ');
  return html`<main class="player" style=${{ '--c': m?.color || '#8AFB17' }}>
    <${Link} class="back" href="/">← all stations<//>
    <h1>${m?.show ? m.show.artist : name}</h1>
    ${m?.visitor && html`<p class="desc">${describe(m, false)}</p>`}
    ${m?.show && html`<p class="desc">${m.show.album}</p>`}
    <p class="title" aria-live="polite">${wait ? html`${wait}<${Dots} />` : title}</p>
    <p class="artist">${[m?.artist, m?.album].filter(Boolean).join(' — ')}</p>
    <div class="progress" aria-hidden="true" style=${{ visibility: p ? 'visible' : 'hidden' }}>
      <div class="bar"><div class="fill" style=${{ width: p ? (100 * p.pos / p.len).toFixed(2) + '%' : 0 }}></div></div>
      <div class="times"><span>${p ? fmt(p.pos) : '0:00'}</span><span>${p ? fmt(p.len) : '0:00'}</span></div>
    </div>
    ${(m?.previous?.title || m?.upcoming?.title) && html`<dl class="peek">
      <dt>Before</dt><dd>${label(m.previous) || '—'}</dd>
      <dt>Next</dt><dd>${label(m.upcoming) || '—'}</dd>
    </dl>`}
    <${Viz} name=${name} />
    ${ended && html`<button type="button" class="tune again"
      onClick=${() => openShow(m.show.artist, m.show.album).catch(() => {}).then(() => pollNow(name))}>Play again</button>`}
    <button type="button" class=${'tune' + (tunedHere ? ' on' : '') + (wait ? ' busy' : '')}
      onClick=${() => tunedHere ? stopAll() : tuneTo(name, m?.show)}>
      ${tunedHere ? (eng.reconnecting ? 'Reconnecting…' : 'Stop') : 'Tune in'}</button>
    <div class="thumbrow"><${Thumbs} name=${name} m=${m} tunedHere=${tunedHere} /></div>
    <p class="history">${m?.can_skip && m.plays ? `played ${m.plays}× · skipped ${m.skips || 0}×` : ''}</p>
    <input type="range" min="0" max="1" step="0.05" value=${vol} aria-label="Volume"
      onInput=${e => { setVol(+e.target.value); engine.setVolume(+e.target.value); }} />
    <${Share} name=${name} path=${m?.show && showPath(m.show.artist, m.show.album)} />
    <${AutoSkipped} name=${name} track=${m?.track} />
  </main>`;
}

// ---- last station: a refresh stops the audio (browsers need a click to start it again), so the
// mini player comes back paused with Resume. Kept a day; Stop forgets it. A show keeps its artist +
// show so Resume can reopen it after its station was swept.
const LAST = 'radioLast', LAST_MS = 24 * 3600e3;
function remember(name, show) {
  try { localStorage[LAST] = JSON.stringify({ name, show: show ? { artist: show.artist, album: show.album } : null, at: Date.now() }); } catch { }
}
function forget() { try { localStorage.removeItem(LAST); } catch { } }
function recall() {
  try {
    const r = JSON.parse(localStorage[LAST] || 'null');
    return r?.name && Date.now() - r.at < LAST_MS ? r : null;
  } catch { return null; }
}
function tuneTo(name, show) { remember(name, show); engine.tune(name); pollNow(name); }
function stopAll() { forget(); engine.stop(); }

function ResumeBar({ r, onGone }) {
  const m = useNowPlaying(r.name);
  const [busy, setBusy] = useState(false), [msg, setMsg] = useState('');
  const what = r.show ? r.show.artist + ' — ' + r.show.album : r.name;
  const gone = !r.show && m?.missing;   // a made station that was swept can't come back (a show can)
  async function resume() {
    setBusy(true);
    try {
      // A show: reopen it (joins, or makes it again if it was swept). Anything else must still exist.
      tuneTo(r.show ? await openShow(r.show.artist, r.show.album) : r.name, r.show);
    } catch { setMsg('Could not resume'); }
    finally { setBusy(false); }
  }
  const href = r.show ? showPath(r.show.artist, r.show.album) : '/listen/' + encodeURIComponent(r.name);
  return html`<div class="mini paused" style=${{ '--c': m?.color || '#8AFB17' }} role="region" aria-label="Last station">
    <${Link} class="mopen" href=${href} aria-label=${'Open ' + what}>
      <span class="dot"></span>
      <span class="mtext"><span class="name">${what}</span><span class="now">${gone ? 'This station has ended' : msg || (busy ? 'Resuming…' : 'Paused · ' + (label(m) || 'tap Resume'))}</span></span>
    <//>
    <button type="button" class="mclose" aria-label="Dismiss" onClick=${() => { forget(); onGone(); }}>×</button>
    <button type="button" class="mstop" aria-label=${'Resume ' + what} disabled=${busy || gone} onClick=${resume}>▶</button>
  </div>`;
}

// ---- mini player ---------------------------------------------------------------------------
function MiniBar({ name }) {
  const m = useNowPlaying(name);
  const eng = useEngine();
  const p = useSongPos(m);
  const wait = waiting(m, eng, name);
  const now = wait ? html`${wait}<${Dots} />` : label(m) || (m?.broadcast ? (m.on_air ? 'On air' : 'Off air') : 'Loading…');
  return html`<div class="mini" style=${{ '--c': m?.color || '#8AFB17' }} role="region" aria-label="Now playing">
    <div class="mprog"><div class="fill" style=${{ width: p ? (100 * p.pos / p.len).toFixed(2) + '%' : 0 }}></div></div>
    <${Link} class="mopen" href=${'/listen/' + encodeURIComponent(name)} aria-label=${'Open ' + name}>
      <span class="dot"></span>
      <span class="mtext"><span class="name">${m?.show ? m.show.artist + ' — ' + m.show.album : name}</span><span class="now">${now}</span></span>
    <//>
    <${Thumbs} name=${name} m=${m} tunedHere=${true} />
    <button type="button" class="mstop" aria-label="Stop" onClick=${stopAll}>■</button>
  </div>`;
}

// Tab title + lock screen show the song you're listening to, wherever you are in the app.
// Nothing tuned in: the station on screen, or "Radio" on the list.
function TunedInfo({ name, path }) {
  const m = useNowPlaying(name);
  useEffect(() => {
    document.title = (m?.title ? m.title + ' · ' : '') + name;
    engine.setMediaInfo(m?.title, m?.artist, name);
  }, [m?.title, m?.artist, name, path]);
  return null;
}

function App() {
  const path = usePath();
  const eng = useEngine();
  const viewed = stationOf(path);
  const tuned = eng.wanted ? eng.station : '';
  const mini = tuned && tuned !== viewed;
  const [, bump] = useState(0);
  // Nothing playing: the last station comes back paused, unless it's the one on screen.
  const last = tuned ? null : recall();
  const resume = last && last.name !== viewed && !(last.show && path === showPath(last.show.artist, last.show.album)) ? last : null;
  useEffect(() => { document.body.classList.toggle('has-mini', !!(mini || resume)); }, [mini, resume]);
  useEffect(() => { if (!tuned) document.title = viewed || 'Radio'; }, [tuned, viewed]);
  return html`
    ${viewed ? html`<${Player} key=${viewed} name=${viewed} />` : path === '/make' ? html`<${Builder} />`
      : path === '/shows' ? html`<${ShowBrowser} />` : showOf(path) ? html`<${ShowPage} key=${path} ...${showOf(path)} />`
      : html`<${StationList} />`}
    ${tuned && html`<${TunedInfo} name=${tuned} path=${path} />`}
    ${mini && html`<${MiniBar} name=${tuned} />`}
    ${resume && html`<${ResumeBar} key=${resume.name} r=${resume} onGone=${() => bump(x => x + 1)} />`}`;
}

render(html`<${App} />`, document.getElementById('app'));
