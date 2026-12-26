/* =====================================================================
   equalizer.js — эквалайзер поверх <audio>.

   Как это работает: элемент <audio> один раз подключается к Web Audio
   (createMediaElementSource), дальше сигнал идёт через предусилитель и
   10 полос (BiquadFilter peaking) в выход. Порядок важен: source можно
   создать только один раз за жизнь элемента, а повторный вызов бросает
   InvalidStateError.

   Почему звук берётся через локальный сервер: у страницы origin
   https://mmmm.local, у потока — http://127.0.0.1:<порт>. Для обычного
   <audio> это неважно, но Web Audio с cross-origin источником без CORS
   даёт не ошибку, а тишину. Поэтому audio.crossOrigin = 'anonymous', а
   MediaServer разрешает origin приложения.

   Если Web Audio недоступен или что-то пошло не так, модуль молча
   отключается: тишина вместо музыки — худший из возможных исходов.
   ===================================================================== */

(function (global) {
  'use strict';

  // Октавная сетка: 10 полос — столько же, сколько в плеерах на десктопе.
  var BANDS = [31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];

  // Пресеты. Значения в дБ; подобраны на слух, не «наукой», но узнаваемо.
  var PRESETS = {
    flat: [0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
    rock: [5, 4, 2, 0, -1, -1, 0, 2, 4, 4],
    pop: [-1, 0, 2, 4, 4, 2, 0, -1, -1, -1],
    jazz: [4, 3, 1, 2, -1, -1, 0, 1, 3, 4],
    classical: [4, 3, 2, 1, -1, -1, 0, 2, 3, 4],
    bass: [8, 7, 5, 3, 1, 0, 0, 0, 0, 0],
    vocal: [-2, -1, 0, 2, 4, 5, 4, 2, 0, -1],
    electronic: [5, 4, 2, 0, -2, -1, 1, 2, 4, 5]
  };

  var MIN_DB = -12;
  var MAX_DB = 12;

  var ctx = null;
  var source = null;
  var preamp = null;
  var filters = [];
  var audioEl = null;

  var enabled = false;
  var preampDb = 0;
  var gains = PRESETS.flat.slice();

  // Граф эквалайзера сломан — работаем в обход, но элемент не оставляем
  // без выхода. captured — элемент уже забран createMediaElementSource,
  // вернуть его в «обычный режим» больше нельзя.
  var broken = false;
  var captured = false;
  var resumeBound = false;

  function clamp(v, lo, hi) {
    v = Number(v);
    if (!isFinite(v)) return 0;
    return Math.max(lo, Math.min(hi, v));
  }

  function isSupported() {
    return !!(global.AudioContext || global.webkitAudioContext);
  }

  /// Разбор строки "0,2,-3,..." из настроек. Длина приводится к BANDS.
  function parseGains(raw) {
    var out = PRESETS.flat.slice();

    if (typeof raw !== 'string' || !raw) return out;

    var parts = raw.split(',');
    for (var i = 0; i < out.length; i++) {
      if (i >= parts.length) break;
      out[i] = clamp(parseFloat(parts[i]), MIN_DB, MAX_DB);
    }

    return out;
  }

  function gainsToString(list) {
    var parts = [];
    for (var i = 0; i < list.length; i++) parts.push(String(list[i]));
    return parts.join(',');
  }

  function dbToGain(db) {
    return Math.pow(10, clamp(db, MIN_DB, MAX_DB) / 20);
  }

  // При отказе фильтра оставляем источник подключённым к выходу.
  function connectBypass() {
    if (!ctx || !source) return false;
    try { source.disconnect(); } catch (e) { /* ещё не был подключён */ }
    try {
      source.connect(ctx.destination);
      return true;
    } catch (e) {
      return false;
    }
  }

  /// Применить текущее состояние к графу. Вызывается на каждое изменение.
  function apply() {
    if (!ctx || !source) return;

    try {
      source.disconnect();
    } catch (e) {
      // disconnect() без аргументов в старых WebView мог бросить, если
      // связей ещё нет. Это не повод оставаться без звука.
    }

    if (!enabled || broken) {
      // Настоящий обход, а не «все полосы в ноль»: так выключенный
      // эквалайзер не тратит процессор на десятикратную фильтрацию.
      try {
        source.connect(ctx.destination);
      } catch (e) {
        broken = true;
      }
      return;
    }

    try {
      preamp.gain.value = dbToGain(preampDb);

      source.connect(preamp);

      var prev = preamp;
      for (var i = 0; i < filters.length; i++) {
        filters[i].gain.value = clamp(gains[i], MIN_DB, MAX_DB);
        prev.connect(filters[i]);
        prev = filters[i];
      }

      prev.connect(ctx.destination);
    } catch (e) {
      // Источник уже отключён от preamp — без обхода была бы тишина.
      broken = true;
      connectBypass();
    }
  }

  /// Построить граф один раз. Возвращает true, если source готов.
  function build() {
    if (ctx && source) return true;
    if (broken || captured || !isSupported() || !audioEl) return false;

    var Ctor = global.AudioContext || global.webkitAudioContext;
    var localCtx;
    try {
      localCtx = new Ctor();
    } catch (e) {
      // Контекст мог не создаться до жеста или упереться в лимит —
      // не помечаем модуль сломанным, попробуем на следующем запуске.
      return false;
    }

    var localSource;
    try {
      localSource = localCtx.createMediaElementSource(audioEl);
    } catch (e) {
      // Элемент не забрали — обычное воспроизведение не пострадало.
      // Контекст закрываем, чтобы не копить их при повторных попытках.
      try { localCtx.close(); } catch (e2) { /* уже закрыт */ }
      return false;
    }

    // С этого момента элемент отдаёт звук ТОЛЬКО через граф этого контекста.
    captured = true;
    ctx = localCtx;
    source = localSource;
    preamp = null;
    filters = [];

    try {
      preamp = ctx.createGain();
      preamp.gain.value = 1;

      var list = [];
      for (var i = 0; i < BANDS.length; i++) {
        var f = ctx.createBiquadFilter();
        f.type = 'peaking';
        f.frequency.value = BANDS[i];
        // Q ≈ 1.4 — соседние полосы перекрываются, но не «съедают» друг
        // друга; при большем Q эквалайзер звучит как набор узких пиков.
        f.Q.value = 1.4;
        f.gain.value = 0;
        list.push(f);
      }
      filters = list;
    } catch (e) {
      // Упали после createMediaElementSource: просто сбросить переменные
      // нельзя — элемент остался бы без выхода. Прокидываем source прямо
      // в destination, чтобы музыка играла без эквалайзера.
      broken = true;
      preamp = null;
      filters = [];
      connectBypass();
      return false;
    }

    apply();
    return true;
  }

  /// Разбудить контекст. Вызывать синхронно из пользовательского жеста:
  /// AudioContext, созданный до клика, стартует suspended, и без resume
  /// весь звук через граф остаётся тишиной.
  function resume() {
    if (!audioEl) return;
    if (enabled && !broken && !(ctx && source)) build();
    if (!ctx || ctx.state === 'running' || ctx.state === 'closed') return;
    if (typeof ctx.resume !== 'function') return;
    try {
      var p = ctx.resume();
      if (p && typeof p.catch === 'function') p.catch(function () {});
    } catch (e) {
      // Старый WebView — молча живём дальше.
    }
  }

  /// Любой жест на странице — шанс разбудить уснувший контекст.
  function bindUnlock() {
    if (resumeBound || !global.document || typeof global.document.addEventListener !== 'function') return;
    resumeBound = true;
    var names = ['pointerdown', 'touchstart', 'mousedown', 'keydown'];
    for (var i = 0; i < names.length; i++) {
      try {
        global.document.addEventListener(names[i], resume, true);
      } catch (e) { /* нет такого события — не страшно */ }
    }
  }

  var api = {
    bands: function () { return BANDS.slice(); },
    minDb: MIN_DB,
    maxDb: MAX_DB,
    presetNames: function () { return Object.keys(PRESETS); },
    presetGains: function (name) {
      return (PRESETS[name] || PRESETS.flat).slice();
    },

    /// Подключить элемент. Вызывается один раз из плеера.
    attach: function (el) {
      if (!el || audioEl) return;
      audioEl = el;

      // crossOrigin ОБЯЗАН стоять до первого src, иначе браузер уже
      // загрузил поток как «грязный» и Web Audio его не примет.
      try {
        el.crossOrigin = 'anonymous';
      } catch (e) {
        // Очень старый WebView — тогда просто не будет эквалайзера.
      }

      bindUnlock();

      // configure() могли вызвать раньше attach() — догоняем построение.
      if (enabled) {
        build();
        resume();
      }
    },

    /// Применить настройки из settings.json.
    configure: function (settings) {
      var s = settings || {};

      enabled = !!s.equalizerEnabled;
      preampDb = clamp(s.equalizerPreamp, MIN_DB, MAX_DB);
      gains = parseGains(s.equalizerBands);

      if (!enabled) {
        apply();
        if (ctx && source) resume();
        return;
      }

      // Строим лениво: пока эквалайзер выключен, AudioContext не нужен.
      // Свежепостроенный граф уже применён внутри build(); повторный apply
      // нужен только при правке уже существующего графа.
      var hadGraph = !!(ctx && source);
      build();
      if (ctx && source) {
        resume();
        if (hadGraph) apply();
      }
    },

    /// Пользователь нажал play или трек выбрали из списка — самое время
    /// разбудить контекст. Если графа ещё нет, а эквалайзер включён,
    /// пробуем построить его заново (например, AudioContext не дался
    /// при старте до жеста).
    resume: resume,

    isActive: function () { return !!(enabled && ctx && source && !broken); },

    /// Текущие полосы — чтобы UI показал их в настройках.
    currentGains: function () { return gains.slice(); },

    /// Собрать патч для settings.set по действию пользователя.
    patchForGains: function (list) {
      var out = [];
      for (var i = 0; i < BANDS.length; i++) out.push(clamp(list[i], MIN_DB, MAX_DB));
      return { equalizerBands: gainsToString(out), equalizerPreset: 'custom' };
    }
  };

  global.Equalizer = api;
})(window);
