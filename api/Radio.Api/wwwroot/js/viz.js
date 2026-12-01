// Visualizers, drawn in the listener's browser from the engine's analysers; the server
// does nothing extra. Only the full player view mounts them, and nothing is drawn while
// the tab is hidden or when the view shows a station other than the one playing.
import { graph } from './engine.js';

export const MODES = { spectrum: 'Spectrum', spectrogram: 'Spectrogram', scope: 'Oscilloscope',
                       vector: 'Vectorscope (stereo)', radial: 'Radial', meters: 'Level meters',
                       milkdrop: 'Milkdrop (WebGL)', off: 'Off' };
export const savedMode = () => MODES[localStorage.radioViz] ? localStorage.radioViz : 'spectrum';

/**
 * Starts drawing into the given canvases. active() says whether the audio playing is this
 * view's station. onMilkFail() is called if Milkdrop can't load. Returns { setMode, stop }.
 */
export function mountViz(viz, mviz, mode, active, onMilkFail) {
  const g = viz.getContext('2d');
  let raf = 0, stopped = false, bins, wave, wl, wr;
  const peaks = [0, 0];
  // Auto-gain for scope/vectorscope: scale to the recent peak (falls ~3 s to half), so
  // quiet live recordings still fill the box. Never boosts more than 10x.
  let agcPeak = .1;
  const agc = (...bufs) => { let pk = 0; for (const b of bufs) for (const v of b) pk = Math.max(pk, Math.abs(v)); agcPeak = Math.max(pk, agcPeak * .996, .1); return 1 / agcPeak; };

  // Log frequency scale (~40 Hz to ~16 kHz), so bass doesn't take one sliver.
  // band(i, n) = loudest bin (0..255) in the i-th of n log-spaced bands.
  function band(i, n) {
    const hz = graph.actx.sampleRate / graph.analyser.fftSize;
    const lo = Math.floor(40 * Math.pow(400, i / n) / hz), hi = Math.max(lo + 1, Math.floor(40 * Math.pow(400, (i + 1) / n) / hz));
    let v = 0; for (let k = lo; k < hi && k < bins.length; k++) v = Math.max(v, bins[k]);
    return v;
  }
  const DRAW = {
    spectrum(w, h, c) {
      graph.analyser.getByteFrequencyData(bins);
      g.clearRect(0, 0, w, h); g.fillStyle = c;
      const n = 48, bw = w / n;
      for (let i = 0; i < n; i++) { const bh = Math.max(1, band(i, n) / 255 * h); g.fillRect(i * bw + bw * .15, h - bh, bw * .7, bh); }
    },
    // Time runs right to left; low notes at the bottom; brighter = louder.
    spectrogram(w, h, c) {
      graph.analyser.getByteFrequencyData(bins);
      const s = Math.max(1, Math.round(devicePixelRatio));
      g.globalCompositeOperation = 'copy'; g.drawImage(viz, -s, 0); g.globalCompositeOperation = 'source-over';
      g.fillStyle = c;
      const n = Math.min(128, h), rh = h / n;
      for (let i = 0; i < n; i++) {
        g.globalAlpha = Math.pow(band(i, n) / 255, 1.8);
        g.fillRect(w - s, h - (i + 1) * rh, s, Math.ceil(rh));
      }
      g.globalAlpha = 1;
    },
    // Starts each frame at a rising zero crossing, so a steady tone stands still.
    scope(w, h, c) {
      graph.analyser.getFloatTimeDomainData(wave);
      g.clearRect(0, 0, w, h);
      const k = agc(wave); let t = 0; for (let i = 1; i < 1024; i++) if (wave[i - 1] < 0 && wave[i] >= 0) { t = i; break; }
      g.strokeStyle = c; g.lineWidth = 1.5 * devicePixelRatio; g.beginPath();
      for (let i = 0; i < 1024; i++) { const x = i / 1023 * w, y = h / 2 - wave[t + i] * k * h / 2 * .9; i ? g.lineTo(x, y) : g.moveTo(x, y); }
      g.stroke();
    },
    // Goniometer: mono = vertical line, wide stereo = a cloud, out of phase = horizontal.
    vector(w, h, c) {
      graph.aL.getFloatTimeDomainData(wl); graph.aR.getFloatTimeDomainData(wr);
      g.globalCompositeOperation = 'destination-out'; g.fillStyle = 'rgba(0,0,0,.3)'; g.fillRect(0, 0, w, h);
      g.globalCompositeOperation = 'source-over';
      const k = Math.min(w, h) / 2 * .9 / Math.SQRT2 * agc(wl, wr);
      g.strokeStyle = c; g.globalAlpha = .55; g.lineWidth = devicePixelRatio; g.beginPath();
      for (let i = 0; i < wl.length; i++) { const x = w / 2 + (wr[i] - wl[i]) * k, y = h / 2 - (wl[i] + wr[i]) * k; i ? g.lineTo(x, y) : g.moveTo(x, y); }
      g.stroke(); g.globalAlpha = 1;
    },
    radial(w, h, c) {
      graph.analyser.getByteFrequencyData(bins);
      g.clearRect(0, 0, w, h);
      const n = 96, m = Math.min(w, h), r0 = m * .18, len = m * .3, cx = w / 2, cy = h / 2;
      g.strokeStyle = c; g.lineWidth = Math.max(1, 2 * Math.PI * r0 / n * .6); g.lineCap = 'round'; g.beginPath();
      for (let i = 0; i < n; i++) {
        const a = i / n * 2 * Math.PI - Math.PI / 2, r1 = r0 + Math.max(1, band(i, n) / 255 * len);
        g.moveTo(cx + Math.cos(a) * r0, cy + Math.sin(a) * r0); g.lineTo(cx + Math.cos(a) * r1, cy + Math.sin(a) * r1);
      }
      g.stroke();
    },
    // RMS bar plus a peak-hold tick per channel, -48..0 dBFS.
    meters(w, h, c) {
      graph.aL.getFloatTimeDomainData(wl); graph.aR.getFloatTimeDomainData(wr);
      g.clearRect(0, 0, w, h); g.font = `${11 * devicePixelRatio}px system-ui`; g.textBaseline = 'middle';
      const pad = 18 * devicePixelRatio, bh = h * .28, db = v => Math.max(0, Math.min(1, (20 * Math.log10(v + 1e-9) + 48) / 48));
      [wl, wr].forEach((d, ch) => {
        let sum = 0, pk = 0; for (const v of d) { sum += v * v; pk = Math.max(pk, Math.abs(v)); }
        const y = h * (ch ? .62 : .1), bw = w - pad, rms = db(Math.sqrt(sum / d.length));
        peaks[ch] = Math.max(db(pk), peaks[ch] - .006);
        g.fillStyle = c; g.globalAlpha = .18; g.fillRect(pad, y, bw, bh);
        g.globalAlpha = 1; g.fillRect(pad, y, bw * rms, bh);
        g.fillRect(pad + bw * peaks[ch] - devicePixelRatio, y, 2 * devicePixelRatio, bh);
        g.fillText(ch ? 'R' : 'L', 2 * devicePixelRatio, y + bh / 2);
      });
    },
    off(w, h) { g.clearRect(0, 0, w, h); },
  };

  // Milkdrop: butterchurn (https://github.com/jberg/butterchurn), loaded from a CDN only
  // when picked. New preset every 30 s; click for the next one now.
  let milk = null, milkTimer = 0;
  function startMilk() {
    if (milk || !graph.actx) return;
    milk = 'loading';
    loadButterchurn().then(({ bc, presets }) => {
      if (stopped) return;
      milk = bc.createVisualizer(graph.actx, mviz, { width: mviz.clientWidth || 352, height: mviz.clientHeight || 200, pixelRatio: devicePixelRatio });
      milk.connectAudio(graph.src);
      const keys = Object.keys(presets);
      const next = (blend = 2.7) => {
        clearTimeout(milkTimer);
        const k = keys[Math.floor(Math.random() * keys.length)];
        milk.loadPreset(presets[k], blend); mviz.title = k + ' (click for the next preset)';
        milkTimer = setTimeout(next, 30000);
      };
      mviz.onclick = () => next();
      next(0);
    }).catch(err => {
      console.warn('radio: milkdrop unavailable', err);
      milk = null;
      onMilkFail();
    });
  }
  function sizeMilk() {
    const w = mviz.clientWidth, h = mviz.clientHeight;
    if (mviz.width !== Math.round(w * devicePixelRatio) || mviz.height !== Math.round(h * devicePixelRatio)) {
      mviz.width = Math.round(w * devicePixelRatio); mviz.height = Math.round(h * devicePixelRatio);
      milk.setRendererSize(w, h);
    }
  }

  function draw() {
    raf = 0; loop();
    const on = active() && graph.actx;
    if (on && !bins) {
      bins = new Uint8Array(graph.analyser.frequencyBinCount);
      wave = new Float32Array(2048); wl = new Float32Array(2048); wr = new Float32Array(2048);
    }
    if (mode === 'milkdrop') {
      if (on) startMilk();
      if (on && milk && milk !== 'loading') { sizeMilk(); milk.render(); }
      return;
    }
    const w = Math.round(viz.clientWidth * devicePixelRatio), h = Math.round(viz.clientHeight * devicePixelRatio);
    if (viz.width !== w || viz.height !== h) { viz.width = w; viz.height = h; }
    if (!on) { g.clearRect(0, 0, w, h); return; }
    DRAW[mode](w, h, getComputedStyle(viz).getPropertyValue('--c').trim() || '#8AFB17');
  }
  function loop() { if (!raf && !stopped && !document.hidden) raf = requestAnimationFrame(draw); }
  const onVis = () => { if (document.hidden) { cancelAnimationFrame(raf); raf = 0; } else loop(); };
  document.addEventListener('visibilitychange', onVis);
  loop();

  return {
    setMode(m) { mode = m; g.clearRect(0, 0, viz.width, viz.height); },
    stop() {
      stopped = true;
      cancelAnimationFrame(raf);
      document.removeEventListener('visibilitychange', onVis);
      clearTimeout(milkTimer);
      if (milk && milk !== 'loading') try { milk.disconnectAudio(graph.src); } catch { /* already gone */ }
    },
  };
}

let butterchurn = null;
const script = u => new Promise((ok, fail) => { const e = document.createElement('script'); e.src = u; e.onload = ok; e.onerror = fail; document.head.append(e); });
function loadButterchurn() {
  butterchurn ??= Promise.all([script('https://unpkg.com/butterchurn@2.6.7/lib/butterchurn.min.js'),
                               script('https://unpkg.com/butterchurn-presets@2.4.7/lib/butterchurnPresets.min.js')])
    .then(() => {
      const bc = window.butterchurn.default || window.butterchurn, bp = window.butterchurnPresets.default || window.butterchurnPresets;
      return { bc, presets: bp.getPresets() };
    });
  butterchurn.catch(() => { butterchurn = null; });
  return butterchurn;
}
