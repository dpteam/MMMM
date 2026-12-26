/* =====================================================================
   bridge.js — единственное место, которое знает, где мы запущены.

   Windows : window.chrome.webview.postMessage(json) + событие 'message'
   Android : window.MMMM.postMessage(json)           + window.__mmmmEvent(json)
   Браузер : мок-режим, все команды отвечают ошибкой 'unavailable',
             чтобы вёрстку можно было смотреть без сборки.

   Контракт (src/MMMM.Core/Ipc/BridgeContract.cs):
     запрос : { cmd, id, ...поля }
     ответ  : { id, ok: true, data } | { id, ok: false, error: { code, message } }
     событие: { event, data }
   ===================================================================== */

(function (global) {
  'use strict';

  var TIMEOUT_MS = 30000;

  var platform = 'mock';
  var post = null;
  var seq = 0;
  var pending = new Map();       // id -> { resolve, reject, timer }
  var listeners = {};            // event -> [handler]

  /* -------------------------------------------------------------------
     Платформа
     ------------------------------------------------------------------- */

  function detect() {
    try {
      if (global.chrome && global.chrome.webview &&
          typeof global.chrome.webview.postMessage === 'function') {
        return 'windows';
      }
      if (global.MMMM && typeof global.MMMM.postMessage === 'function') {
        return 'android';
      }
    } catch (e) {
      /* доступ к объектам хоста может бросить исключение — считаем моком */
    }
    return 'mock';
  }

  function bind() {
    platform = detect();

    if (platform === 'windows') {
      global.chrome.webview.addEventListener('message', function (e) {
        deliver(e.data);
      });
      post = function (json) {
        global.chrome.webview.postMessage(json);
      };
    } else if (platform === 'android') {
      post = function (json) {
        global.MMMM.postMessage(json);
      };
    }

    // Android-хост зовёт это имя; держим его всегда — так проще отлаживать.
    global.__mmmmEvent = deliver;
  }

  /* -------------------------------------------------------------------
     Приём сообщений
     ------------------------------------------------------------------- */

  function deliver(raw) {
    var msg = raw;
    if (typeof raw === 'string') {
      try {
        msg = JSON.parse(raw);
      } catch (e) {
        return; // битый JSON: молчим, ответа всё равно нет
      }
    }
    if (!msg || typeof msg !== 'object') return;

    if (msg.event) {
      emit(msg.event, msg.data);
      return;
    }

    if (msg.id == null) return;

    var p = pending.get(String(msg.id));
    if (!p) return; // ответ на уже истёкший запрос — тихо выбрасываем

    pending.delete(String(msg.id));
    clearTimeout(p.timer);

    if (msg.ok) {
      p.resolve(msg.data === undefined ? null : msg.data);
    } else {
      var err = msg.error || {};
      p.reject({
        code: err.code || 'unknown',
        message: err.message || ''
      });
    }
  }

  function emit(name, data) {
    var list = listeners[name];
    if (!list) return;
    for (var i = 0; i < list.length; i++) {
      try {
        list[i](data || {});
      } catch (e) {
        // Ошибка одного обработчика не должна ронять остальные события.
        if (global.console) global.console.error('bridge: handler failed', name, e);
      }
    }
  }

  /* -------------------------------------------------------------------
     Публичное API
     ------------------------------------------------------------------- */

  function send(cmd, params) {
    var id = 'r' + (++seq);

    return new Promise(function (resolve, reject) {
      if (platform === 'mock') {
        reject({ code: 'unavailable', message: 'Bridge is not available (opened in browser)' });
        return;
      }

      var timeout = cmd === 'app.pickFolder' ? 125000 : TIMEOUT_MS;
      var timer = setTimeout(function () {
        pending.delete(id);
        reject({ code: 'timeout', message: 'No response for ' + timeout + ' ms' });
      }, timeout);

      pending.set(id, { resolve: resolve, reject: reject, timer: timer });

      // Поля запроса лежат плоско: { cmd, id, keyword, limit, ... }
      var msg = { cmd: cmd, id: id };
      if (params && typeof params === 'object') {
        for (var k in params) {
          if (Object.prototype.hasOwnProperty.call(params, k)) msg[k] = params[k];
        }
      }
      // cmd/id не должны быть затёрты параметрами
      msg.cmd = cmd;
      msg.id = id;

      // Параметр с именем "id" или "cmd" молча затирается служебным полем —
      // и команда уходит с чужим значением. Именно так сломались плейлисты:
      // api.js присылал { id: "<playlistId>" }, а C# получал "r17". Такой
      // запрос теперь видно в консоли сразу, а не через полчаса поисков.
      if (params && (Object.prototype.hasOwnProperty.call(params, 'id')
        || Object.prototype.hasOwnProperty.call(params, 'cmd'))) {
        try {
          console.warn('bridge: параметр "id"/"cmd" затирается служебным полем в ' + cmd
            + '; переименуйте его (например, playlistId)');
        } catch (e) { /* консоль может быть недоступна */ }
      }

      try {
        post(JSON.stringify(msg));
      } catch (e) {
        clearTimeout(timer);
        pending.delete(id);
        reject({ code: 'unknown', message: String(e && e.message ? e.message : e) });
      }
    });
  }

  function on(eventName, handler) {
    if (typeof handler !== 'function') return function () {};
    if (!listeners[eventName]) listeners[eventName] = [];
    listeners[eventName].push(handler);
    return function () {
      var list = listeners[eventName];
      if (!list) return;
      var i = list.indexOf(handler);
      if (i >= 0) list.splice(i, 1);
    };
  }

  function ready() {
    // Android иногда вставляет объект чуть позже первого скрипта.
    if (platform === 'mock') {
      platform = detect();
      if (platform !== 'mock') bind();
    }
    return Promise.resolve({ platform: platform, protocol: 1 });
  }

  bind();

  global.bridge = {
    send: send,
    on: on,
    ready: ready,
    get platform() { return platform; },
    get isMock() { return platform === 'mock'; }
  };
})(window);
