'use strict';

/* =====================================================================
   tools/test-player.js — автономные проверки web/js/player.js и
   web/js/equalizer.js без браузера, сети и музыки.

   Запуск:  node tools/test-player.js
   Только Node BCL: fs, path, vm, assert.
   ===================================================================== */

const fs = require('fs');
const path = require('path');
const vm = require('vm');
const assert = require('assert');

const ROOT = path.join(__dirname, '..');
const PLAYER_SRC = fs.readFileSync(path.join(ROOT, 'web', 'js', 'player.js'), 'utf8');
const EQ_SRC = fs.readFileSync(path.join(ROOT, 'web', 'js', 'equalizer.js'), 'utf8');

const URL_A = 'http://127.0.0.1:7777/media/aaaa.mp3';
const URL_B = 'http://127.0.0.1:7777/media/bbbb.mp3';
const URL_G0 = 'http://127.0.0.1:7777/media/g0.mp3';
const URL_G2 = 'http://127.0.0.1:7777/media/g2.mp3';

function settle() {
  return new Promise(function (resolve) {
    setImmediate(function () { setImmediate(resolve); });
  });
}

function track(fileId, extra) {
  return Object.assign({
    fileId: fileId,
    title: 'T ' + fileId,
    artist: 'Artist',
    durationSeconds: 120,
    isRestricted: false
  }, extra || {});
}

/* ---------------------------------------------------------------------
   Поддельный <audio>: повторяет важные для плеера свойства поведения
   HTMLMediaElement (paused, src, события play/pause/error, play()
   с разными исходами).
   --------------------------------------------------------------------- */

class FakeAudio {
  constructor() {
    this._listeners = Object.create(null);
    this._src = '';
    this.currentSrc = '';
    this.paused = true;
    this.volume = 1;
    this.currentTime = 0;
    this.duration = NaN;
    this.preload = '';
    this.crossOrigin = '';
    this.error = null;
    this.playCalls = 0;
    this.loadCalls = 0;
    this.nextPlays = [];
    this.pendingPlays = [];
  }

  addEventListener(type, fn) {
    (this._listeners[type] = this._listeners[type] || []).push(fn);
  }

  emit(type) {
    const list = this._listeners[type] || [];
    for (const fn of list.slice()) fn({ type: type, target: this });
  }

  emitError() {
    this.error = { code: 4 };
    this.emit('error');
  }

  get src() { return this._src; }

  set src(value) { this._src = String(value); }

  removeAttribute(name) {
    if (name === 'src') {
      this._src = '';
      this.currentSrc = '';
    }
  }

  load() {
    this.loadCalls++;
    this.currentTime = 0;
    this.currentSrc = this._src;
    if (!this.paused) {
      this.paused = true;
      this.emit('pause');
    }
  }

  pause() {
    if (this.paused) return;
    this.paused = true;
    this.emit('pause');
  }

  play() {
    this.playCalls++;
    const mode = this.nextPlays.length ? this.nextPlays.shift() : 'ok';

    if (mode === 'notallowed') return Promise.reject({ name: 'NotAllowedError' });
    if (mode === 'notsupported') return Promise.reject({ name: 'NotSupportedError' });
    if (mode === 'abort') return Promise.reject({ name: 'AbortError' });
    if (!this._src) return Promise.reject({ name: 'NotSupportedError' });

    if (mode === 'error') {
      this.emit('error');
      return Promise.reject({ name: 'NotSupportedError' });
    }

    if (mode === 'defer') {
      const pending = { settled: false };
      pending.promise = new Promise((resolve, reject) => {
        pending.resolve = () => {
          if (pending.settled) return;
          pending.settled = true;
          this.paused = false;
          this.emit('play');
          resolve();
        };
        pending.reject = (e) => {
          if (pending.settled) return;
          pending.settled = true;
          reject(e);
        };
      });
      this.pendingPlays.push(pending);
      return pending.promise;
    }

    this.paused = false;
    this.emit('play');
    return Promise.resolve();
  }
}

/* ---------------------------------------------------------------------
   Поддельный DOM: ровно те методы, которые дергают player.js/ui-хуки.
   --------------------------------------------------------------------- */

function makeEl(id) {
  const listeners = Object.create(null);
  const attrs = Object.create(null);
  const classes = new Set();
  return {
    id: id,
    textContent: '',
    hidden: false,
    disabled: false,
    value: 0,
    src: '',
    style: {
      _p: {},
      setProperty: function (k, v) { this._p[k] = v; }
    },
    classList: {
      add: function (c) { classes.add(c); },
      remove: function (c) { classes.delete(c); },
      contains: function (c) { return classes.has(c); },
      toggle: function (c, on) {
        if (on === undefined) {
          if (classes.has(c)) classes.delete(c); else classes.add(c);
          return classes.has(c);
        }
        if (on) classes.add(c); else classes.delete(c);
        return !!on;
      }
    },
    setAttribute: function (k, v) { attrs[k] = String(v); },
    getAttribute: function (k) {
      return Object.prototype.hasOwnProperty.call(attrs, k) ? attrs[k] : null;
    },
    removeAttribute: function (k) {
      delete attrs[k];
      if (k === 'src') this.src = '';
    },
    addEventListener: function (type, fn) {
      (listeners[type] = listeners[type] || []).push(fn);
    },
    dispatchEvent: function (ev) {
      const list = listeners[ev.type] || [];
      for (const fn of list.slice()) fn(ev);
    },
    click: function () { this.dispatchEvent({ type: 'click', target: this }); }
  };
}

function createPlayerEnv() {
  const elements = Object.create(null);
  const docListeners = Object.create(null);
  const document = {
    getElementById: function (id) {
      if (!elements[id]) elements[id] = makeEl(id);
      return elements[id];
    },
    addEventListener: function (type, fn) {
      (docListeners[type] = docListeners[type] || []).push(fn);
    },
    removeEventListener: function () {},
    querySelector: function () { return null; },
    querySelectorAll: function () { return []; }
  };

  const state = { values: {} };
  const AppState = {
    set: function (patch) { Object.assign(state.values, patch || {}); },
    get: function () { return Object.assign({}, state.values); }
  };

  const mediaCalls = [];
  const downloadCalls = [];
  const api = {
    mediaUrl: function (fileId) {
      let resolve;
      let reject;
      const promise = new Promise((res, rej) => { resolve = res; reject = rej; });
      const call = { fileId: fileId, promise: promise, resolve: resolve, reject: reject };
      mediaCalls.push(call);
      return promise;
    },
    downloadEnqueue: function (tracks) {
      let resolve;
      let reject;
      const promise = new Promise((res, rej) => { resolve = res; reject = rej; });
      const call = { tracks: tracks, promise: promise, resolve: resolve, reject: reject };
      downloadCalls.push(call);
      return promise;
    },
    setPlaying: function () { return Promise.resolve(); }
  };

  const audioRef = { current: null };
  function AudioCtor() {
    const a = new FakeAudio();
    audioRef.current = a;
    return a;
  }

  const eqFake = {
    attached: null,
    resumeCalls: 0,
    attach: function (a) { this.attached = a; },
    resume: function () { this.resumeCalls++; }
  };

  const toasts = [];
  const sandbox = {
    console: console,
    document: document,
    navigator: {},
    AppState: AppState,
    api: api,
    Audio: AudioCtor,
    Equalizer: eqFake
  };
  sandbox.window = sandbox;
  vm.createContext(sandbox);
  vm.runInContext(PLAYER_SRC, sandbox, { filename: 'player.js' });

  sandbox.Player.init({
    t: function (key) { return key; },
    toast: function (text, kind) { toasts.push({ text: text, kind: kind }); },
    saveSettings: function () {},
    onTrack: function () {},
    onQueue: function () {},
    onMore: function () {},
    onSaved: function () {},
    demo: false,
    volume: 0.8
  });

  return {
    player: sandbox.Player,
    audio: audioRef.current,
    elements: elements,
    mediaCalls: mediaCalls,
    downloadCalls: downloadCalls,
    toasts: toasts,
    eq: eqFake,
    AppState: AppState,
    state: state
  };
}

/* ---------------------------------------------------------------------
   Поддельный Web Audio для equalizer.js.
   --------------------------------------------------------------------- */

function createEqEnv() {
  const ctxs = [];
  const nodes = [];
  const docListeners = Object.create(null);
  const document = {
    addEventListener: function (type, fn) {
      (docListeners[type] = docListeners[type] || []).push(fn);
    }
  };

  class FakeNode {
    constructor(kind) {
      this.kind = kind;
      this.outputs = new Set();
      this.gain = { value: 0 };
      this.frequency = { value: 0 };
      this.Q = { value: 0 };
      this.type = '';
      this.failConnect = 0;
      nodes.push(this);
    }

    connect(dst) {
      if (this.failConnect > 0) {
        this.failConnect--;
        throw new Error('connect failed');
      }
      this.outputs.add(dst);
      return dst;
    }

    disconnect(dst) {
      if (dst) this.outputs.delete(dst);
      else this.outputs.clear();
    }
  }

  const env = {
    allowResume: true,
    nextOptions: null,
    failSourceNext: false,
    ctxs: ctxs,
    nodes: nodes
  };

  class FakeAudioContext {
    constructor() {
      const opts = env.nextOptions || {};
      env.nextOptions = null;
      if (opts.failCtor) throw new Error('AudioContext constructor failed');

      this.state = 'suspended';
      this.destination = new FakeNode('destination');
      this.resumeCalls = 0;
      this.failGain = !!opts.failGain;
      this.failFilterAt = typeof opts.failFilterAt === 'number' ? opts.failFilterAt : -1;
      this.filtersCreated = 0;
      this.closed = false;
      this.source = null;
      this.preamp = null;
      ctxs.push(this);
    }

    createMediaElementSource(el) {
      if (env.failSourceNext) {
        env.failSourceNext = false;
        throw new Error('createMediaElementSource failed');
      }
      this.source = new FakeNode('source');
      this.source.el = el;
      return this.source;
    }

    createGain() {
      if (this.failGain) throw new Error('createGain failed');
      this.preamp = new FakeNode('preamp');
      this.preamp.gain.value = 1;
      return this.preamp;
    }

    createBiquadFilter() {
      const idx = this.filtersCreated++;
      if (this.failFilterAt === idx) throw new Error('createBiquadFilter failed');
      return new FakeNode('filter');
    }

    resume() {
      this.resumeCalls++;
      if (env.allowResume) this.state = 'running';
      return Promise.resolve();
    }

    close() {
      this.closed = true;
      this.state = 'closed';
      return Promise.resolve();
    }
  }

  const sandbox = {
    console: console,
    document: document,
    AudioContext: FakeAudioContext
  };
  sandbox.window = sandbox;
  vm.createContext(sandbox);
  vm.runInContext(EQ_SRC, sandbox, { filename: 'equalizer.js' });

  env.Equalizer = sandbox.Equalizer;
  env.el = { crossOrigin: '' };
  env.fireDoc = function (type) {
    const list = docListeners[type] || [];
    for (const fn of list.slice()) fn({ type: type });
  };
  env.filters = function () {
    return nodes.filter(function (n) { return n.kind === 'filter'; });
  };
  return env;
}

function gains10(value) {
  const out = [];
  for (let i = 0; i < 10; i++) out.push(value);
  return out.join(',');
}

/* ---------------------------------------------------------------------
   Тесты плеера
   --------------------------------------------------------------------- */

const tests = [];
function test(name, fn) { tests.push({ name: name, fn: fn }); }

test('Пустая очередь не возобновляет прошлый трек', async function () {
  const env = createPlayerEnv();
  env.player.setQueue([track('a')], 0);
  env.mediaCalls[0].resolve({ url: URL_A });
  await settle();
  env.player.setQueue([], 0);
  env.player.toggle();
  assert.strictEqual(env.player.getCurrent(), null);
  assert.strictEqual(env.player.getIndex(), -1);
  assert.strictEqual(env.mediaCalls.length, 1);
});

test('play до ошибки декодера не сбрасывает лимит ошибок', async function () {
  const env = createPlayerEnv();
  env.player.setQueue([track('a'), track('b'), track('c'), track('d')], 0);
  for (let i=0; i<3; i++) {
    env.mediaCalls[i].resolve({url:URL_A});
    await settle();
    env.audio.emitError();
    await settle();
  }
  assert.strictEqual(env.mediaCalls.length, 3);
  assert.strictEqual(env.state.values.playing, false);
});

test('P1: трек из списка будит эквалайзер в жесте и играет после ответа mediaUrl', async function () {
  const env = createPlayerEnv();
  const before = env.eq.resumeCalls;
  const A = track('a');

  env.player.setQueue([A], 0);

  assert.ok(env.eq.resumeCalls > before, 'resume() должен вызываться синхронно до await');
  assert.strictEqual(env.eq.attached, env.audio);
  assert.strictEqual(env.mediaCalls.length, 1);
  assert.strictEqual(env.audio.src, '');
  assert.strictEqual(env.audio.playCalls, 0);

  env.mediaCalls[0].resolve({ url: URL_A });
  await settle();

  assert.strictEqual(env.audio.src, URL_A);
  assert.strictEqual(env.audio.paused, false);
  assert.strictEqual(env.audio.playCalls, 1);
  assert.ok(env.elements.player.classList.contains('is-playing'));
  assert.strictEqual(env.state.values.playing, true);
});

test('P2: ответ mediaUrl от предыдущего трека не перебивает новый', async function () {
  const env = createPlayerEnv();
  env.player.setQueue([track('a'), track('b'), track('c')], 0);
  const callA = env.mediaCalls[0];

  env.player.playIndex(1);
  const callB = env.mediaCalls[1];
  assert.strictEqual(callB.fileId, 'b');

  callB.resolve({ url: URL_B });
  await settle();
  assert.strictEqual(env.audio.src, URL_B);

  callA.resolve({ url: URL_A });
  await settle();

  assert.strictEqual(env.audio.src, URL_B);
  assert.strictEqual(env.audio.playCalls, 1);
  assert.strictEqual(env.player.getIndex(), 1);
  assert.strictEqual(env.mediaCalls.length, 2);
});

test('P3: отказ play() от старого трека не пропускает новый', async function () {
  const env = createPlayerEnv();
  env.player.setQueue([track('a'), track('b'), track('c')], 0);
  env.audio.nextPlays.push('defer');

  env.mediaCalls[0].resolve({ url: URL_A });
  await settle();
  assert.strictEqual(env.audio.pendingPlays.length, 1);

  env.player.playIndex(1);
  const callB = env.mediaCalls[1];

  env.audio.pendingPlays[0].reject({ name: 'NotSupportedError' });
  await settle();

  assert.strictEqual(env.mediaCalls.length, 2, 'не должно быть перехода к c');
  assert.strictEqual(env.player.getIndex(), 1);
  assert.strictEqual(env.toasts.length, 0);

  callB.resolve({ url: URL_B });
  await settle();
  assert.strictEqual(env.audio.src, URL_B);
  assert.strictEqual(env.audio.paused, false);
});

test('P4: error от старого источника во время загрузки нового игнорируется', async function () {
  const env = createPlayerEnv();
  env.player.setQueue([track('a'), track('b'), track('c')], 0);

  env.mediaCalls[0].resolve({ url: URL_A });
  await settle();
  assert.strictEqual(env.audio.paused, false);

  env.player.playIndex(1);
  assert.strictEqual(env.mediaCalls.length, 2);

  env.audio.emitError();
  await settle();

  assert.strictEqual(env.mediaCalls.length, 2);
  assert.strictEqual(env.player.getIndex(), 1);
  assert.strictEqual(env.toasts.length, 0);

  env.mediaCalls[1].resolve({ url: URL_B });
  await settle();
  assert.strictEqual(env.audio.src, URL_B);
  assert.strictEqual(env.audio.paused, false);
});

test('P5: ошибка текущего источника переводит на следующий трек', async function () {
  const env = createPlayerEnv();
  env.player.setQueue([track('a'), track('b')], 0);
  env.mediaCalls[0].resolve({ url: URL_A });
  await settle();

  env.audio.emitError();
  await settle();

  assert.strictEqual(env.toasts.length, 1);
  assert.strictEqual(env.toasts[0].text, 'player.unavailable');
  assert.strictEqual(env.mediaCalls.length, 2);
  assert.strictEqual(env.mediaCalls[1].fileId, 'b');
  assert.strictEqual(env.player.getIndex(), 1);

  env.mediaCalls[1].resolve({ url: URL_B });
  await settle();
  assert.strictEqual(env.audio.src, URL_B);
  assert.strictEqual(env.audio.paused, false);
});

test('P6: error и отказ play() по одному сбою не пропускают два трека', async function () {
  const env = createPlayerEnv();
  env.player.setQueue([track('a'), track('b'), track('c')], 0);
  env.audio.nextPlays.push('defer');

  env.mediaCalls[0].resolve({ url: URL_A });
  await settle();
  const pendingA = env.audio.pendingPlays[0];

  env.audio.emitError();
  await settle();
  assert.strictEqual(env.mediaCalls.length, 2);
  assert.strictEqual(env.mediaCalls[1].fileId, 'b');

  pendingA.reject({ name: 'NotSupportedError' });
  await settle();
  assert.strictEqual(env.mediaCalls.length, 2, 'b не должен пропускаться дважды');
  assert.strictEqual(env.toasts.length, 1);

  env.mediaCalls[1].resolve({ url: URL_B });
  await settle();
  assert.strictEqual(env.audio.src, URL_B);
  assert.strictEqual(env.audio.paused, false);
});

test('P7: серия ошибок останавливается на третьей и не сыплет тостами', async function () {
  const env = createPlayerEnv();
  env.player.setQueue([track('a'), track('b'), track('c'), track('d')], 0);

  env.mediaCalls[0].reject({ code: 'network' });
  await settle();
  assert.strictEqual(env.mediaCalls.length, 2);
  assert.strictEqual(env.mediaCalls[1].fileId, 'b');
  assert.strictEqual(env.toasts.length, 1);
  assert.strictEqual(env.toasts[0].text, 'error.network');

  env.mediaCalls[1].reject({ code: 'network' });
  await settle();
  assert.strictEqual(env.mediaCalls.length, 3);
  assert.strictEqual(env.mediaCalls[2].fileId, 'c');
  assert.strictEqual(env.toasts.length, 1);

  env.mediaCalls[2].reject({ code: 'network' });
  await settle();
  assert.strictEqual(env.mediaCalls.length, 3, 'четвёртый трек уже не запрашивается');
  assert.strictEqual(env.toasts.length, 2);
  assert.strictEqual(env.toasts[1].text, 'player.queueUnavailable');
  assert.strictEqual(env.audio.paused, true);
  assert.strictEqual(env.audio.src, '');
});

test('P8: NotAllowedError не роняет трек, а повторный клик чинит автозапуск', async function () {
  const env = createPlayerEnv();
  env.player.setQueue([track('a')], 0);
  env.audio.nextPlays.push('notallowed', 'notallowed', 'ok');

  env.mediaCalls[0].resolve({ url: URL_A });
  await settle();

  assert.strictEqual(env.audio.paused, true);
  assert.strictEqual(env.toasts.length, 1);
  assert.strictEqual(env.toasts[0].text, 'player.autoplayBlocked');
  assert.strictEqual(env.mediaCalls.length, 1);

  env.player.toggle();
  await settle();
  assert.strictEqual(env.toasts.length, 2);
  assert.strictEqual(env.audio.paused, true);

  env.player.toggle();
  await settle();
  assert.strictEqual(env.toasts.length, 2, 'успешный запуск не должен добавлять тост');
  assert.strictEqual(env.audio.paused, false);
  assert.strictEqual(env.audio.playCalls, 3);
  assert.strictEqual(env.audio.src, URL_A);
});

test('P9: AbortError при play() — не запрет автозапуска и не ошибка', async function () {
  const env = createPlayerEnv();
  env.player.setQueue([track('a')], 0);
  env.audio.nextPlays.push('abort', 'ok');

  env.mediaCalls[0].resolve({ url: URL_A });
  await settle();

  assert.strictEqual(env.toasts.length, 0);
  assert.strictEqual(env.audio.paused, true);
  assert.strictEqual(env.mediaCalls.length, 1);
  assert.strictEqual(env.player.getIndex(), 0);

  env.player.toggle();
  await settle();
  assert.strictEqual(env.audio.paused, false);
  assert.strictEqual(env.audio.playCalls, 2);
  assert.strictEqual(env.toasts.length, 0);
});

test('P10: stop() отменяет отложенный mediaUrl, а play после stop перезагружает трек', async function () {
  const env = createPlayerEnv();
  env.player.setQueue([track('a')], 0);

  env.player.stop();
  env.mediaCalls[0].resolve({ url: URL_A });
  await settle();

  assert.strictEqual(env.audio.playCalls, 0);
  assert.strictEqual(env.audio.src, '');
  assert.strictEqual(env.audio.paused, true);

  env.player.toggle();
  assert.strictEqual(env.mediaCalls.length, 2);
  assert.strictEqual(env.mediaCalls[1].fileId, 'a');

  env.mediaCalls[1].resolve({ url: URL_A });
  await settle();
  assert.strictEqual(env.audio.src, URL_A);
  assert.strictEqual(env.audio.paused, false);
  assert.strictEqual(env.toasts.length, 0);
});

test('P11: ограниченный трек в середине альбома пропускается без запроса и без расхода failStreak', async function () {
  const env = createPlayerEnv();
  const G0 = track('g0');
  const R = track('r1', { isRestricted: true });
  const G2 = track('g2');

  env.player.setQueue([G0, R, G2], 0);
  env.mediaCalls[0].resolve({ url: URL_G0 });
  await settle();
  assert.strictEqual(env.audio.paused, false);

  env.player.playIndex(1);

  assert.strictEqual(env.mediaCalls.length, 2, 'ограниченный трек не запрашивается у сервера');
  assert.strictEqual(env.mediaCalls[1].fileId, 'g2');
  assert.strictEqual(env.toasts.length, 1);
  assert.strictEqual(env.toasts[0].text, 'track.restricted');
  assert.strictEqual(env.audio.paused, true, 'старый трек должен быть заглушён');

  env.mediaCalls[1].resolve({ url: URL_G2 });
  await settle();
  assert.strictEqual(env.audio.src, URL_G2);
  assert.strictEqual(env.audio.paused, false);
  assert.strictEqual(env.player.getIndex(), 2);
});

test('P12: ручной клик по ограниченному последнему треку переходит на первый, а не останавливает плеер', async function () {
  const env = createPlayerEnv();
  const G0 = track('g0');
  const R = track('r1', { isRestricted: true });

  env.player.setQueue([G0, R], 0);
  env.mediaCalls[0].resolve({ url: URL_G0 });
  await settle();

  env.player.playIndex(1);

  assert.strictEqual(env.mediaCalls.length, 2);
  assert.strictEqual(env.mediaCalls[1].fileId, 'g0');
  assert.strictEqual(env.player.getIndex(), 0);
  assert.strictEqual(env.toasts[0].text, 'track.restricted');

  env.mediaCalls[1].resolve({ url: URL_G0 });
  await settle();
  assert.strictEqual(env.audio.paused, false);
});

test('P13: автопереход на ограниченный последний трек при repeat=off останавливается', async function () {
  const env = createPlayerEnv();
  const G0 = track('g0');
  const R = track('r1', { isRestricted: true });

  env.player.setQueue([G0, R], 0);
  env.mediaCalls[0].resolve({ url: URL_G0 });
  await settle();

  env.audio.emit('ended');
  await settle();

  assert.strictEqual(env.mediaCalls.length, 1);
  assert.strictEqual(env.toasts.length, 1);
  assert.strictEqual(env.toasts[0].text, 'track.restricted');
  assert.strictEqual(env.audio.paused, true);
  assert.strictEqual(env.audio.src, '');
});

test('P14: очередь только из ограниченных треков останавливается без бесконечного цикла', async function () {
  const env = createPlayerEnv();
  env.player.setQueue([track('r1', { isRestricted: true }), track('r2', { isRestricted: true })], 0);

  assert.strictEqual(env.mediaCalls.length, 0);
  assert.strictEqual(env.toasts.length, 1);
  assert.strictEqual(env.toasts[0].text, 'track.restricted');
  assert.strictEqual(env.audio.paused, true);
});

test('P15: error без MediaError (пустой src после load()) не пропускает трек', async function () {
  const env = createPlayerEnv();
  env.player.setQueue([track('a'), track('b')], 0);
  env.mediaCalls[0].resolve({ url: URL_A });
  await settle();

  env.audio.error = null;
  env.audio.emit('error');
  await settle();

  assert.strictEqual(env.mediaCalls.length, 1);
  assert.strictEqual(env.player.getIndex(), 0);
  assert.strictEqual(env.toasts.length, 0);
  assert.strictEqual(env.audio.paused, false);
});

test('P16: repeat=one не зацикливает упавший или ограниченный трек', async function () {
  const env = createPlayerEnv();
  env.player.setQueue([track('a'), track('r', { isRestricted: true }), track('c')], 0);
  env.player.setRepeat('one');

  env.mediaCalls[0].reject({ code: 'network' });
  await settle();

  assert.strictEqual(env.mediaCalls.length, 2, 'после ошибки переход, а не повтор');
  assert.strictEqual(env.mediaCalls[1].fileId, 'c', 'ограниченный пропущен');
  assert.strictEqual(env.player.getIndex(), 2);

  env.mediaCalls[1].resolve({ url: 'http://127.0.0.1:7777/media/c.mp3' });
  await settle();
  assert.strictEqual(env.audio.paused, false);
});

test('P17: серия restricted перед доступным треком не пропускает доступный', async function () {
  const env = createPlayerEnv();
  const R1 = track('r1', { isRestricted: true });
  const R2 = track('r2', { isRestricted: true });
  const R3 = track('r3', { isRestricted: true });
  const G = track('g');
  // 3 ограниченных подряд, затем живой: счётчик ограниченных не должен
  // дорваться до queue.length раньше, чем очередь дойдёт до G.
  env.player.setQueue([R1, R2, R3, G], 0);

  assert.strictEqual(env.mediaCalls.length, 1, 'первый запрос — за живой G');
  assert.strictEqual(env.mediaCalls[0].fileId, 'g');
  assert.strictEqual(env.player.getIndex(), 3);
  assert.strictEqual(env.toasts.length, 1, 'один предупредительный тост за серию');
  assert.strictEqual(env.toasts[0].text, 'track.restricted');

  env.mediaCalls[0].resolve({ url: URL_G0 });
  await settle();
  assert.strictEqual(env.audio.src, URL_G0);
  assert.strictEqual(env.audio.paused, false);
  assert.strictEqual(env.player.getIndex(), 3, 'доступный трек после серии играет');
});

test('P18: кнопка загрузки на кэшированном треке повторно отправляет в очередь (экспорт из кэша)', async function () {
  const env = createPlayerEnv();
  const C = track('cached', { isCached: true });
  env.player.setQueue([C], 0);
  env.mediaCalls[0].resolve({ url: URL_A });
  await settle();
  assert.strictEqual(env.audio.paused, false);

  env.elements['pl-download'].click();
  assert.strictEqual(env.downloadCalls.length, 1, 'кэшированный трек всё равно уходит в очередь');
  assert.strictEqual(env.downloadCalls[0].tracks[0].fileId, 'cached');

  env.downloadCalls[0].resolve({ accepted: true });
  await settle();
  assert.strictEqual(env.toasts.length, 1);
  assert.strictEqual(env.toasts[0].text, 'toast.downloadQueued');
});

test('P19: кнопка загрузки на ограниченном треке не зовёт сервер', async function () {
  const env = createPlayerEnv();
  // Пустой после пропуска плеер отключает кнопку скачивания.
  env.player.setQueue([track('r', { isRestricted: true })], 0);

  env.elements['pl-download'].click();
  await settle();

  assert.strictEqual(env.downloadCalls.length, 0, 'ограниченный трек не уходит в очередь');
  assert.strictEqual(env.elements['pl-download'].disabled, true);
  assert.strictEqual(env.player.getCurrent(), null);
  assert.strictEqual(env.toasts.length, 1);
  assert.strictEqual(env.toasts[0].text, 'track.restricted');
});

test('P20: accepted=false → «нечего скачивать», отказ моста — ошибка', async function () {
  const env = createPlayerEnv();
  const G = track('g');
  env.player.setQueue([G], 0);
  env.mediaCalls[0].resolve({ url: URL_G0 });
  await settle();

  env.elements['pl-download'].click();
  env.downloadCalls[0].resolve({ accepted: 0 });
  await settle();
  assert.strictEqual(env.toasts.length, 1);
  assert.strictEqual(env.toasts[0].text, 'toast.nothingToDownload');
  assert.strictEqual(env.toasts[0].kind, 'info');

  env.elements['pl-download'].click();
  env.downloadCalls[1].reject({ code: 'network' });
  await settle();
  assert.strictEqual(env.toasts.length, 2);
  assert.strictEqual(env.toasts[1].text, 'error.network');
  assert.strictEqual(env.toasts[1].kind, 'error');
});

/* ---------------------------------------------------------------------
   Тесты эквалайзера
   --------------------------------------------------------------------- */

test('E1: эквалайзер строит граф, выключается в обход и включается обратно', async function () {
  const env = createEqEnv();
  env.Equalizer.attach(env.el);
  assert.strictEqual(env.el.crossOrigin, 'anonymous');

  env.Equalizer.configure({
    equalizerEnabled: true,
    equalizerBands: '1,2,3,4,5,6,7,8,9,10',
    equalizerPreamp: 3
  });

  assert.strictEqual(env.ctxs.length, 1);
  const ctx = env.ctxs[0];
  const filters = env.filters();
  assert.strictEqual(filters.length, 10);
  assert.ok(ctx.source.outputs.has(ctx.preamp));
  assert.strictEqual(ctx.source.outputs.size, 1);
  assert.ok(Math.abs(ctx.preamp.gain.value - Math.pow(10, 3 / 20)) < 1e-9);
  assert.ok(ctx.preamp.outputs.has(filters[0]));
  for (let i = 0; i < 10; i++) {
    assert.strictEqual(filters[i].type, 'peaking');
    assert.strictEqual(filters[i].gain.value, i + 1);
    assert.ok(Math.abs(filters[i].Q.value - 1.4) < 1e-9);
    if (i < 9) assert.ok(filters[i].outputs.has(filters[i + 1]));
  }
  assert.ok(filters[9].outputs.has(ctx.destination));
  assert.strictEqual(env.Equalizer.isActive(), true);

  env.Equalizer.configure({ equalizerEnabled: false });
  assert.strictEqual(ctx.source.outputs.size, 1);
  assert.ok(ctx.source.outputs.has(ctx.destination));
  assert.strictEqual(env.Equalizer.isActive(), false);

  env.Equalizer.configure({
    equalizerEnabled: true,
    equalizerBands: '-2,-2,-2,-2,-2,-2,-2,-2,-2,-2',
    equalizerPreamp: -4
  });
  assert.ok(ctx.source.outputs.has(ctx.preamp));
  assert.strictEqual(ctx.source.outputs.size, 1);
  assert.ok(Math.abs(ctx.preamp.gain.value - Math.pow(10, -4 / 20)) < 1e-9);
  assert.strictEqual(env.filters()[0].gain.value, -2);
  assert.strictEqual(env.Equalizer.isActive(), true);
});

test('E2: сбой построения после createMediaElementSource не оставляет тишину', async function () {
  const env = createEqEnv();
  env.Equalizer.attach(env.el);

  env.nextOptions = { failGain: true };
  env.Equalizer.configure({ equalizerEnabled: true, equalizerBands: gains10(0) });

  assert.strictEqual(env.ctxs.length, 1);
  const ctx = env.ctxs[0];
  assert.ok(ctx.source, 'source уже создан');
  assert.ok(ctx.source.outputs.has(ctx.destination), 'звук должен идти в обход');
  assert.strictEqual(env.Equalizer.isActive(), false);

  env.Equalizer.configure({ equalizerEnabled: true, equalizerBands: gains10(4) });
  assert.strictEqual(env.ctxs.length, 1, 'второй контекст не создаётся');
  assert.ok(ctx.source.outputs.has(ctx.destination));
  assert.strictEqual(env.Equalizer.isActive(), false);
});

test('E3: сбой на фильтрах тоже уводит звук в обход', async function () {
  const env = createEqEnv();
  env.Equalizer.attach(env.el);
  env.nextOptions = { failFilterAt: 3 };

  env.Equalizer.configure({ equalizerEnabled: true, equalizerBands: gains10(0) });

  const ctx = env.ctxs[0];
  assert.ok(ctx.source.outputs.has(ctx.destination));
  assert.strictEqual(env.Equalizer.isActive(), false);
});

test('E4: сбой AudioContext/createMediaElementSource не вечный приговор — следующий configure восстанавливает', async function () {
  const env = createEqEnv();
  env.Equalizer.attach(env.el);

  env.nextOptions = { failCtor: true };
  env.Equalizer.configure({ equalizerEnabled: true, equalizerBands: gains10(0) });
  assert.strictEqual(env.ctxs.length, 0);
  assert.strictEqual(env.Equalizer.isActive(), false);

  env.Equalizer.configure({ equalizerEnabled: true, equalizerBands: gains10(0) });
  assert.strictEqual(env.ctxs.length, 1);
  assert.strictEqual(env.Equalizer.isActive(), true);

  const env2 = createEqEnv();
  env2.Equalizer.attach(env2.el);
  env2.failSourceNext = true;
  env2.Equalizer.configure({ equalizerEnabled: true, equalizerBands: gains10(0) });
  assert.strictEqual(env2.ctxs.length, 1);
  assert.strictEqual(env2.ctxs[0].closed, true, 'неудачный контекст закрывается');
  assert.strictEqual(env2.Equalizer.isActive(), false);

  env2.Equalizer.configure({ equalizerEnabled: true, equalizerBands: gains10(0) });
  assert.strictEqual(env2.ctxs.length, 2);
  assert.strictEqual(env2.Equalizer.isActive(), true);
});

test('E5: configure до attach и пробуждение контекста жестом', async function () {
  const env = createEqEnv();
  env.allowResume = false;

  env.Equalizer.configure({ equalizerEnabled: true, equalizerBands: gains10(0) });
  assert.strictEqual(env.ctxs.length, 0, 'без audio-элемента граф не строится');

  env.Equalizer.attach(env.el);
  assert.strictEqual(env.ctxs.length, 1);
  const ctx = env.ctxs[0];
  assert.strictEqual(ctx.state, 'suspended');
  assert.ok(ctx.resumeCalls >= 1, 'resume пытались вызвать');

  env.allowResume = true;
  env.fireDoc('pointerdown');
  assert.strictEqual(ctx.state, 'running');
  assert.strictEqual(env.Equalizer.isActive(), true);
});

test('E6: выключенный эквалайзер (обход) всё равно будит уснувший контекст', async function () {
  const env = createEqEnv();
  env.allowResume = false;
  env.Equalizer.attach(env.el);
  env.Equalizer.configure({ equalizerEnabled: true, equalizerBands: gains10(0) });
  const ctx = env.ctxs[0];
  assert.strictEqual(ctx.state, 'suspended');

  env.Equalizer.configure({ equalizerEnabled: false });
  assert.ok(ctx.source.outputs.has(ctx.destination));
  assert.strictEqual(ctx.source.outputs.size, 1);
  assert.strictEqual(ctx.state, 'suspended');

  env.allowResume = true;
  env.fireDoc('touchstart');
  assert.strictEqual(ctx.state, 'running');
  assert.ok(ctx.source.outputs.has(ctx.destination));
});

test('E7: ошибка apply() не оставляет источник отключённым', async function () {
  const env = createEqEnv();
  env.Equalizer.attach(env.el);
  env.Equalizer.configure({ equalizerEnabled: true, equalizerBands: gains10(0) });
  const ctx = env.ctxs[0];
  assert.ok(ctx.source.outputs.has(ctx.preamp));

  ctx.source.failConnect = 1; // первый connect(preamp) в apply упадёт
  env.Equalizer.configure({ equalizerEnabled: true, equalizerBands: gains10(5) });

  assert.ok(ctx.source.outputs.has(ctx.destination));
  assert.strictEqual(ctx.source.outputs.size, 1);
  assert.strictEqual(env.Equalizer.isActive(), false);

  env.Equalizer.configure({ equalizerEnabled: true, equalizerBands: gains10(6) });
  assert.ok(ctx.source.outputs.has(ctx.destination));
});

test('E8: resume() будит interrupted и не трогает running', async function () {
  const env = createEqEnv();
  env.Equalizer.attach(env.el);
  env.Equalizer.configure({ equalizerEnabled: true, equalizerBands: gains10(0) });
  const ctx = env.ctxs[0];
  ctx.state = 'interrupted';

  env.allowResume = true;
  env.Equalizer.resume();
  assert.strictEqual(ctx.state, 'running');

  const calls = ctx.resumeCalls;
  env.Equalizer.resume();
  assert.strictEqual(ctx.resumeCalls, calls, 'running-контекст лишний раз не будим');
});

test('E9: разбор полос, ограничение ±12 дБ и patchForGains', async function () {
  const env = createEqEnv();
  env.Equalizer.attach(env.el);
  env.Equalizer.configure({
    equalizerEnabled: true,
    equalizerBands: '20,-20,abc,5',
    equalizerPreamp: 99
  });

  const ctx = env.ctxs[0];
  const gains = JSON.parse(JSON.stringify(env.Equalizer.currentGains()));
  assert.deepStrictEqual(gains, [12, -12, 0, 5, 0, 0, 0, 0, 0, 0]);
  assert.ok(Math.abs(ctx.preamp.gain.value - Math.pow(10, 12 / 20)) < 1e-9);

  const patch = env.Equalizer.patchForGains([99, -99, 'x']);
  assert.strictEqual(patch.equalizerPreset, 'custom');
  assert.strictEqual(patch.equalizerBands, '12,-12,0,0,0,0,0,0,0,0');
});

/* ---------------------------------------------------------------------
   Запуск
   --------------------------------------------------------------------- */

(async function main() {
  let passed = 0;
  let failed = 0;
  for (const t of tests) {
    try {
      await t.fn();
      console.log('ok   ' + t.name);
      passed++;
    } catch (e) {
      console.error('FAIL ' + t.name);
      console.error(e && e.stack ? e.stack : e);
      failed++;
    }
  }
  console.log('\n' + passed + ' passed, ' + failed + ' failed, ' + tests.length + ' total');
  process.exit(failed ? 1 : 0);
})();
