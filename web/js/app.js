/* =====================================================================
   app.js — инициализация, навигация, горячие клавиши, i18n.

   Порядок старта важен: сначала мост и app.info (иначе непонятно, живы ли
   мы вообще), потом настройки (тема и язык применяются до первого рендера),
   потом события и каталог. Ошибка на любом шаге показывает экран ошибки
   с кодом — не белый экран и не «Loading...».
   ===================================================================== */

(function (global) {
  'use strict';

  var api = global.api;
  var bridge = global.bridge;
  var AppState = global.AppState;
  var Player = global.Player;
  var UI = global.UI;

  var dict = {};          // плоский словарь: "nav.genres" -> "Жанры"
  var fallbackDict = {};  // ru — на случай дыр в переводе
  var lang = 'ru';
  var appInfo = null;

  var dlPatchQueued = false;
  var dlPatchTimer = 0;
  var dlNeedsRender = false;

  /* -------------------------------------------------------------------
     Демо-режим: открыли index.html в обычном браузере.

     Мост отвечает 'unavailable', поэтому вместо экрана ошибки показываем
     вёрстку на локальных данных. Это единственная причина существования
     этого блока — в собранном приложении он не включается.
     ------------------------------------------------------------------- */

  var demo = false;

  var DEMO_TITLES = [
    'Night Drive', 'Paper Planes', 'Silver Rain', 'Slow Motion', 'Neon Coast',
    'Cold Coffee', 'Golden Hour', 'Static Bloom', 'Open Windows', 'Deep Blue',
    'Afterglow', 'Low Tide', 'Glass Houses', 'Midnight Train', 'Soft Focus',
    'Wide Awake', 'Velvet Noise', 'First Light', 'City Lights', 'Ocean Floor',
    'Empty Streets', 'Northern Wind', 'Fading Signals', 'Parallel Lines'
  ];

  var DEMO_ARTISTS = [
    'Aurora Field', 'Kite Club', 'Monsoon', 'Delta Nine', 'Ivory Lane',
    'The Quiet Ones', 'Northbound', 'Paper Kites', 'Echo Park', 'Solstice'
  ];

  var DEMO_GENRES = [
    { keyword: 'pop', title: 'Pop', id: 47213 },
    { keyword: 'rock', title: 'Rock', id: 295024 },
    { keyword: 'rap', title: 'Rap', id: 256412 },
    { keyword: 'electronic', title: 'Electronic', id: 178165 },
    { keyword: 'jazz', title: 'Jazz', id: 284327 },
    { keyword: 'metal', title: 'Metal', id: 63922 },
    { keyword: 'indie', title: 'Indie', id: 26216 },
    { keyword: 'lofi', title: 'Lofi', id: 63867 },
    { keyword: 'house', title: 'House', id: 9653 },
    { keyword: 'trance', title: 'Trance', id: 48714 },
    { keyword: 'classic', title: 'Classics', id: 145996 },
    { keyword: 'soundtrack', title: 'Soundtrack', id: 8236 }
  ];

  function demoGenres() {
    return DEMO_GENRES.slice();
  }

  function demoPlaylists() {
    return [
      { id: 'pl-1', name: 'Road Trip', createdAt: 0, updatedAt: 0, trackCount: 12 },
      { id: 'pl-2', name: 'Late Night', createdAt: 0, updatedAt: 0, trackCount: 7 }
    ];
  }

  function demoTracks(keyword, count) {
    var n = count || 24;
    var out = [];
    for (var i = 0; i < n; i++) {
      var title = DEMO_TITLES[i % DEMO_TITLES.length];
      if (i >= DEMO_TITLES.length) title += ' II';
      out.push({
        fileId: 'demo-' + keyword + '-' + i,
        trackId: 1000 + i,
        title: title,
        artist: DEMO_ARTISTS[i % DEMO_ARTISTS.length],
        album: 'Demo Album ' + ((i % 4) + 1),
        durationSeconds: 150 + ((i * 17) % 140),
        durationText: '',
        isHq: i % 3 === 0,
        isRestricted: false,
        coverUrl: '',
        isCached: i % 5 === 0,
        isSaved: i % 7 === 0
      });
    }
    return out;
  }

  /* Данные под вкладку жанра: треки, альбомы, исполнители, плейлисты. */
  function demoGenreItems(keyword, tab) {
    if (tab === 'tracks' || !tab) return demoTracks(keyword, 24);

    if (tab === 'artists') {
      return DEMO_ARTISTS.map(function (name, i) {
        return {
          id: 500 + i, name: name, page: '', avatarUrl: '', avatarUrlBig: '',
          playCount: 12000 * (i + 1), tags: []
        };
      });
    }

    var isAlbum = tab === 'albums';
    var out = [];
    for (var i = 0; i < 12; i++) {
      out.push({
        id: 'demo-' + tab + '-' + i,
        name: (isAlbum ? 'Album ' : 'Playlist ') + (i + 1) + ' — ' + keyword,
        description: '',
        urlId: '',
        coverUrl: '',
        coverUrlBig: '',
        ownerName: isAlbum ? DEMO_ARTISTS[i % DEMO_ARTISTS.length] : 'MMMM',
        trackCount: 8 + i,
        playCount: 1000 * (i + 1),
        isAlbum: isAlbum,
        year: isAlbum ? 1990 + i : 0,
        isDefault: false,
        tags: [],
        pageUrl: ''
      });
    }
    return out;
  }

  /* -------------------------------------------------------------------
     i18n
     ------------------------------------------------------------------- */

  function t(key, fallback) {
    if (Object.prototype.hasOwnProperty.call(dict, key)) return dict[key];
    if (Object.prototype.hasOwnProperty.call(fallbackDict, key)) return fallbackDict[key];
    if (fallback != null) return fallback;
    return key;
  }

  function applyStaticText() {
    var nodes = document.querySelectorAll('[data-i18n]');
    for (var i = 0; i < nodes.length; i++) {
      var key = nodes[i].getAttribute('data-i18n');
      nodes[i].textContent = t(key);
    }

    // Подписи для скринридера тоже переводятся: иначе на английском
    // интерфейсе кнопки-иконки читаются по-русски.
    var ariaNodes = document.querySelectorAll('[data-i18n-aria]');
    for (var a = 0; a < ariaNodes.length; a++) {
      ariaNodes[a].setAttribute('aria-label', t(ariaNodes[a].getAttribute('data-i18n-aria')));
    }

    var titleNodes = document.querySelectorAll('[data-i18n-title]');
    for (var ti = 0; ti < titleNodes.length; ti++) {
      titleNodes[ti].setAttribute('title', t(titleNodes[ti].getAttribute('data-i18n-title')));
    }

    document.documentElement.lang = lang;

    var search = document.getElementById('search-input');
    if (search) search.placeholder = t('search.placeholder');
  }

  /* Словарь грузим fetch'ем, а если он недоступен (страница открыта как
     file:// без виртуального хоста) — пробуем XHR. Совсем без словаря
     приложение живо, но показывает ключи вместо текста, поэтому оба пути
     обязательны. */
  function loadDict(code) {
    var url = 'i18n/' + code + '.json';

    function parse(text) {
      try {
        var json = JSON.parse(text);
        return json && typeof json === 'object' ? json : null;
      } catch (e) {
        return null;
      }
    }

    return fetch(url, { cache: 'no-store' })
      .then(function (res) {
        if (!res.ok) throw new Error('http ' + res.status);
        return res.text();
      })
      .then(parse)
      .catch(function () {
        return new Promise(function (resolve) {
          try {
            var xhr = new XMLHttpRequest();
            xhr.open('GET', url, true);
            xhr.onload = function () {
              resolve(xhr.status >= 200 && xhr.status < 300 ? parse(xhr.responseText) : null);
            };
            xhr.onerror = function () { resolve(null); };
            xhr.send();
          } catch (e) {
            resolve(null);
          }
        });
      });
  }

  async function setLanguage(code) {
    lang = code === 'en' ? 'en' : 'ru';

    if (!Object.keys(fallbackDict).length) {
      fallbackDict = (await loadDict('ru')) || {};
    }

    if (lang === 'ru') {
      dict = fallbackDict;
    } else {
      dict = (await loadDict(lang)) || fallbackDict;
    }

    applyStaticText();
    UI.setT(t);
    Player.setLabels(t);
    UI.render();
  }

  /* -------------------------------------------------------------------
     Тема
     ------------------------------------------------------------------- */

  function applyTheme(theme) {
    var mode = theme === 'light' ? 'light' : theme === 'auto' ? 'auto' : 'dark';
    var resolved = mode;
    if (mode === 'auto') {
      try {
        resolved = global.matchMedia('(prefers-color-scheme: light)').matches ? 'light' : 'dark';
      } catch (e) {
        resolved = 'dark';
      }
    }
    document.documentElement.setAttribute('data-theme', resolved);

    // Строка статуса на Android рисуется поверх WebView: без этого в светлой
    // теме белые иконки времени и батареи пропадают на белом фоне.
    // В демо-режиме моста нет — молча пропускаем.
    try {
      if (!demo && api && api.theme) api.theme(resolved).catch(function () {});
    } catch (e) { /* не критично */ }

    // Подпись кнопки остаётся «Тема» — она переключает, а не описывает.
    var btn = document.getElementById('btn-theme');
    if (btn) btn.classList.toggle('is-on', resolved === 'light');
  }

  /* -------------------------------------------------------------------
     Ошибки
     ------------------------------------------------------------------- */

  function showError(err) {
    var code = (err && err.code) || 'unknown';
    UI.data.error = { code: code, message: (err && err.message) || '' };

    // Фатал не должен оставлять за собой старую историю: «назад» с него
    // иначе вернёт на экран, который уже не работает.
    navStack = [{ view: 'error', params: {} }];

    AppState.set({ view: 'error' });
    UI.setNav('');
    UI.render();
  }

  function errorText(err) {
    var code = (err && err.code) || 'unknown';
    return t('error.' + code, t('error.unknown'));
  }

  /* -------------------------------------------------------------------
     Кнопка «назад» на Android
     -------------------------------------------------------------------
     WebView не умеет сам решать, «назад внутри приложения» это или
     «выход». Решает этот обработчик: он возвращает true, если нажатие
     обработано (UI перешёл на уровень выше), и false — если дальше
     некуда и приложение можно закрывать.

     Порядок важен: сначала закрываем то, что лежит ПОВЕРХ (модалка,
     drawer), и только потом уходим с экрана. Иначе «назад» из модалки
     уносит на предыдущий экран, и человек теряет контекст.
     ------------------------------------------------------------------- */

  /* Стек навигации: последний элемент — текущий экран.
     Раньше «назад» всегда вёл в «Жанры», поэтому из поиска или
     библиотеки человек терял контекст: открыл артиста из поиска, нажал
     «назад» — и оказался в жанрах. params — те же, что принимает navigate. */
  var navStack = [{ view: 'genres', params: {} }];

  /* Экраны верхнего уровня: открываются из сайдбара и начинают новую
     «ветку». Возврат с них — в «Жанры», а не закрытие приложения. */
  var TOP_LEVEL = {
    genres: 1, search: 1, library: 1, playlists: 1,
    downloads: 1, settings: 1, error: 1
  };

  function sameParams(a, b) {
    a = a || {};
    b = b || {};

    var ka = Object.keys(a);
    var kb = Object.keys(b);
    if (ka.length !== kb.length) return false;

    for (var i = 0; i < ka.length; i++) {
      if (String(a[ka[i]]) !== String(b[ka[i]])) return false;
    }
    return true;
  }

  function handleBack() {
    // 1. Открытая модалка — закрыть её.
    var modal = document.querySelector('.modal');
    if (modal) {
      if (UI && typeof UI.closeModal === 'function') UI.closeModal();
      return true;
    }

    // 2. Открытый drawer — закрыть его.
    var sidebar = document.getElementById('sidebar');
    if (sidebar && sidebar.classList.contains('is-open')) {
      closeDrawer();
      return true;
    }

    // 3. Стек экранов: шаг назад.
    if (navStack.length > 1) {
      navStack.pop();
      var prev = navStack[navStack.length - 1];
      navigate(prev.view, prev.params, { back: true });
      return true;
    }

    // 4. Верхний уровень — пусть платформа закрывает приложение.
    //    Возвращать здесь true нельзя: тогда «назад» на главном экране
    //    просто ничего бы не делал.
    return false;
  }

  global.__mmmmBack = handleBack;

  /* -------------------------------------------------------------------
     Навигация
     ------------------------------------------------------------------- */

  var GENRE_LIMIT = 50;

  // Счётчик запросов жанра: ответ устаревшего запроса не должен менять
  // состояние текущего экрана.
  var genreSeq = 0;

  function navigate(view, params, opts) {
    params = params || {};
    opts = opts || {};
    closeDrawer();

    // opts.back=true — вызов из handleBack: запись уже снята со стека,
    // второй раз пушить её нельзя, иначе «назад» начнёт ходить по кругу.
    if (!opts.back) {
      if (TOP_LEVEL[view]) {
        // Верхний уровень начинает новую ветку. Так сайдбар и поиск не
        // растят историю на каждый символ, а «назад» с любого раздела
        // ведёт в «Жанры», а не закрывает приложение.
        navStack = [{ view: 'genres', params: {} }];
        if (view !== 'genres') navStack.push({ view: view, params: params });
      } else {
        var top = navStack[navStack.length - 1];

        // Повторный клик по тому же экрану не плодит записи. Другой жанр
        // или другой артист — это уже переход, его пушим.
        if (!top || top.view !== view || !sameParams(top.params, params)) {
          navStack.push({ view: view, params: params });
        }
      }
    }

    AppState.set({ view: view });

    // Подсветка сайдбара — по корню ветки, а не по текущему экрану:
    // артист, открытый из поиска, должен подсвечивать «Поиск».
    var rootView = navStack.length > 1 ? navStack[1].view : view;

    var navMap = {
      genre: 'genres',
      playlist: 'genres',
      artist: 'genres',
      localPlaylist: 'playlists'
    };
    UI.setNav(navMap[rootView] || rootView);

    var main = document.getElementById('view');
    if (main) main.scrollTop = 0;

    switch (view) {
      case 'genre':
        openGenre(params.keyword, params.title);
        break;
      case 'playlist':
        openPlaylist(params.id);
        break;
      case 'artist':
        openArtist(params.q);
        break;
      case 'search':
        if (params.query !== undefined) {
          UI.data.search.query = params.query;
          AppState.set({ searchQuery: params.query });
        }
        UI.render();
        break;
      case 'library':
        loadLibrary();
        break;
      case 'playlists':
        loadPlaylists();
        break;
      case 'localPlaylist':
        openLocalPlaylist(params.id);
        break;
      case 'downloads':
        loadDownloads();
        break;
      case 'settings':
        loadSettings();
        break;
      case 'genres':
        loadGenres();
        break;
      default:
        UI.render();
    }
  }

  /* -------------------------------------------------------------------
     Загрузка данных по экранам
     ------------------------------------------------------------------- */

  async function loadGenres() {
    if (UI.data.genres.length) {
      UI.render();
      return;
    }

    if (demo) {
      UI.data.genres = demoGenres();
      UI.render();
      return;
    }

    UI.data.genresLoading = true;
    UI.render();

    try {
      var res = await api.genres();
      UI.data.genres = Array.isArray(res) ? res : (res && res.items) || [];
      UI.data.genresState = null;
    } catch (e) {
      UI.data.genres = [];
      // Ошибку запоминаем для экрана: жанры — стартовый экран, и «пусто»
      // здесь читается как «приложение сломалось», а не «нет сети».
      UI.data.genresState = { loadError: errorText(e) };
    } finally {
      UI.data.genresLoading = false;
      if (AppState.get().view === 'genres') UI.render();
    }
  }

  async function openGenre(keyword, title) {
    var g = UI.data.genre;
    g.keyword = keyword || '';
    g.title = title || keyword || '';
    g.info = null;
    g.tab = 'tracks';
    g.items = [];
    g.offset = 0;
    g.hasMore = false;
    g.total = -1;
    g.loading = true;

    AppState.set({ genre: { keyword: g.keyword, title: g.title } });
    UI.render();

    if (demo) {
      g.info = { keyword: g.keyword, name: g.title, similars: [] };
      g.items = demoTracks(g.keyword, 24);
      g.offset = g.items.length;
      g.hasMore = false;
      g.loading = false;
      AppState.set({ tracks: g.items.slice() });
      UI.render();
      return;
    }

    // Описание жанра и похожие жанры не критичны: если не пришли — живём.
    //
    // keyword снимаем в локальную переменную ДО запроса. Раньше проверка
    // сравнивала UI.data.genre.keyword с g.keyword, а это один и тот же
    // объект: к моменту ответа оба уже указывали на новый жанр, условие было
    // всегда ложным. Быстрое переключение Rock → Jazz показывало в Jazz
    // похожие жанры от Rock, и клики уводили не туда.
    var infoKeyword = g.keyword;

    api.genreInfo(infoKeyword).then(function (info) {
      if (UI.data.genre.keyword !== infoKeyword) return;
      UI.data.genre.info = info || null;
      if (AppState.get().view === 'genre') UI.render({ keepScroll: true });
    }).catch(function () {});

    await loadGenrePage(true);
  }

  async function loadGenrePage(reset) {
    var g = UI.data.genre;
    if (g.loading && !reset) return;

    if (demo) {
      g.loading = false;
      g.hasMore = false;
      if (reset) {
        g.items = demoGenreItems(g.keyword, g.tab);
        g.offset = g.items.length;
        AppState.set({ tracks: g.tab === 'tracks' ? g.items.slice() : [] });
      }
      if (AppState.get().view === 'genre') UI.render({ keepScroll: !reset });
      return;
    }

    if (reset) {
      g.offset = 0;
      g.items = [];
      g.hasMore = false;
    }

    g.loading = true;
    if (AppState.get().view === 'genre') UI.render({ keepScroll: !reset });

    var keyword = g.keyword;
    var tab = g.tab;
    var offset = g.offset;

    // Номер запроса: ответ устаревшего запроса не должен трогать состояние
    // текущего экрана. Раньше проверка была только в try, а catch/finally
    // писали в общий объект: ошибка старой вкладки показывалась на новой,
    // а её finally снимал loading и рисовал «Здесь пусто», пока актуальный
    // запрос ещё летел.
    var seq = ++genreSeq;

    try {
      var res;
      if (tab === 'tracks') {
        res = await api.genreTracks({ keyword: keyword, limit: GENRE_LIMIT, offset: offset });
      } else if (tab === 'albums') {
        res = await api.genreAlbums({ keyword: keyword, limit: GENRE_LIMIT, offset: offset });
      } else if (tab === 'artists') {
        res = await api.genreArtists({ keyword: keyword, limit: GENRE_LIMIT, offset: offset });
      } else {
        res = await api.genrePlaylists({ keyword: keyword, limit: GENRE_LIMIT, offset: offset });
      }

      // Пока грузили, пользователь ушёл на другой жанр или вкладку.
      if (seq !== genreSeq) return;
      if (UI.data.genre.keyword !== keyword || UI.data.genre.tab !== tab) return;

      var items = (res && res.items) || [];
      g.items = reset ? items : g.items.concat(items);
      g.total = res && typeof res.total === 'number' ? res.total : -1;

      // total у жанров обрезан на 10000 — верим не ему, а фактическому
      // количеству и nextOffset/hasMore от бэкенда.
      if (res && typeof res.nextOffset === 'number' && res.nextOffset >= 0) {
        g.offset = res.nextOffset;
        g.hasMore = items.length > 0 && (res.hasMore !== false);
      } else {
        g.offset = offset + items.length;
        g.hasMore = items.length >= GENRE_LIMIT;
      }
      if (g.offset >= 10000) g.hasMore = false;
      if (!items.length) g.hasMore = false;

      if (tab === 'tracks') AppState.set({ tracks: g.items.slice() });

      // Успех снимает прошлую ошибку: иначе экран останется с «Повторить»
      // даже когда данные уже пришли.
      g.loadError = null;

      // Пустые треки при непустых плейлистах — обычное дело у «мёртвых»
      // тегов (lofi, relax, hiphop…). Показывать «Здесь пусто» и советовать
      // другой жанр нечестно: контент в жанре есть, просто в другой вкладке.
      if (reset && tab === 'tracks' && items.length === 0 && !demo) {
        probeGenrePlaylists(keyword, seq);
      }
    } catch (e) {
      if (seq !== genreSeq) return;
      if (UI.data.genre.keyword !== keyword || UI.data.genre.tab !== tab) return;

      // Запоминаем ошибку для экрана, а не только для тоста. Тост живёт три
      // секунды, а человек, у которого нет сети, видел «Здесь пусто.
      // Попробуйте другой жанр» — и шёл искать причину не там.
      g.loadError = errorText(e);
      g.hasMore = false;
    } finally {
      if (seq !== genreSeq) return;
      g.loading = false;
      if (AppState.get().view === 'genre') UI.render({ keepScroll: !reset });
    }
  }

  /// Один тихий запрос: есть ли в жанре плейлисты. Если есть, а треков нет,
  /// переключаемся на вкладку «Плейлисты» — иначе экран врёт «пусто».
  async function probeGenrePlaylists(keyword, seq) {
    try {
      var res = await api.genrePlaylists({ keyword: keyword, limit: 1, offset: 0 });

      // Пока проверяли, человек мог уйти с экрана или сменить вкладку.
      if (seq !== genreSeq) return;
      if (UI.data.genre.keyword !== keyword) return;
      if (UI.data.genre.tab !== 'tracks') return;
      if (!res || !res.items || !res.items.length) return;

      UI.data.genre.tab = 'playlists';
      UI.data.genre.items = [];
      UI.data.genre.offset = 0;
      UI.data.genre.hasMore = false;
      UI.data.genre.loadError = null;

      loadGenrePage(true);
    } catch (e) {
      // Проверка необязательная: не вышло — остаёмся на «треках».
    }
  }

  async function openPlaylist(id) {
    var p = UI.data.playlist;
    p.id = id;
    p.meta = null;
    p.items = [];
    p.offset = 0;
    p.hasMore = false;
    p.loadError = null;
    p.loading = true;
    UI.render();

    if (demo) {
      p.meta = {
        id: id, name: 'Demo Playlist', description: '', ownerName: 'MMMM',
        coverUrl: '', coverUrlBig: '', trackCount: 18, isAlbum: false,
        year: 0, pageUrl: ''
      };
      p.items = demoTracks('demo', 18);
      p.loading = false;
      AppState.set({ tracks: p.items.slice() });
      UI.render();
      return;
    }

    try {
      var meta = await api.playlistGet(id);

      // Проверка после await: пока грузилось, могли открыть другой альбом.
      // Без неё ответ по старому id клал в p.meta обложку и название чужого
      // плейлиста — шапка от одного, список от другого.
      if (UI.data.playlist.id !== id) return;

      p.meta = meta;
      if (AppState.get().view === 'playlist') UI.render({ keepScroll: true });
      await loadPlaylistPage(true);
    } catch (e) {
      UI.toast(errorText(e), 'error');
      // Экран обязан сказать «не загрузилось», а не «здесь пусто»: иначе
      // человек без сети видит пустой плейлист и думает, что треки пропали.
      p.loadError = errorText(e);
      p.loading = false;
      UI.render();
    }
  }

  async function loadPlaylistPage(reset) {
    var p = UI.data.playlist;
    if (reset) {
      p.items = [];
      p.offset = 0;
      p.hasMore = false;
    }
    p.loading = true;
    UI.render({ keepScroll: !reset });

    var id = p.id;
    var offset = p.offset;

    try {
      var res = await api.playlistTracks({ id: id, limit: GENRE_LIMIT, offset: offset });
      if (UI.data.playlist.id !== id) return;

      var items = (res && res.items) || [];
      p.items = reset ? items : p.items.concat(items);
      if (res && typeof res.nextOffset === 'number' && res.nextOffset >= 0) {
        p.offset = res.nextOffset;
        p.hasMore = items.length > 0 && res.hasMore !== false;
      } else {
        p.offset = offset + items.length;
        p.hasMore = items.length >= GENRE_LIMIT;
      }
      if (!items.length) p.hasMore = false;
      AppState.set({ tracks: p.items.slice() });
      p.loadError = null;
    } catch (e) {
      UI.toast(errorText(e), 'error');
      p.loadError = errorText(e);
      p.hasMore = false;
    } finally {
      p.loading = false;
      if (AppState.get().view === 'playlist') UI.render({ keepScroll: !reset });
    }
  }

  async function openArtist(q) {
    var a = UI.data.artist;
    a.q = q || '';
    a.meta = null;
    a.items = [];
    a.offset = 0;
    a.hasMore = false;
    a.loadError = null;
    a.loading = true;
    UI.render();

    if (demo) {
      a.meta = {
        id: 1, name: q || 'Demo Artist', page: '', avatarUrl: '',
        avatarUrlBig: '', playCount: 48000, tags: []
      };
      a.items = demoTracks('artist', 12);
      a.loading = false;
      AppState.set({ tracks: a.items.slice() });
      UI.render();
      return;
    }

    try {
      var meta = await api.artistGet(q);

      // Та же защита, что у плейлиста: ответ старого запроса не должен
      // подменить шапку нового артиста.
      if (UI.data.artist.q !== q) return;

      a.meta = meta;
      if (AppState.get().view === 'artist') UI.render({ keepScroll: true });
      await loadArtistPage(true);
    } catch (e) {
      UI.toast(errorText(e), 'error');
      a.loadError = errorText(e);
      a.loading = false;
      UI.render();
    }
  }

  async function loadArtistPage(reset) {
    var a = UI.data.artist;
    if (reset) {
      a.items = [];
      a.offset = 0;
      a.hasMore = false;
    }
    a.loading = true;
    UI.render({ keepScroll: !reset });

    var q = a.q;
    var offset = a.offset;

    try {
      var res = await api.artistTracks({ q: q, limit: GENRE_LIMIT, offset: offset });
      if (UI.data.artist.q !== q) return;

      var items = (res && res.items) || [];
      a.items = reset ? items : a.items.concat(items);
      if (res && typeof res.nextOffset === 'number' && res.nextOffset >= 0) {
        a.offset = res.nextOffset;
        a.hasMore = items.length > 0 && res.hasMore !== false;
      } else {
        a.offset = offset + items.length;
        a.hasMore = items.length >= GENRE_LIMIT;
      }
      if (!items.length) a.hasMore = false;
      AppState.set({ tracks: a.items.slice() });
      a.loadError = null;
    } catch (e) {
      UI.toast(errorText(e), 'error');
      a.loadError = errorText(e);
      a.hasMore = false;
    } finally {
      a.loading = false;
      if (AppState.get().view === 'artist') UI.render({ keepScroll: !reset });
    }
  }

  /* Поиск: локальный блок — мгновенный, сетевой — отдельно и честно
     помечен «не больше 18». Это ограничение mail.ru, а не наша лень. */
  var searchSeq = 0;
  var searchTimer = 0;

  function runSearch(query) {
    var s = UI.data.search;
    s.query = query;
    AppState.set({ searchQuery: query });

    var seq = ++searchSeq;
    s.local = [];
    s.remote = [];
    s.truncated = false;
    s.redirectedToArtist = '';
    s.busy = !!query;
    s.remoteBusy = !!query;
    UI.render();

    if (!query) {
      s.busy = false;
      s.remoteBusy = false;
      return;
    }

    if (demo) {
      var all = demoTracks('search', 24);
      var ql = query.toLowerCase();
      var hits = all.filter(function (tr) {
        return (tr.title + ' ' + tr.artist).toLowerCase().indexOf(ql) >= 0;
      });
      s.local = hits;
      // Сеть на mail.ru отдаёт максимум 18 — демо ведёт себя так же.
      s.remote = hits.length ? all.slice(0, 18) : [];
      s.truncated = s.remote.length >= 18;
      s.busy = false;
      s.remoteBusy = false;
      UI.render({ keepScroll: true });
      return;
    }

    api.searchLocal(query).then(function (res) {
      if (seq !== searchSeq) return;
      s.local = Array.isArray(res) ? res : (res && res.local) || [];
      s.busy = false;
      if (AppState.get().view === 'search') UI.render({ keepScroll: true });
    }).catch(function () {
      if (seq !== searchSeq) return;
      s.busy = false;
      if (AppState.get().view === 'search') UI.render({ keepScroll: true });
    });

    api.searchWeb(query).then(function (res) {
      if (seq !== searchSeq) return;
      // Ответ — SearchResultDto { local, remote, remoteTruncated, redirectedToArtist, query },
      // но допускаем и голый массив, чтобы не падать на другой сборке.
      s.remote = Array.isArray(res) ? res : (res && res.remote) || [];
      s.truncated = !!(res && (res.remoteTruncated || res.truncated));
      s.redirectedToArtist = (res && (res.redirectedToArtist || res.RedirectedToArtist)) || '';
      s.remoteBusy = false;
      if (AppState.get().view === 'search') UI.render({ keepScroll: true });
    }).catch(function (e) {
      if (seq !== searchSeq) return;
      s.remoteBusy = false;
      if (AppState.get().view === 'search') UI.render({ keepScroll: true });
      if (e && e.code !== 'unavailable') UI.toast(errorText(e), 'error');
    });
  }

  async function loadLibrary() {
    var l = UI.data.library;
    l.loading = true;
    UI.render();

    if (demo) {
      var all = demoTracks('library', 12);
      for (var i = 0; i < all.length; i++) all[i].isSaved = true;
      l.items = l.filter === 'downloaded'
        ? all.filter(function (tr) { return tr.isCached; })
        : all;
      l.loading = false;
      AppState.set({ library: l.items.slice() });
      UI.render();
      return;
    }

    try {
      var res = await api.libraryList({ filter: l.filter, sort: l.sort });
      l.items = Array.isArray(res) ? res : (res && res.items) || [];
      AppState.set({ library: l.items.slice() });
    } catch (e) {
      l.items = [];
      UI.toast(errorText(e), 'error');
    } finally {
      l.loading = false;
      if (AppState.get().view === 'library') UI.render({ keepScroll: true });
    }
  }

  async function loadPlaylists() {
    var p = UI.data.playlists;
    p.loading = true;
    UI.render();

    if (demo) {
      if (!p.items.length) p.items = demoPlaylists();
      p.loading = false;
      AppState.set({ playlists: p.items.slice() });
      UI.render();
      return;
    }

    try {
      var res = await api.localPlaylistsList();
      p.items = Array.isArray(res) ? res : (res && res.items) || [];
      AppState.set({ playlists: p.items.slice() });
    } catch (e) {
      p.items = [];
      UI.toast(errorText(e), 'error');
    } finally {
      p.loading = false;
      if (AppState.get().view === 'playlists') UI.render({ keepScroll: true });
    }
  }

  async function openLocalPlaylist(id) {
    var p = UI.data.localPlaylist;
    p.id = id;
    p.meta = null;
    p.items = [];
    p.loading = true;
    UI.render();

    if (demo) {
      if (!UI.data.playlists.items.length) await loadPlaylists();
      var foundDemo = null;
      for (var di = 0; di < UI.data.playlists.items.length; di++) {
        if (String(UI.data.playlists.items[di].id) === String(id)) {
          foundDemo = UI.data.playlists.items[di];
          break;
        }
      }
      p.meta = foundDemo;
      p.items = demoTracks('local', 8);
      p.loading = false;
      AppState.set({ tracks: p.items.slice() });
      UI.render();
      return;
    }

    try {
      // Список плейлистов уже загружен — берём метаданные оттуда,
      // отдельной команды «получить локальный плейлист» в контракте нет.
      if (!UI.data.playlists.items.length) {
        try {
          var all = await api.localPlaylistsList();
          UI.data.playlists.items = Array.isArray(all) ? all : (all && all.items) || [];
        } catch (e) { /* ниже отработает пустое состояние */ }
      }

      var found = null;
      var list = UI.data.playlists.items;
      for (var i = 0; i < list.length; i++) {
        if (String(list[i].id) === String(id)) { found = list[i]; break; }
      }
      p.meta = found;

      // Треки локального плейлиста — своя команда, не playlist.tracks:
      // id "p_<guid>" на mail.ru не существует, и запрос туда давал 404.
      // Треки «пропадали» из плейлиста, хотя лежали в файле.
      var items = await api.localPlaylistTracks(id);
      if (UI.data.playlist.id !== id) return;

      p.items = items || [];
      AppState.set({ tracks: p.items.slice() });
    } catch (e) {
      UI.toast(errorText(e), 'error');
    } finally {
      p.loading = false;
      if (AppState.get().view === 'localPlaylist') UI.render({ keepScroll: true });
    }
  }

  async function loadDownloads() {
    var d = UI.data.downloads;
    d.loading = true;
    UI.render();

    if (demo) {
      d.items = [
        { fileId: 'demo-dl-1', title: 'Night Drive', state: 'running', receivedBytes: 3400000, totalBytes: 8200000, bytesPerSecond: 640000, errorCode: '', errorMessage: '' },
        { fileId: 'demo-dl-2', title: 'Paper Planes', state: 'queued', receivedBytes: 0, totalBytes: 5400000, bytesPerSecond: 0, errorCode: '', errorMessage: '' },
        { fileId: 'demo-dl-3', title: 'Silver Rain', state: 'done', receivedBytes: 6100000, totalBytes: 6100000, bytesPerSecond: 0, errorCode: '', errorMessage: '' },
        { fileId: 'demo-dl-4', title: 'Slow Motion', state: 'failed', receivedBytes: 0, totalBytes: 0, bytesPerSecond: 0, errorCode: 'network', errorMessage: '' }
      ];
      d.loading = false;
      AppState.set({ downloads: d.items.slice() });
      updateDlBadge();
      UI.render();
      return;
    }

    try {
      var res = await api.downloadList();
      d.items = Array.isArray(res) ? res : (res && res.items) || [];
      AppState.set({ downloads: d.items.slice() });
      updateDlBadge();
    } catch (e) {
      d.items = [];
      UI.toast(errorText(e), 'error');
    } finally {
      d.loading = false;
      if (AppState.get().view === 'downloads') UI.render({ keepScroll: true });
    }
  }

  async function loadSettings() {
    var s = UI.data.settings;
    s.loading = true;
    UI.render();

    if (demo) {
      s.stats = { totalBytes: 268435456, fileCount: 42, limitBytes: 1073741824 };
      s.loading = false;
      UI.render();
      return;
    }

    try {
      s.stats = await api.cacheStats();
    } catch (e) {
      s.stats = null;
    } finally {
      s.loading = false;
      if (AppState.get().view === 'settings') UI.render({ keepScroll: true });
    }
  }

  /* -------------------------------------------------------------------
     Действия со строками трека
     ------------------------------------------------------------------- */

  function playFromList(token, index) {
    var list = UI.getList(token);
    if (!list.length) return;

    // Очередь считаем той же, если совпали границы: сравнивать все треки
    // дорого, а разные подборки почти никогда не совпадают по краям.
    var current = Player.getQueue();
    var same = current.length === list.length && current.length > 0 &&
      current[0] && list[0] && current[0].fileId === list[0].fileId &&
      current[current.length - 1].fileId === list[list.length - 1].fileId;

    if (same) {
      if (Player.getIndex() === index) {
        Player.toggle();
        return;
      }
      Player.playIndex(index);
    } else {
      Player.setQueue(list, index);
    }
  }

  // id треков, для которых сейчас летит запрос «в библиотеку/из библиотеки».
  // Без этого двойной клик по сердечку отправлял два запроса и показывал два
  // тоста: track.isSaved читался до await, второй клик видел старое значение.
  var saveBusy = {};

  async function toggleSave(track) {
    if (!track || !track.fileId) return;
    if (saveBusy[track.fileId]) return;

    if (demo) {
      track.isSaved = !track.isSaved;
      refreshSavedFlags(track.fileId, track.isSaved);
      // Тот же трек может быть текущим в плеере — сердце там тоже обновляем.
      syncPlayerSaved(track);
      UI.toast(track.isSaved ? t('toast.addedToLibrary') : t('toast.removedFromLibrary'),
        track.isSaved ? 'success' : 'info');
      UI.render({ keepScroll: true });
      return;
    }

    saveBusy[track.fileId] = true;

    try {
      if (track.isSaved) {
        await api.libraryRemove(track.fileId);
        track.isSaved = false;
        UI.toast(t('toast.removedFromLibrary'), 'info');
      } else {
        await api.libraryAdd(track);
        track.isSaved = true;
        UI.toast(t('toast.addedToLibrary'), 'success');
      }
      refreshSavedFlags(track.fileId, track.isSaved);
      syncPlayerSaved(track);
      UI.render({ keepScroll: true });
      loadLibrarySilently();
    } catch (e) {
      UI.toast(errorText(e), 'error');
    } finally {
      delete saveBusy[track.fileId];
    }
  }

  /* Флаг isSaved приходит с сервера в каждом треке, но после добавления
     остальные копии того же трека на экране нужно поправить руками.
     Один трек может лежать сразу в нескольких списках (жанр, поиск,
     библиотека) — это разные объекты с одинаковым fileId. */
  function eachTrackCopy(fileId, fn) {
    var lists = [UI.data.genre.items, UI.data.playlist.items, UI.data.artist.items,
      UI.data.search.local, UI.data.search.remote, UI.data.library.items,
      UI.data.localPlaylist.items];
    for (var i = 0; i < lists.length; i++) {
      for (var j = 0; j < lists[i].length; j++) {
        if (lists[i][j] && lists[i][j].fileId === fileId) fn(lists[i][j]);
      }
    }
  }

  function refreshSavedFlags(fileId, saved) {
    eachTrackCopy(fileId, function (track) { track.isSaved = saved; });
  }

  function refreshCachedFlags(fileId, cached) {
    eachTrackCopy(fileId, function (track) { track.isCached = cached; });
  }

  /* Плеер держит свой объект текущего трека. Если сохранили тот же трек
     из списка или меню «…», флаг надо перенести и туда, иначе сердце
     в плеере останется в старом состоянии. */
  function syncPlayerSaved(track) {
    var cur = Player.getCurrent();
    if (cur && track && cur.fileId === track.fileId) cur.isSaved = track.isSaved;
    Player.refreshActions();
  }

  async function loadLibrarySilently() {
    try {
      var res = await api.libraryList({ filter: 'all', sort: 'added' });
      var items = Array.isArray(res) ? res : (res && res.items) || [];
      AppState.set({ library: items });
      UI.data.library.items = items;
    } catch (e) { /* тихо: это фоновая синхронизация */ }
  }

  async function enqueueTrack(track) {
    if (!track || !track.fileId) return;
    if (track.isRestricted) {
      UI.toast(t('track.restricted'), 'warn');
      return;
    }
    if (demo) {
      UI.toast(t('toast.downloadQueued'), 'success');
      return;
    }
    try {
      await api.downloadEnqueue([track]);
      UI.toast(t('toast.downloadQueued'), 'success');
      if (AppState.get().view === 'downloads') loadDownloads();
    } catch (e) {
      UI.toast(errorText(e), 'error');
    }
  }

  async function enqueueAll(tracks) {
    // Уже скачанное не считаем: C# такие треки молча пропускает, и тост
    // «добавлено 40» при нуле добавленных выглядел как обман. Особенно
    // заметно при повторном нажатии «Скачать всё» на том же плейлисте.
    var list = (tracks || []).filter(function (x) {
      return x && !x.isRestricted && !x.isCached && x.fileId;
    });

    if (!list.length) {
      UI.toast(t('toast.nothingToDownload'), 'warn');
      return;
    }

    if (demo) {
      UI.toast(t('toast.downloadQueuedCount').replace('{n}', list.length), 'success');
      return;
    }

    try {
      await api.downloadEnqueue(list);
      UI.toast(t('toast.downloadQueuedCount').replace('{n}', list.length), 'success');
    } catch (e) {
      UI.toast(errorText(e), 'error');
    }
  }

  /* -------------------------------------------------------------------
     Модалки: плейлисты, «добавить в плейлист»
     ------------------------------------------------------------------- */

  function promptDialog(title, label, value, okLabel) {
    return new Promise(function (resolve) {
      var done = false;

      function finish(result) {
        if (done) return;
        done = true;
        UI.closeModal();
        resolve(result);
      }

      var modal = UI.openModal({
        title: title,
        body: '<label class="field__name" for="dlg-input">' + UI.esc(label) + '</label>' +
          '<input class="input" id="dlg-input" style="width:100%;margin-top:8px" value="' +
          UI.esc(value || '') + '">',
        foot: '<button class="btn" data-modal-close>' + UI.esc(t('modal.cancel')) + '</button>' +
          '<button class="btn btn--primary" data-role="ok">' + UI.esc(okLabel) + '</button>'
      });

      // Esc / фон / «назад» — это отмена. Промис обязан разрешиться, иначе
      // замыкание с track/id висит до конца жизни страницы.
      UI.setModalCancel(function () { finish(null); });

      var input = modal.querySelector('#dlg-input');
      var submit = function () {
        var v = (input.value || '').trim();
        if (!v) return;
        finish(v);
      };
      modal.querySelector('[data-role="ok"]').addEventListener('click', submit);
      input.addEventListener('keydown', function (e) {
        if (e.key === 'Enter') submit();
      });
      setTimeout(function () { if (input) input.select(); }, 40);
    });
  }

  /* Создание плейлиста. Если передан трек — сразу кладём его внутрь:
     это путь «в плейлист → новый плейлист», самый частый случай. */
  async function createPlaylist(track) {
    var name = await promptDialog(t('playlists.create.title'), t('playlists.name'), '', t('playlists.create'));
    if (!name) return;

    if (demo) {
      var newId = 'pl-' + Date.now();
      UI.data.playlists.items.push({
        id: newId, name: name, createdAt: 0, updatedAt: 0,
        trackCount: track ? 1 : 0
      });
      UI.toast(t('toast.playlistCreated'), 'success');
      if (track) UI.toast(t('toast.addedToPlaylist'), 'success');
      if (AppState.get().view === 'playlists') UI.render({ keepScroll: true });
      return;
    }

    try {
      var created = await api.localPlaylistCreate(name);
      var id = created && (created.id || created.Id);
      if (track && track.fileId && id) {
        await api.localPlaylistAddTrack(id, track);
      }
      UI.toast(t('toast.playlistCreated'), 'success');
      loadPlaylists();
    } catch (e) {
      UI.toast(errorText(e), 'error');
    }
  }

  async function renamePlaylist(id, currentName) {
    var name = await promptDialog(t('playlists.rename'), t('playlists.name'), currentName || '', t('modal.save'));
    if (!name) return;
    if (demo) {
      var list = UI.data.playlists.items;
      for (var i = 0; i < list.length; i++) {
        if (String(list[i].id) === String(id)) list[i].name = name;
      }
      if (UI.data.localPlaylist.meta && String(UI.data.localPlaylist.meta.id) === String(id)) {
        UI.data.localPlaylist.meta.name = name;
      }
      UI.toast(t('toast.playlistRenamed'), 'success');
      UI.render({ keepScroll: true });
      return;
    }
    try {
      await api.localPlaylistRename(id, name);
      UI.toast(t('toast.playlistRenamed'), 'success');
      if (AppState.get().view === 'localPlaylist') openLocalPlaylist(id);
      else loadPlaylists();
    } catch (e) {
      UI.toast(errorText(e), 'error');
    }
  }

  async function deletePlaylist(id) {
    var ok = await UI.confirm(t('playlists.delete'), t('playlists.delete.confirm'), t('playlists.delete'), true);
    if (!ok) return;
    if (demo) {
      UI.data.playlists.items = UI.data.playlists.items.filter(function (p) {
        return String(p.id) !== String(id);
      });
      UI.toast(t('toast.playlistDeleted'), 'info');
      navigate('playlists');
      return;
    }
    try {
      await api.localPlaylistDelete(id);
      UI.toast(t('toast.playlistDeleted'), 'info');
      navigate('playlists');
    } catch (e) {
      UI.toast(errorText(e), 'error');
    }
  }

  async function addToPlaylist(track) {
    if (!track || !track.fileId) return;

    var list = UI.data.playlists.items;
    if (!list.length) {
      if (demo) {
        list = demoPlaylists();
        UI.data.playlists.items = list;
      } else {
        try {
          var all = await api.localPlaylistsList();
          list = Array.isArray(all) ? all : (all && all.items) || [];
          UI.data.playlists.items = list;
        } catch (e) {
          UI.toast(errorText(e), 'error');
          return;
        }
      }
    }

    if (!list.length) {
      // Пустой список плейлистов — предлагать нечего, сразу создаём.
      createPlaylist(track);
      return;
    }

    var body = '<div class="modal__list">';
    for (var i = 0; i < list.length; i++) {
      body += '<button class="modal__item" data-role="pl" data-id="' + UI.esc(list[i].id) + '">' +
        '<span class="cover">' + I_note() + '</span>' +
        '<span><span>' + UI.esc(list[i].name || '') + '</span><br>' +
        '<small>' + UI.esc(UI.plural(list[i].trackCount || 0)) + '</small></span>' +
        '</button>';
    }
    body += '</div>' +
      '<button class="modal__item" data-role="new" style="margin-top:8px">' +
      '<span class="cover">+</span><span>' + UI.esc(t('playlists.new')) + '</span></button>';

    var modal = UI.openModal({
      title: t('playlists.addTo'),
      body: body,
      foot: '<button class="btn" data-modal-close>' + UI.esc(t('modal.close')) + '</button>'
    });

    modal.addEventListener('click', async function (e) {
      var target = e.target.closest('[data-role]');
      if (!target) return;

      if (target.getAttribute('data-role') === 'new') {
        UI.closeModal();
        createPlaylist(track);
        return;
      }

      var id = target.getAttribute('data-id');
      if (demo) {
        UI.toast(t('toast.addedToPlaylist'), 'success');
        UI.closeModal();
        return;
      }
      try {
        await api.localPlaylistAddTrack(id, track);
        UI.toast(t('toast.addedToPlaylist'), 'success');
        UI.closeModal();
      } catch (err) {
        UI.toast(errorText(err), 'error');
      }
    });
  }

  function I_note() {
    return '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6" ' +
      'stroke-linecap="round" stroke-linejoin="round" aria-hidden="true" style="width:16px;height:16px">' +
      '<path d="M9 18V6l10-2v12"/><circle cx="6.5" cy="18" r="2.5"/><circle cx="16.5" cy="16" r="2.5"/></svg>';
  }

  function showTrackMenu(track) {
    if (!track) return;

    var savedLabel = track.isSaved ? t('track.saved') : t('track.save');
    var body =
      '<div class="modal__list">' +
      '<button class="modal__item" data-role="save">' +
      '<span class="cover">' + (track.isSaved ? I_heart() : I_heart()) + '</span>' +
      '<span>' + UI.esc(savedLabel) + '</span></button>' +
      '<button class="modal__item" data-role="download">' +
      '<span class="cover">' + I_download() + '</span>' +
      '<span>' + UI.esc(t('track.download')) + '</span></button>' +
      '<button class="modal__item" data-role="addto">' +
      '<span class="cover">+</span>' +
      '<span>' + UI.esc(t('track.more')) + '</span></button>' +
      '</div>';

    var modal = UI.openModal({
      title: track.title || t('track.actions'),
      body: body,
      foot: '<button class="btn" data-modal-close>' + UI.esc(t('modal.close')) + '</button>'
    });

    modal.addEventListener('click', function (e) {
      var target = e.target.closest('[data-role]');
      if (!target) return;
      var role = target.getAttribute('data-role');
      UI.closeModal();
      if (role === 'save') toggleSave(track);
      else if (role === 'download') enqueueTrack(track);
      else if (role === 'addto') addToPlaylist(track);
    });
  }

  function I_heart() {
    return '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" ' +
      'stroke-linecap="round" stroke-linejoin="round" aria-hidden="true" style="width:16px;height:16px">' +
      '<path d="M12 20s-7-4.4-7-9.3A4.2 4.2 0 0 1 12 7a4.2 4.2 0 0 1 7 3.7C19 15.6 12 20 12 20z"/></svg>';
  }

  function I_download() {
    return '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" ' +
      'stroke-linecap="round" stroke-linejoin="round" aria-hidden="true" style="width:16px;height:16px">' +
      '<path d="M12 4v10"/><path d="M8 11l4 4 4-4"/><path d="M5 19h14"/></svg>';
  }

  function showQueue() {
    var q = Player.getQueue();
    var at = Player.getIndex();

    if (!q.length) {
      UI.toast(t('player.queueEmpty'), 'info');
      return;
    }

    var body = '<div class="modal__list">';
    for (var i = 0; i < q.length; i++) {
      var tr = q[i];
      body += '<button class="modal__item" data-role="q" data-index="' + i + '">' +
        '<span style="width:22px;text-align:right;color:var(--text-faint);font-size:12px">' +
        (i === at ? '▶' : (i + 1)) + '</span>' +
        '<span><span>' + UI.esc(tr.title || '') + '</span><br>' +
        '<small>' + UI.esc(tr.artist || t('track.unknownArtist')) + '</small></span>' +
        '</button>';
    }
    body += '</div>';

    var modal = UI.openModal({
      title: t('player.queue'),
      body: body,
      foot: '<button class="btn" data-modal-close>' + UI.esc(t('modal.close')) + '</button>'
    });

    modal.addEventListener('click', function (e) {
      var item = e.target.closest('[data-role="q"]');
      if (!item) return;
      Player.playIndex(Number(item.getAttribute('data-index')));
      UI.closeModal();
    });
  }

  /* -------------------------------------------------------------------
     Настройки: сохранение
     ------------------------------------------------------------------- */

  var saveTimer = 0;

  function saveSettings(patch) {
    var s = AppState.get().settings || {};
    var next = {};
    for (var k in s) if (Object.prototype.hasOwnProperty.call(s, k)) next[k] = s[k];
    for (var p in patch) if (Object.prototype.hasOwnProperty.call(patch, p)) next[p] = patch[p];

    AppState.set({ settings: next });

    // Эквалайзер применяется сразу, а не после ответа сервера: иначе
    // ползунок двигается, а звук меняется через полсекунды.
    if (global.Equalizer) {
      try { global.Equalizer.configure(next); } catch (e) { /* без звука не остаёмся */ }
    }

    // Громкость и повтор меняются часто (каждый пиксель слайдера) —
    // склеиваем записи в одну на 400 мс.
    clearTimeout(saveTimer);
    saveTimer = setTimeout(function () {
      api.settingsSet(next).catch(function () { /* настройки не критичны */ });
    }, 400);
  }

  /// Усиления полос из настроек в массив чисел.
  ///
  /// Строка "0,2,-3,..." — потому что так поле переживает старые settings.json
  /// без миграции. Мусор (пусто, NaN, лишние значения) превращается в 0 дБ.
  function eqGainsFromSettings(s) {
    var bands = (global.Equalizer && global.Equalizer.bands) ? global.Equalizer.bands() : [];
    var raw = String((s && s.equalizerBands) || '').split(',');
    var out = [];

    for (var i = 0; i < bands.length; i++) {
      var v = parseFloat(raw[i]);
      out.push(isFinite(v) ? Math.max(-12, Math.min(12, v)) : 0);
    }

    return out;
  }

  /* -------------------------------------------------------------------
     Drawer на телефоне
     ------------------------------------------------------------------- */
  function openDrawer() {
    var sb = document.getElementById('sidebar');
    var scrim = document.getElementById('scrim');
    var btn = document.getElementById('btn-menu');
    if (!sb) return;
    sb.classList.add('is-open');
    if (scrim) scrim.hidden = false;
    if (btn) btn.setAttribute('aria-expanded', 'true');
  }

  function closeDrawer() {
    var sb = document.getElementById('sidebar');
    var scrim = document.getElementById('scrim');
    var btn = document.getElementById('btn-menu');
    if (sb) sb.classList.remove('is-open');
    if (scrim) scrim.hidden = true;
    if (btn) btn.setAttribute('aria-expanded', 'false');
  }

  function toggleDrawer() {
    var sb = document.getElementById('sidebar');
    if (!sb) return;
    if (sb.classList.contains('is-open')) closeDrawer();
    else openDrawer();
  }

  /* -------------------------------------------------------------------
     Загрузки: батчинг событий
     ------------------------------------------------------------------- */

  function updateDlBadge() {
    var badge = document.getElementById('nav-dl-badge');
    if (!badge) return;
    var items = UI.data.downloads.items || [];
    var active = 0;
    for (var i = 0; i < items.length; i++) {
      if (items[i].state === 'running' || items[i].state === 'queued') active++;
    }
    if (active > 0) {
      badge.hidden = false;
      badge.textContent = String(active);
    } else {
      badge.hidden = true;
    }
  }

  /* События прогресса приходят десятками в секунду. Перерисовывать список
     на каждое — гарантированные тормоза, поэтому не чаще 4 раз в секунду. */
  function scheduleDownloadsPatch() {
    if (dlPatchQueued) return;
    dlPatchQueued = true;
    dlPatchTimer = setTimeout(function () {
      dlPatchQueued = false;
      // Новый файл в очереди нельзя «пропатчить» — строки ещё нет,
      // поэтому такие обновления требуют полного рендера (тоже батчем).
      if (dlNeedsRender) {
        dlNeedsRender = false;
        if (AppState.get().view === 'downloads') UI.render({ keepScroll: true });
      } else {
        UI.patchDownloads();
      }
      updateDlBadge();
    }, 250);
  }

  function upsertDownload(d) {
    var items = UI.data.downloads.items;
    for (var i = 0; i < items.length; i++) {
      if (items[i].fileId === d.fileId) {
        // Пустые/отсутствующие поля не затирают уже известные: событие
        // download.done приходит без title, и раньше заголовок в списке
        // превращался в 32-символьный fileId прямо на глазах.
        for (var k in d) {
          if (!Object.prototype.hasOwnProperty.call(d, k)) continue;
          if (d[k] === undefined || d[k] === null || d[k] === '') continue;
          items[i][k] = d[k];
        }
        return;
      }
    }
    items.push(d);
  }

  /* -------------------------------------------------------------------
     События моста
     ------------------------------------------------------------------- */

  function bindEvents() {
    bridge.on('download.progress', function (d) {
      if (!d || !d.fileId) return;
      var items = UI.data.downloads.items;
      var found = null;
      for (var i = 0; i < items.length; i++) {
        if (items[i].fileId === d.fileId) { found = items[i]; break; }
      }
      if (!found) {
        found = {
          fileId: d.fileId, title: d.title || d.fileId, state: d.state || 'running',
          receivedBytes: 0, totalBytes: 0, bytesPerSecond: 0, errorCode: '', errorMessage: ''
        };
        items.push(found);
        dlNeedsRender = true;
      }
      found.state = d.state || 'running';
      found.receivedBytes = Number(d.received) || 0;
      found.totalBytes = Number(d.total) || found.totalBytes || 0;
      found.bytesPerSecond = Number(d.bytesPerSecond) || 0;
      if (d.title) found.title = d.title;

      AppState.set({ downloads: items.slice() });
      scheduleDownloadsPatch();
    });

    bridge.on('download.done', function (d) {
      if (!d || !d.fileId) return;
      upsertDownload({
        fileId: d.fileId,
        title: d.title || d.fileId,
        state: 'done',
        receivedBytes: Number(d.sizeBytes) || 0,
        totalBytes: Number(d.sizeBytes) || 0,
        bytesPerSecond: 0,
        errorCode: '',
        errorMessage: ''
      });

      // Галочка в плеере зажигается только здесь: до этого файла на диске
      // ещё не было, и кнопка честно показывала стрелку.
      // Очередь держит свои копии треков, снятые до загрузки, — иначе при
      // переходе на этот трек стрелка снова стала бы «не скачано».
      var q = Player.getQueue();
      for (var qi = 0; qi < q.length; qi++) {
        if (q[qi] && q[qi].fileId === d.fileId) q[qi].isCached = true;
      }
      var cur = Player.getCurrent();
      var isCurrent = !!(cur && cur.fileId === d.fileId);
      refreshCachedFlags(d.fileId, true);
      if (isCurrent) Player.refreshActions();

      if (isCurrent || AppState.get().view === 'downloads') UI.render({ keepScroll: true });
      scheduleDownloadsPatch();
    });

    bridge.on('download.failed', function (d) {
      if (!d || !d.fileId) return;
      upsertDownload({
        fileId: d.fileId,
        title: d.title || d.fileId,
        state: 'failed',
        receivedBytes: 0,
        totalBytes: 0,
        bytesPerSecond: 0,
        errorCode: d.code || 'unknown',
        errorMessage: d.message || ''
      });

      // Неудача не должна оставить залитую галочку: файла нет.
      var qf = Player.getQueue();
      for (var fi = 0; fi < qf.length; fi++) {
        if (qf[fi] && qf[fi].fileId === d.fileId) qf[fi].isCached = false;
      }
      var cur = Player.getCurrent();
      refreshCachedFlags(d.fileId, false);
      if (cur && cur.fileId === d.fileId) Player.refreshActions();

      if (AppState.get().view === 'downloads') UI.render({ keepScroll: true });
      scheduleDownloadsPatch();
    });

    bridge.on('library.changed', function () {
      loadLibrarySilently();
    });

    bridge.on('toast', function (d) {
      if (!d || !d.message) return;
      var level = d.level === 'error' ? 'error' : d.level === 'warn' ? 'warn' : 'info';
      UI.toast(d.message, level);
    });

    bridge.on('log', function (d) {
      // Панели журнала в UI нет — пишем в консоль, чтобы не терять хвост.
      if (global.console && d && d.message) {
        var fn = d.level === 'error' ? 'error' : d.level === 'warn' ? 'warn' : 'log';
        global.console[fn]('[' + (d.scope || 'APP') + '] ' + d.message);
      }
    });

    bridge.on('network', function (d) {
      var online = !!(d && d.online);
      AppState.set({ online: online });
      document.body.classList.toggle('is-offline', !online);
      var status = document.querySelector('.sidebar__status');
      if (status) status.parentNode.classList.toggle('is-offline', !online);
      if (!online) UI.toast(t('toast.offline'), 'warn');
    });

    // Платформа сама сообщает, что файл больше не отдаётся (истёк/удалён).
    // Если это текущий трек — честно говорим и идём дальше по очереди.
    bridge.on('track.unavailable', function (d) {
      if (!d || !d.fileId) return;
      var cur = Player.getCurrent();
      if (cur && cur.fileId === d.fileId) {
        UI.toast(t('player.unavailable'), 'error');
        Player.next(false);
      }
    });

    /* --- кнопки в системном плеере (шторка, экран блокировки, наушники) ---
       Платформа присылает только «что нажали», а действие выполняет тот же
       код, что и кнопки в интерфейсе. Поэтому поведение не разъезжается:
       починили в плеере — починилось и в шторке. */
    bridge.on('player.command', function (d) {
      var action = d && d.action;

      if (action === 'toggle') {
        Player.toggle();
      } else if (action === 'next') {
        Player.next(false);
      } else if (action === 'prev') {
        Player.prev();
      }
    });
  }

  /* -------------------------------------------------------------------
     Глобальные действия (делегирование на document)
     ------------------------------------------------------------------- */

  function bindGlobalActions() {
    document.addEventListener('click', function (e) {
      // Клик уже обработан внутри #view: ui.js останавливает всплытие, но
      // старые WebView могут его не поддержать. Без этой проверки «Назад»
      // срабатывал дважды: к моменту всплытия кнопка уже вне #view, потому
      // что обработчик действия успел перерисовать экран.
      if (e.__mmmmHandled) return;

      var el = e.target.closest('[data-action]');
      if (!el) return;
      // Клики внутри #view уже обработаны ui.js — не дублируем.
      if (document.getElementById('view').contains(el)) return;

      var action = el.getAttribute('data-action');

      switch (action) {
        case 'nav':
          navigate(el.getAttribute('data-view') || 'genres', {});
          break;
        case 'nav-toggle':
          toggleDrawer();
          break;
        case 'search-clear':
          clearSearch();
          break;
        case 'toggle-theme':
          toggleTheme();
          break;
        case 'back':
          // Единая точка: тот же обработчик, что и системная «назад»
          // на Android. Иначе кнопка в шапке и кнопка телефона ведут
          // в разные места — классическая рассинхронизация.
          handleBack();
          break;
        default:
          break;
      }
    });

    document.addEventListener('keydown', function (e) {
      if (e.key === 'Escape') {
        closeDrawer();
        UI.closeModal();
      }
    });
  }

  function toggleTheme() {
    var s = AppState.get().settings || {};
    var next = s.theme === 'light' ? 'dark' : 'light';
    var patch = { theme: next };
    saveSettings(patch);
    applyTheme(next);
  }

  function clearSearch() {
    var input = document.getElementById('search-input');
    var box = document.getElementById('searchbox');
    if (input) input.value = '';
    if (box) box.classList.remove('has-value');
    if (AppState.get().view === 'search') runSearch('');
  }

  /* Горячие клавиши: пробел и стрелки. Если фокус в поле ввода —
     не вмешиваемся, иначе невозможно набрать название с пробелом. */
  function bindHotkeys() {
    document.addEventListener('keydown', function (e) {
      var tag = (e.target && e.target.tagName) || '';
      var typing = tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT' ||
        (e.target && e.target.isContentEditable);
      // Пробел и стрелки на кнопке принадлежат кнопке, а не плееру.
      if (typing || tag === 'BUTTON' || tag === 'A') return;
      if (e.ctrlKey || e.metaKey || e.altKey) return;

      if (e.key === ' ' || e.code === 'Space') {
        e.preventDefault();
        Player.toggle();
      } else if (e.key === 'ArrowRight') {
        // Список треков использует только стрелки вверх/вниз, так что
        // влево/вправо свободны для переключения трека.
        e.preventDefault();
        Player.next(false);
      } else if (e.key === 'ArrowLeft') {
        e.preventDefault();
        Player.prev();
      } else if (e.key === '/' && !e.shiftKey) {
        e.preventDefault();
        var input = document.getElementById('search-input');
        if (input) input.focus();
      }
    });
  }

  /* -------------------------------------------------------------------
     Действия для ui.js
     ------------------------------------------------------------------- */

  function buildActions() {
    return {
      'nav-toggle': function () { toggleDrawer(); },
      'track-play': function (ds) {
        playFromList(ds.list, Number(ds.index));
      },
      play: function (ds, el) {
        var row = el.closest('.track');
        if (row) playFromList(row.getAttribute('data-list'), Number(row.getAttribute('data-index')));
      },
      save: function (ds, el) {
        var row = el.closest('.track');
        var list = UI.getList(row.getAttribute('data-list'));
        var track = list[Number(row.getAttribute('data-index'))];
        toggleSave(track);
      },
      download: function (ds, el) {
        var row = el.closest('.track');
        var list = UI.getList(row.getAttribute('data-list'));
        enqueueTrack(list[Number(row.getAttribute('data-index'))]);
      },
      addto: function (ds, el) {
        var row = el.closest('.track');
        var list = UI.getList(row.getAttribute('data-list'));
        addToPlaylist(list[Number(row.getAttribute('data-index'))]);
      },
      'track-menu': function (ds, el) {
        var row = el.closest('.track');
        var list = UI.getList(row.getAttribute('data-list'));
        showTrackMenu(list[Number(row.getAttribute('data-index'))]);
      },
      'open-genre': function (ds, el) {
        navigate('genre', {
          keyword: el.getAttribute('data-keyword'),
          title: el.getAttribute('data-title')
        });
      },
      'genre-tab': function (ds, el) {
        var g = UI.data.genre;
        var tab = el.getAttribute('data-tab');
        if (g.tab === tab) return;
        g.tab = tab;
        g.items = [];
        g.offset = 0;
        g.hasMore = false;
        // Ошибка прошлой вкладки не должна остаться на новой: иначе
        // «Повторить» от одного запроса висит над другим.
        g.loadError = null;
        loadGenrePage(true);
      },
      'open-playlist': function (ds, el) {
        navigate('playlist', { id: el.getAttribute('data-id') });
      },
      'open-local-playlist': function (ds, el) {
        navigate('localPlaylist', { id: el.getAttribute('data-id') });
      },
      'open-artist': function (ds, el) {
        navigate('artist', { q: el.getAttribute('data-q') });
      },
      'load-more': function () {
        var view = AppState.get().view;
        if (view === 'genre') loadGenrePage(false);
        else if (view === 'playlist') loadPlaylistPage(false);
        else if (view === 'artist') loadArtistPage(false);
      },
      back: function () {
        handleBack();
      },
      'play-all': function () {
        var view = AppState.get().view;
        var items = view === 'playlist' ? UI.data.playlist.items
          : view === 'artist' ? UI.data.artist.items
            : UI.data.localPlaylist.items;
        if (!items || !items.length) {
          UI.toast(t('player.queueEmpty'), 'info');
          return;
        }
        Player.setQueue(items, 0);
      },
      'download-all': function () {
        var items = AppState.get().view === 'playlist'
          ? UI.data.playlist.items : UI.data.localPlaylist.items;
        enqueueAll(items);
      },
      'open-url': function (ds, el) {
        var url = el.getAttribute('data-url');
        if (!url) return;
        api.openUrl(url).catch(function (e) { UI.toast(errorText(e), 'error'); });
      },
      'library-filter': function (ds, el) {
        UI.data.library.filter = el.getAttribute('data-filter');
        loadLibrary();
      },
      'library-sort': function (ds, el) {
        UI.data.library.sort = el.value;
        loadLibrary();
      },
      'playlist-create': function () { createPlaylist(); },
      'playlist-rename': function (ds, el) {
        var id = el.getAttribute('data-id');
        var meta = UI.data.localPlaylist.meta || {};
        renamePlaylist(id, meta.name || '');
      },
      'playlist-delete': function (ds, el) {
        deletePlaylist(el.getAttribute('data-id'));
      },
      'download-cancel': function (ds, el) {
        var id = el.getAttribute('data-file-id');
        api.downloadCancel(id).then(function () {
          UI.toast(t('toast.downloadCancelled'), 'info');
          loadDownloads();
        }).catch(function (e) { UI.toast(errorText(e), 'error'); });
      },
      'download-retry': function (ds, el) {
        var id = el.getAttribute('data-file-id');
        api.downloadEnqueue([id]).then(function () {
          loadDownloads();
        }).catch(function (e) { UI.toast(errorText(e), 'error'); });
      },
      'toggle-setting': function (ds, el) {
        var field = el.getAttribute('data-field');
        var s = AppState.get().settings || {};
        var on = !s[field];
        var patch = {};
        patch[field] = on;
        saveSettings(patch);
        UI.render({ keepScroll: true });
      },
      'setting': function (ds, el) {
        var field = el.getAttribute('data-field');
        var raw = el.value;
        var value = raw;
        if (field === 'cacheLimitBytes' || field === 'maxParallelDownloads') value = Number(raw);
        var patch = {};
        patch[field] = value;
        saveSettings(patch);
        if (field === 'theme') applyTheme(value);
        if (field === 'language') setLanguage(value);
        UI.render({ keepScroll: true });
      },
      'setting-volume': function (ds, el) {
        Player.setVolume(Number(el.value) / 100, true);
        el.style.setProperty('--val', Number(el.value) + '%');
      },

      // Полоса эквалайзера. Перерисовку НЕ вызываем: она заменила бы
      // <input type="range"> под пальцем, и перетаскивание срывалось бы
      // на первом же пикселе. Обновляем только подпись значения.
      'eq-band': function (ds, el) {
        var idx = Number(el.getAttribute('data-band'));
        var val = Math.max(-12, Math.min(12, Number(el.value) || 0));
        var gains = eqGainsFromSettings(AppState.get().settings || {});

        if (!isFinite(idx) || idx < 0 || idx >= gains.length) return;
        gains[idx] = val;

        var db = document.querySelector('[data-eq-db="' + idx + '"]');
        if (db) db.textContent = (val > 0 ? '+' : '') + val;

        saveSettings(global.Equalizer
          ? global.Equalizer.patchForGains(gains)
          : { equalizerBands: gains.join(',') });
      },

      'eq-preamp': function (ds, el) {
        var val = Math.max(-12, Math.min(12, Number(el.value) || 0));

        var out = document.querySelector('[data-eq-preamp]');
        if (out) out.textContent = (val > 0 ? '+' : '') + val + ' ' + t('settings.eq.db');

        saveSettings({ equalizerPreamp: val });
      },

      'eq-preset': function (ds, el) {
        var name = el.value;
        if (!name || name === 'custom' || !global.Equalizer) return;

        var gains = global.Equalizer.presetGains(name);
        var patch = global.Equalizer.patchForGains(gains);
        patch.equalizerPreset = name;

        saveSettings(patch);
        UI.render({ keepScroll: true });
      },

      'eq-reset': function () {
        saveSettings({
          equalizerPreset: 'flat',
          equalizerBands: '0,0,0,0,0,0,0,0,0,0',
          equalizerPreamp: 0
        });
        UI.render({ keepScroll: true });
      },
      'cache-clear': function () {
        api.cacheClear(true).then(function () {
          UI.toast(t('toast.cacheCleared'), 'success');
          loadSettings();
        }).catch(function (e) { UI.toast(errorText(e), 'error'); });
      },
      'cache-clear-all': function () {
        UI.confirm(t('settings.clearAll'), t('settings.clearAll.confirm'), t('settings.clearAll'), true)
          .then(function (ok) {
            if (!ok) return;
            return api.cacheClear(false).then(function () {
              UI.toast(t('toast.cacheCleared'), 'success');
              loadSettings();
            });
          })
          .catch(function (e) { UI.toast(errorText(e), 'error'); });
      },
      'pick-folder': function () {
        api.pickFolder().then(function (res) {
          var dir = res && (res.dir || res.path || res);
          if (typeof dir === 'string' && dir) {
            saveSettings({ downloadDir: dir });
            UI.render({ keepScroll: true });
          }
        }).catch(function (e) { UI.toast(errorText(e), 'error'); });
      },
      'reveal-folder': function () {
        api.revealFolder().catch(function (e) { UI.toast(errorText(e), 'error'); });
      },
      'retry': function () {
        bootstrap();
      },

      // Кнопки на экране ошибки списка. Без этих обработчиков «Повторить»
      // рисовалась, но клик молча терялся: действие есть в разметке, а в
      // buildActions() его не было.
      'retry-genre': function () {
        loadGenrePage(true);
      },
      'retry-genres': function () {
        loadGenres();
      },
      // Экран плейлиста/артиста тоже умеет ошибаться сетью — «Повторить»
      // должна работать так же, как у жанров.
      'retry-playlist': function () {
        loadPlaylistPage(true);
      },
      'retry-artist': function () {
        loadArtistPage(true);
      }
    };
  }

  /* -------------------------------------------------------------------
     Поиск: ввод с задержкой
     ------------------------------------------------------------------- */

  function bindSearch() {
    var input = document.getElementById('search-input');
    var box = document.getElementById('searchbox');
    if (!input) return;

    input.addEventListener('input', function () {
      var q = input.value.trim();
      if (box) box.classList.toggle('has-value', !!input.value);

      clearTimeout(searchTimer);
      searchTimer = setTimeout(function () {
        if (!q) {
          if (AppState.get().view === 'search') runSearch('');
          return;
        }
        navigate('search', { query: q });
        runSearch(q);
      }, 320);
    });

    input.addEventListener('keydown', function (e) {
      if (e.key === 'Enter') {
        e.preventDefault();
        var q = input.value.trim();
        if (!q) return;
        if (AppState.get().view !== 'search') navigate('search', { query: q });
        runSearch(q);
      } else if (e.key === 'Escape') {
        input.blur();
      }
    });
  }

  /* -------------------------------------------------------------------
     Старт
     ------------------------------------------------------------------- */

  function showBannerIfMock() {
    if (!bridge.isMock) return;
    var el = document.createElement('div');
    el.className = 'toast toast--warn mock-banner';
    var bar = document.createElement('span');
    bar.className = 'toast__bar';
    var text = document.createElement('span');
    text.textContent = t('banner.browser');
    el.appendChild(bar);
    el.appendChild(text);
    document.body.appendChild(el);
    setTimeout(function () {
      el.style.transition = 'opacity 200ms ease';
      el.style.opacity = '0';
      setTimeout(function () { if (el.parentNode) el.parentNode.removeChild(el); }, 240);
    }, 8000);
  }

  var bound = false;

  function bindAll() {
    if (bound) return;
    bound = true;
    bindEvents();
    bindGlobalActions();
    bindHotkeys();
    bindSearch();
  }

  /* Демо: мост недоступен (обычный браузер). Показываем вёрстку
     на локальных данных, чтобы её можно было проверить без сборки. */
  function startDemo() {
    demo = true;

    var defaults = {
      cacheLimitBytes: 0,
      downloadDir: '',
      organizeByArtist: false,
      preferHq: false,
      maxParallelDownloads: 2,
      theme: 'dark',
      language: lang,
      volume: 0.8
    };
    AppState.set({ settings: defaults, online: false });
    applyTheme('dark');

    bindAll();

    var ver = document.getElementById('app-version');
    if (ver) ver.textContent = 'MMMM demo';
    var plat = document.getElementById('app-platform');
    if (plat) plat.textContent = 'browser';

    navigate('genres');
    showBannerIfMock();
  }

  async function bootstrap() {
    try {
      await bridge.ready();

      // Язык по умолчанию — русский, чтобы текст был до загрузки настроек.
      await setLanguage('ru');

      appInfo = await api.appInfo();

      // Кладём в общее состояние: экран настроек берёт оттуда платформу и
      // каталог скачивания по умолчанию. Без этого «Папка по умолчанию»
      // показывалась словами, а не путём, и кнопки выбора папки были видны
      // на Android, где их нет.
      UI.data.appInfo = appInfo;

      var ver = document.getElementById('app-version');
      if (ver) ver.textContent = 'MMMM ' + (appInfo.version || '');
      var plat = document.getElementById('app-platform');
      if (plat) plat.textContent = appInfo.platform || bridge.platform;

      var s = await api.settingsGet();
      AppState.set({ settings: s || {} });

      // Эквалайзер восстанавливается до первого play: AudioContext ещё
      // «спит», но граф уже собран, и первый трек звучит сразу с настройками.
      if (global.Equalizer) {
        try { global.Equalizer.configure(s || {}); } catch (e) { /* не критично */ }
      }

      applyTheme((s && s.theme) || 'dark');
      if (s && s.language) await setLanguage(s.language);

      var vol = s && typeof s.volume === 'number' ? s.volume : 0.8;
      AppState.set({ volume: vol });
      Player.setVolume(vol, false);

      bindAll();

      document.body.classList.toggle('is-offline', appInfo.online === false);

      navigate('genres');
    } catch (e) {
      // Мост недоступен — это браузер, а не поломка приложения.
      if (bridge.isMock) {
        startDemo();
        return;
      }
      // Иначе показываем код, а не пустой экран.
      showError(e);
    }
  }

  function start() {
    UI.init({ t: t, actions: buildActions() });

    Player.init({
      t: t,
      volume: 0.8,
      demo: bridge.isMock,
      toast: UI.toast,
      saveSettings: saveSettings,
      onTrack: function (track, playing) {
        if (track) UI.highlight(track.fileId, playing);
      },
      onQueue: showQueue,
      /* «…» в плеере — то же меню, что у строки трека: второй рендер
         разъедется с первым при первой же правке. */
      onMore: showTrackMenu,
      /* Списки держат свои копии трека; после сохранения из плеера их
         надо поправить, иначе сердце в строке останется пустым. */
      onSaved: function (track, saved) {
        refreshSavedFlags(track.fileId, saved);
        UI.render({ keepScroll: true });
        loadLibrarySilently();
      }
    });

    // Кнопки темы/настроек в топбаре обрабатываются делегированием,
    // а шестерёнка ведёт на экран настроек через data-view.
    var themeBtn = document.getElementById('btn-theme');
    if (themeBtn) {
      themeBtn.setAttribute('data-action', 'toggle-theme');
    }

    bootstrap();
  }

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', start);
  } else {
    start();
  }

  global.app = {
    navigate: navigate,
    t: t,
    setLanguage: setLanguage,
    applyTheme: applyTheme,
    search: runSearch
  };
})(window);
