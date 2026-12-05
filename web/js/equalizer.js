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
   MediaServer отвечает Access-Control-Allow-Origin: *.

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
  var broken = false;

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

  /// Применить текущее состояние к графу. Вызывается на каждое изменение.
  function apply() {
    if (!ctx || !source) return;

    try {
      source.disconnect();

      if (!enabled) {
        // Настоящий обход, а не «все полосы в ноль»: так выключенный
        // эквалайзер не тратит процессор на десятикратную фильтрацию.
        source.connect(ctx.destination);
        return;
      }

      preamp.gain.value = Math.pow(10, clamp(preampDb, MIN_DB, MAX_DB) / 20);

      source.connect(preamp);

      var prev = preamp;
      for (var i = 0; i < filters.length; i++) {
        filters[i].gain.value = clamp(gains[i], MIN_DB, MAX_DB);
        prev.connect(filters[i]);
        prev = filters[i];
      }

      prev.connect(ctx.destination);
    } catch (e) {
      // Граф мог быть уже разобран — не роняем воспроизведение.
      broken = true;
    }
  }

  /// Построить граф один раз. Возвращает true, если всё удалось.
  function build() {
    if (ctx) return true;
    if (broken || !isSupported() || !audioEl) return false;

    try {
      var Ctor = global.AudioContext || global.webkitAudioContext;
      ctx = new Ctor();

      source = ctx.createMediaElementSource(audioEl);

      preamp = ctx.createGain();
      preamp.gain.value = 1;

      filters = [];
      for (var i = 0; i < BANDS.length; i++) {
        var f = ctx.createBiquadFilter();
        f.type = 'peaking';
        f.frequency.value = BANDS[i];
        // Q ≈ 1.4 — соседние полосы перекрываются, но не «съедают» друг
        // друга; при большем Q эквалайзер звучит как набор узких пиков.
        f.Q.value = 1.4;
        f.gain.value = 0;
        filters.push(f);
      }

      apply();
      return true;
    } catch (e) {
      // Не смогли — значит элемент остаётся в обычном режиме. Это важно:
      // после createMediaElementSource звук идёт ТОЛЬКО через граф, и если
      // упасть после него, будет тишина. Поэтому сбрасываем всё, что успели.
      broken = true;
      ctx = null;
      source = null;
      preamp = null;
      filters = [];
      return false;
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
    },

    /// Применить настройки из settings.json.
    configure: function (settings) {
      var s = settings || {};

      enabled = !!s.equalizerEnabled;
      preampDb = clamp(s.equalizerPreamp, MIN_DB, MAX_DB);
      gains = parseGains(s.equalizerBands);

      if (!enabled) {
        apply();
        return;
      }

      // Строим лениво: пока эквалайзер выключен, AudioContext не нужен.
      if (build()) {
        // Контекст мог быть создан до жеста пользователя и «спать».
        if (ctx.state === 'suspended') {
          ctx.resume().catch(function () {});
        }
        apply();
      }
    },

    /// Пользователь нажал play — самое время разбудить контекст.
    resume: function () {
      if (ctx && ctx.state === 'suspended') {
        ctx.resume().catch(function () {});
      }
    },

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
