/* =====================================================================
   state.js — состояние приложения. Никакого DOM: только данные и подписка.

   Этого достаточно, потому что экран один и перерисовка идёт целиком
   по view. Фреймворк здесь был бы лишним слоем между нами и WebView.
   ===================================================================== */

(function (global) {
  'use strict';

  var state = {
    view: 'genres',
    genre: null,          // { keyword, title }
    tracks: [],           // треки текущего экрана (для контекста)
    queue: [],
    currentIndex: -1,
    playing: false,
    volume: 0.8,
    shuffle: false,
    repeat: 'off',        // 'off' | 'all' | 'one'
    library: [],
    playlists: [],
    settings: {},
    downloads: [],
    searchQuery: '',
    online: true,
    app: null
  };

  var listeners = [];

  function subscribe(fn) {
    if (typeof fn !== 'function') return function () {};
    listeners.push(fn);
    return function () {
      var i = listeners.indexOf(fn);
      if (i >= 0) listeners.splice(i, 1);
    };
  }

  function notify(patch) {
    for (var i = 0; i < listeners.length; i++) {
      try {
        listeners[i](state, patch);
      } catch (e) {
        if (global.console) global.console.error('state: listener failed', e);
      }
    }
  }

  /* Патч применяется по одному полю и только если значение реально
     изменилось — иначе подписчики получат лавину пустых уведомлений. */
  function set(patch) {
    if (!patch) return state;
    var changed = false;
    for (var k in patch) {
      if (!Object.prototype.hasOwnProperty.call(patch, k)) continue;
      if (state[k] !== patch[k]) {
        state[k] = patch[k];
        changed = true;
      }
    }
    if (changed) notify(patch);
    return state;
  }

  function get() {
    return state;
  }

  /* Быстрая проверка «этот трек уже в библиотеке» без перебора DOM. */
  function isSaved(fileId) {
    if (!fileId) return false;
    for (var i = 0; i < state.library.length; i++) {
      if (state.library[i] && state.library[i].fileId === fileId) return true;
    }
    return false;
  }

  global.state = state;
  global.AppState = {
    subscribe: subscribe,
    set: set,
    get: get,
    isSaved: isSaved
  };
})(window);
