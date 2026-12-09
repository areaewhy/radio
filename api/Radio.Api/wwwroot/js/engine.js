// Playback engine: one <audio> for the whole app, so the station you tuned in keeps
// playing while you browse. Views read `state` and subscribe() to changes.
//
// Live radio: Stop disconnects; Tune in rejoins wherever the station is now.
// While tuned in, the engine keeps itself connected and in sync:
//  - the stream drops (server update, network): reconnect, backing off to 10 s;
//  - no audio progress for 8 s (stalled): reconnect;
//  - more than 15 s of audio buffered behind live: reconnect to catch up;
//  - paused from outside the page (OS media keys, lock screen, headset): treated
//    as Stop, so resuming rejoins live instead of playing a stale buffer.

const audio = new Audio();
audio.preload = 'none';

// connecting: from Tune in (or a reconnect) until the stream plays.
export const state = { station: '', wanted: false, reconnecting: false, connecting: false };
const subs = new Set();
const emit = () => subs.forEach(f => f());
export const subscribe = f => (subs.add(f), () => subs.delete(f));

// Web Audio graph, built on the first Tune in (browsers only start audio after a click).
// The stream is same-origin, so Web Audio may read it for the visualizers.
//   source -> analyser (mono mix) -> gain -> speakers
//   source -> splitter -> aL, aR    (meters, vectorscope)
// Volume is the gain after the analysers, so visualizers read full-level audio.
export const graph = { actx: null, src: null, gain: null, analyser: null, aL: null, aR: null };
let volume = Math.min(1, Math.max(0, Number(localStorage.radioVol ?? 0.8)));
audio.volume = volume;
export const getVolume = () => volume;
export function setVolume(v) {
  volume = localStorage.radioVol = v;
  if (graph.gain) graph.gain.gain.value = v; else audio.volume = v;
}
function startGraph() {
  if (!graph.actx) {
    const actx = graph.actx = new AudioContext();
    graph.src = actx.createMediaElementSource(audio);
    graph.analyser = actx.createAnalyser();
    graph.analyser.fftSize = 2048;
    graph.analyser.smoothingTimeConstant = 0.8;
    graph.gain = actx.createGain();
    graph.gain.gain.value = volume;
    audio.volume = 1;
    graph.src.connect(graph.analyser).connect(graph.gain).connect(actx.destination);
    const split = actx.createChannelSplitter(2);
    graph.src.connect(split);
    graph.aL = actx.createAnalyser(); graph.aR = actx.createAnalyser();
    graph.aL.fftSize = graph.aR.fftSize = 2048;
    split.connect(graph.aL, 0); split.connect(graph.aR, 1);
  }
  graph.actx.resume();
}
export const isPlaying = () => state.wanted && !audio.paused;

let retry = 0, retryTimer = 0, lastTime = 0, lastMove = 0, ours = false;
function connect() {
  clearTimeout(retryTimer);
  ours = true;   // the pause/load below is ours, not the OS's
  state.connecting = true;
  audio.src = '/stream/' + encodeURIComponent(state.station) + '?t=' + Date.now();
  audio.play().catch(() => {}).finally(() => { ours = false; });
  lastMove = Date.now(); lastTime = 0;
}
function reconnect(why) {
  if (!state.wanted || retryTimer) return;
  state.reconnecting = true; emit();
  const wait = Math.min(10000, 1000 * 2 ** retry++);
  retryTimer = setTimeout(() => { retryTimer = 0; connect(); }, wait);
  console.debug('radio: reconnect in', wait, 'ms:', why);
}

/** Tune in to a station (switches if another one is playing). */
export function tune(name) {
  state.station = name; state.wanted = true; state.reconnecting = false; retry = 0;
  startGraph();
  connect();
  emit();
}
export function stop() {
  state.wanted = false; state.reconnecting = false; state.connecting = false;
  clearTimeout(retryTimer); retryTimer = 0;
  ours = true; audio.pause(); audio.removeAttribute('src'); audio.load(); ours = false;
  emit();
}

audio.addEventListener('playing', () => { retry = 0; state.reconnecting = state.connecting = false; emit(); });
audio.addEventListener('error', () => reconnect('error'));
audio.addEventListener('ended', () => reconnect('ended'));   // a live stream only ends when it drops
// A dropped stream also fires 'pause' (just before 'ended'/'error'): check after those.
audio.addEventListener('pause', () => {
  if (ours) return;
  setTimeout(() => { if (state.wanted && !retryTimer && audio.paused && !audio.error && !audio.ended) stop(); }, 0);
});
setInterval(() => {
  if (!state.wanted || retryTimer) return;
  if (audio.currentTime !== lastTime) { lastTime = audio.currentTime; lastMove = Date.now(); }
  // Slow machines can take a while to start; until 'playing', only the longer stall limit applies.
  else if (Date.now() - lastMove > (state.connecting ? 20000 : 8000)) return reconnect('stalled');
  // A fresh connection starts ~10 s behind live (the harbor burst), so allow well past that.
  const b = audio.buffered;
  if (!state.connecting && b.length && b.end(b.length - 1) - audio.currentTime > 25) reconnect('behind live');
}, 2000);

// Lock screen / media keys ( https://developer.mozilla.org/en-US/docs/Web/API/Media_Session_API ).
if ('mediaSession' in navigator) {
  navigator.mediaSession.setActionHandler('play', () => state.station && tune(state.station));
  navigator.mediaSession.setActionHandler('pause', stop);
  navigator.mediaSession.setActionHandler('stop', stop);
}
export function setMediaInfo(title, artist, station) {
  if (!('mediaSession' in navigator) || !('MediaMetadata' in window)) return;
  navigator.mediaSession.metadata = new MediaMetadata({ title: title || station, artist: artist || '', album: station });
}
