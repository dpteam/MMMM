/* =====================================================================
   ui.js — рендеринг экранов.

   Правила, которые нельзя нарушать:
     * данные из сети попадают в HTML только через esc();
     * ссылки — только http/https, иначе не выводим;
     * иконки — инлайн SVG, никаких внешних шрифтов и CDN.
   ===================================================================== */

(function (global) {
  'use strict';

  var api = global.api;
  var AppState = global.AppState;

  var root = null;
  var scrim = null;
  var toastsEl = null;
  var modalRoot = null;

  var T = function (key, fallback) { return fallback != null ? fallback : key; };
  var actions = {};
  var lists = {};
  var listSeq = 0;

  /* Данные экранов. state.js хранит глобальное (очередь, библиотеку,
     настройки), а здесь — то, что нужно только текущему экрану. */
  var data = {
    genres: [],
    genresLoading: false,
    genre: {
      keyword: '', title: '', info: null, tab: 'tracks',
      items: [], offset: 0, hasMore: false, total: -1, loading: false
    },
    playlist: { id: '', meta: null, items: [], offset: 0, hasMore: false, loading: false },
    artist: { q: '', meta: null, items: [], offset: 0, hasMore: false, loading: false },
    search: {
      query: '', local: [], remote: [], truncated: false,
      redirectedToArtist: '', busy: false, remoteBusy: false
    },
    library: { items: [], filter: 'all', sort: 'added', loading: false },
    playlists: { items: [], loading: false },
    localPlaylist: { id: '', meta: null, items: [], loading: false },
    downloads: { items: [], loading: false },
    settings: { stats: null, loading: false },
    error: null
  };

  /* -------------------------------------------------------------------
     Иконки (инлайн, 24x24, stroke=currentColor)
     ------------------------------------------------------------------- */

  var I = {
    play: '<svg class="icon-play" viewBox="0 0 24 24" fill="currentColor" aria-hidden="true"><path d="M8 5.5v13l11-6.5z"/></svg>',
    pause: '<svg class="icon-pause" viewBox="0 0 24 24" fill="currentColor" aria-hidden="true"><path d="M7 5h3.5v14H7zM13.5 5H17v14h-3.5z"/></svg>',
    music: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M9 18V6l10-2v12"/><circle cx="6.5" cy="18" r="2.5"/><circle cx="16.5" cy="16" r="2.5"/></svg>',
    download: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M12 4v10"/><path d="M8 11l4 4 4-4"/><path d="M5 19h14"/></svg>',
    heart: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M12 20s-7-4.4-7-9.3A4.2 4.2 0 0 1 12 7a4.2 4.2 0 0 1 7 3.7C19 15.6 12 20 12 20z"/></svg>',
    heartFill: '<svg viewBox="0 0 24 24" fill="currentColor" aria-hidden="true"><path d="M12 20s-7-4.4-7-9.3A4.2 4.2 0 0 1 12 7a4.2 4.2 0 0 1 7 3.7C19 15.6 12 20 12 20z"/></svg>',
    warn: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M12 4.5 2.8 20h18.4z"/><path d="M12 10v4"/><circle cx="12" cy="17" r="0.6" fill="currentColor"/></svg>',
    plus: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" aria-hidden="true"><path d="M12 5v14M5 12h14"/></svg>',
    check: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M5 12.5l4.5 4.5L19 7"/></svg>',
    close: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" aria-hidden="true"><path d="M7 7l10 10M17 7L7 17"/></svg>',
    external: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M14 4h6v6"/><path d="M20 4l-9 9"/><path d="M18 14v5a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1V7a1 1 0 0 1 1-1h5"/></svg>',
    trash: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M4 7h16"/><path d="M9 7V5h6v2"/><path d="M6 7l1 13h10l1-13"/></svg>',
    edit: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M4 20h4L20 8l-4-4L4 16z"/></svg>',
    folder: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"/></svg>',
    empty: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><circle cx="11" cy="11" r="7"/><path d="M20 20l-4-4"/></svg>',
    note: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M9 18V6l10-2v12"/><circle cx="6.5" cy="18" r="2.5"/><circle cx="16.5" cy="16" r="2.5"/></svg>',
    album: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6" aria-hidden="true"><circle cx="12" cy="12" r="9"/><circle cx="12" cy="12" r="2.6"/></svg>'
  };

  /* -------------------------------------------------------------------
     Экранирование и форматирование
     ------------------------------------------------------------------- */

  function esc(s) {
    return String(s == null ? '' : s).replace(/[&<>"']/g, function (c) {
      return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c];
    });
  }

  /* Ссылка выводится только если это http/https. javascript: и data:
     из чужого JSON — прямой путь к XSS. */
  function safeUrl(url) {
    if (!url) return '';
    var s = String(url);
    if (!/^https?:\/\//i.test(s)) return '';
    return esc(s);
  }

  function fmtTime(sec) {
    sec = Math.max(0, Math.floor(Number(sec) || 0));
    var m = Math.floor(sec / 60);
    var s = sec % 60;
    return m + ':' + (s < 10 ? '0' : '') + s;
  }

  function fmtBytes(bytes) {
    var b = Number(bytes) || 0;
    if (b <= 0) return '0';
    var units = ['B', 'KB', 'MB', 'GB', 'TB'];
    var i = 0;
    while (b >= 1024 && i < units.length - 1) {
      b /= 1024;
      i++;
    }
    return (b >= 10 || i === 0 ? Math.round(b) : b.toFixed(1)) + ' ' + units[i];
  }

  function fmtSpeed(bps) {
    if (!bps) return '';
    return fmtBytes(bps) + '/s';
  }

  /* Русская форма числа: 1 трек / 2 трека / 5 треков. Английский
     словарь даёт one/few/many, так что формула одна на оба языка. */
  function plural(count) {
    var n = Math.abs(Number(count) || 0);
    var key;
    if (n % 10 === 1 && n % 100 !== 11) key = 'unit.track.one';
    else if (n % 10 >= 2 && n % 10 <= 4 && !(n % 100 >= 12 && n % 100 <= 14)) key = 'unit.track.few';
    else key = 'unit.track.many';
    return n + ' ' + T(key);
  }

  /* -------------------------------------------------------------------
     Мелкие компоненты
     ------------------------------------------------------------------- */

  function coverHtml(url, cls, alt, icon) {
    var u = safeUrl(url);
    var c = 'cover ' + (cls || '');
    var inner = u
      ? '<img src="' + u + '" alt="' + esc(alt || '') + '" loading="lazy" decoding="async">'
      : (icon || I.music);
    return '<div class="' + c + '">' + inner + '</div>';
  }

  function skeletonRows(n) {
    var out = '';
    for (var i = 0; i < n; i++) {
      out += '<div class="sk-row">' +
        '<div class="skeleton sk-round"></div>' +
        '<div class="skeleton sk-img"></div>' +
        '<div><div class="skeleton sk-line" style="width:62%"></div>' +
        '<div class="skeleton sk-line sk-short" style="margin-top:6px"></div></div>' +
        '<div class="skeleton sk-line" style="width:36px"></div>' +
        '</div>';
    }
    return '<div class="list" aria-hidden="true">' + out + '</div>';
  }

  function skeletonCards(n) {
    var out = '';
    for (var i = 0; i < n; i++) {
      out += '<div><div class="skeleton sk-card"></div>' +
        '<div class="skeleton sk-line" style="width:70%;margin-top:10px"></div></div>';
    }
    return '<div class="grid grid--cards" aria-hidden="true">' + out + '</div>';
  }

  function emptyHtml(title, hint, icon) {
    return '<div class="empty">' +
      '<div class="empty__icon">' + (icon || I.empty) + '</div>' +
      '<div class="empty__title">' + esc(title) + '</div>' +
      (hint ? '<div>' + esc(hint) + '</div>' : '') +
      '</div>';
  }

  /* -------------------------------------------------------------------
     Ошибка загрузки — отдельно от «пусто»

     Зачем: раньше сбой сети приводил к тому же экрану, что и отсутствие
     музыки («Здесь пусто. Попробуйте другой жанр»). Человек с плохим
     интернетом читал это как «жанр пустой» и шёл искать причину не там.
     Проверено на телефоне с неработающим DNS: именно так и выглядело.

     Теперь ошибка говорит, что случилось, и даёт кнопку «Повторить».
     ------------------------------------------------------------------- */
  function errorHtml(text, retryAction) {
    return '<div class="empty">' +
      '<div class="empty__icon">' + I.warn + '</div>' +
      // Заголовок именно «не удалось загрузить»: раньше здесь стояло
      // «Не удалось запустить приложение», и при обрыве сети на экране
      // жанра человек читал, что приложение не запустилось.
      '<div class="empty__title">' + esc(T('error.loadFailed', T('error.title'))) + '</div>' +
      '<div>' + esc(text || T('error.unknown')) + '</div>' +
      '<button class="btn btn--primary btn--sm" data-action="' + esc(retryAction || 'retry') + '" ' +
      'style="margin-top:16px">' + esc(T('error.retry')) + '</button>' +
      '</div>';
  }

  /**
   * Отрисовать блок списка: ошибка, пусто или контент.
   * Один вход, чтобы во всех экранах порядок проверок был одинаковым:
   * ошибка важнее пустоты, пустота важнее скелетона.
   */
  function listStateHtml(data, emptyTitle, emptyHint, emptyIcon, retryAction) {
    if (data && data.loadError) return errorHtml(data.loadError, retryAction);
    return emptyHtml(emptyTitle, emptyHint, emptyIcon);
  }

  function viewHead(title, subtitle, extra) {
    return '<div class="view-head">' +
      '<div><h1>' + esc(title) + '</h1>' +
      (subtitle ? '<p>' + esc(subtitle) + '</p>' : '') + '</div>' +
      (extra || '') + '</div>';
  }

  function backButton() {
    return '<button class="btn btn--ghost btn--sm" data-action="back">' +
      '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M15 6l-6 6 6 6"/></svg>' +
      esc(T('view.back')) + '</button>';
  }

  function backRow() {
    return '<div class="row" style="margin-bottom:12px">' + backButton() + '</div>';
  }

  var listTokens = [];
  var LIST_CACHE_MAX = 120;

  function registerList(tracks) {
    var token = 'l' + (++listSeq);
    lists[token] = tracks || [];
    listTokens.push(token);

    // Держим ограниченное число токенов, чтобы не копить ссылки на массивы,
    // но не сносим всё разом: на экране одновременно живёт 1-2 списка.
    while (listTokens.length > LIST_CACHE_MAX) {
      var old = listTokens.shift();
      if (old !== token) delete lists[old];
    }
    return token;
  }

  function getList(token) {
    return lists[token] || [];
  }

  function trackRow(track, i, token) {
    var cur = global.Player && global.Player.getCurrent();
    var isCurrent = !!(cur && track && cur.fileId === track.fileId);
    var isPlaying = isCurrent && AppState.get().playing;

    var artist = track.artist
      ? '<button class="link" data-action="open-artist" data-q="' + esc(track.artist) + '">' +
        esc(track.artist) + '</button>'
      : '<span>' + esc(T('track.unknownArtist')) + '</span>';

    var album = track.album
      ? '<span class="dot-sep">·</span><span>' + esc(track.album) + '</span>'
      : '';

    var cached = track.isCached
      ? '<span class="badge-cached" title="' + esc(T('track.cached')) + '">' + I.check + '</span>'
      : '';

    var hq = track.isHq ? '<span class="badge-hq">HQ</span>' : '';

    var savedIcon = track.isSaved ? I.heartFill : I.heart;
    var savedCls = track.isSaved ? ' is-on' : '';

    var dur = track.durationText || fmtTime(track.durationSeconds);

    return '<div class="track' + (isPlaying ? ' is-playing' : '') +
      (track.isRestricted || !track.fileId ? ' is-restricted' : '') + '" data-action="play"' +
      ' data-file-id="' + esc(track.fileId) + '"' +
      ' data-list="' + esc(token) + '" data-index="' + i + '"' +
      ' tabindex="' + (i === 0 ? '0' : '-1') + '">' +
      '<button class="track__play" data-action="play" aria-label="' +
      esc(T('track.play')) + '">' + I.play + I.pause + '</button>' +
      coverHtml(track.coverUrl, 'cover--track', track.album || track.title) +
      '<div class="track__main" data-action="play">' +
      '<div class="track__title">' + esc(track.title || '') + ' ' + hq + cached + '</div>' +
      '<div class="track__sub">' + (track.isRestricted || !track.fileId ? esc(T('track.unavailable')) + ' · ' : '') + artist + album + '</div>' +
      '</div>' +
      '<span class="track__dur">' + esc(dur) + '</span>' +
      '<div class="track__actions">' +
      '<button class="icon-btn icon-btn--sm' + savedCls + '" data-action="save" aria-label="' +
      esc(track.isSaved ? T('track.saved') : T('track.save')) + '" aria-pressed="' +
      (track.isSaved ? 'true' : 'false') + '">' + savedIcon + '</button>' +
      '<button class="icon-btn icon-btn--sm" data-action="download" aria-label="' +
      esc(T('track.download')) + '">' + I.download + '</button>' +
      (AppState.get().view === 'localPlaylist' && !global.bridge.isMock
        ? '<button class="icon-btn icon-btn--sm" data-action="remove-local-track" aria-label="' + esc(T('playlists.removeTrack')) + '">' + I.trash + '</button>'
        : '<button class="icon-btn icon-btn--sm" data-action="addto" aria-label="' + esc(T('track.more')) + '">' + I.plus + '</button>') +
      '</div>' +
      '<button class="icon-btn icon-btn--sm track__menu" data-action="track-menu" aria-label="' +
      esc(T('track.actions')) + '">' +
      '<svg viewBox="0 0 24 24" fill="currentColor" aria-hidden="true">' +
      '<circle cx="5" cy="12" r="1.7"/><circle cx="12" cy="12" r="1.7"/><circle cx="19" cy="12" r="1.7"/></svg>' +
      '</button>' +
      '</div>';
  }

  function trackList(tracks) {
    if (!tracks || !tracks.length) return '';
    var token = registerList(tracks);
    var rows = '';
    for (var i = 0; i < tracks.length; i++) {
      rows += trackRow(tracks[i], i, token);
    }
    return '<div class="list">' +
      '<div class="list__head" aria-hidden="true"><span></span><span></span>' +
      '<span>' + esc(T('list.title')) + '</span><span>' + esc(T('list.time')) + '</span>' +
      '<span></span><span></span></div>' +
      rows + '</div>';
  }

  /* -------------------------------------------------------------------
     Экраны
     ------------------------------------------------------------------- */

  function renderGenres() {
    var body;
    if (data.genresLoading && !data.genres.length) {
      body = skeletonCards(12);
    } else if (!data.genres.length) {
      body = listStateHtml(data.genresState, T('empty.title'), T('genres.empty'), I.empty, 'retry-genres');
    } else {
      body = '<div class="grid grid--genres">';
      for (var i = 0; i < data.genres.length; i++) {
        var g = data.genres[i];
        body += '<button class="genre-card" data-action="open-genre" data-keyword="' +
          esc(g.keyword) + '" data-title="' + esc(g.title || g.keyword) + '">' +
          '<span class="genre-card__name">' + esc(g.title || g.keyword) + '</span>' +
          '<span class="genre-card__hint">' + esc(T('genres.open')) + '</span>' +
          '</button>';
      }
      body += '</div>';
    }

    return '<section class="view">' +
      viewHead(T('view.genres.title'), T('view.genres.subtitle')) +
      body + '</section>';
  }

  function renderGenre() {
    var g = data.genre;
    var info = g.info || {};
    var similar = Array.isArray(info.similars) ? info.similars : [];

    var tabs = ['tracks', 'albums', 'artists', 'playlists'];
    var tabHtml = '<div class="tabs" role="tablist">';
    for (var i = 0; i < tabs.length; i++) {
      tabHtml += '<button class="tab' + (g.tab === tabs[i] ? ' is-active' : '') +
        '" role="tab" aria-selected="' + (g.tab === tabs[i] ? 'true' : 'false') +
        '" data-action="genre-tab" data-tab="' + tabs[i] + '">' +
        esc(T('tab.' + tabs[i])) + '</button>';
    }
    tabHtml += '</div>';

    var similarHtml = '';
    if (similar.length) {
      similarHtml = '<div class="chips" style="margin-bottom:18px">';
      for (var s = 0; s < similar.length; s++) {
        var sTitle = similar[s].title || similar[s].name || similar[s].keyword || '';
        similarHtml += '<button class="chip chip--sm" data-action="open-genre" data-keyword="' +
          esc(similar[s].keyword) + '" data-title="' + esc(sTitle) +
          '">' + esc(sTitle) + '</button>';
      }
      similarHtml += '</div>';
    }

    var body = '';
    if (g.loading && !g.items.length) {
      body = g.tab === 'tracks' ? skeletonRows(8) : skeletonCards(8);
    } else if (!g.items.length) {
      // Свой текст на каждую вкладку. Общий «Здесь пусто. Попробуйте другой
      // жанр» врал: у половины «мёртвых» тегов контент есть, просто в
      // другой вкладке.
      var emptyHint = T('genre.empty.' + g.tab, T('empty.hint'));
      body = listStateHtml(g, T('empty.title'), emptyHint, I.empty, 'retry-genre');
    } else if (g.tab === 'tracks') {
      body = (g.fromPlaylists ? '<p class="muted">' + esc(T('genre.fromPlaylists')) + '</p>' : '') + trackList(g.items);
    } else if (g.tab === 'albums' || g.tab === 'playlists') {
      body = '<div class="grid grid--cards">';
      for (var a = 0; a < g.items.length; a++) {
        body += playlistCard(g.items[a]);
      }
      body += '</div>';
    } else {
      body = '<div class="grid grid--cards">';
      for (var r = 0; r < g.items.length; r++) {
        body += artistCard(g.items[r]);
      }
      body += '</div>';
    }

    var more = '';
    if (g.hasMore) {
      more = '<div class="row" style="justify-content:center;margin-top:22px">' +
        '<button class="btn" data-action="load-more"' + (g.loading ? ' disabled' : '') + '>' +
        esc(g.loading ? T('list.loading') : T('list.more')) + '</button></div>';
    }

    return '<section class="view">' +
      backRow() +
      viewHead(g.title || g.keyword, T('view.genre.subtitle')) +
      similarHtml + tabHtml + body + more + '</section>';
  }

  function playlistCard(p) {
    var kind = p.isAlbum ? T('playlist.kind.album') : T('playlist.kind.playlist');
    var sub = p.ownerName || kind;
    if (p.year) sub += ' · ' + p.year;
    return '<button class="card" data-action="open-playlist" data-id="' + esc(p.id) + '">' +
      coverHtml(p.coverUrlBig || p.coverUrl, 'cover--card', p.name, I.album) +
      '<div class="card__title">' + esc(p.name || '') + '</div>' +
      '<div class="card__sub">' + esc(sub) + '</div>' +
      '</button>';
  }

  function artistCard(a) {
    return '<button class="card" data-action="open-artist" data-q="' + esc(a.name || '') + '">' +
      coverHtml(a.avatarUrl || a.avatarUrlBig, 'cover--card cover--artist', a.name, I.music) +
      '<div class="card__title">' + esc(a.name || '') + '</div>' +
      '<div class="card__sub">' + esc(T('artist.card')) + '</div>' +
      '</button>';
  }

  function renderPlaylist() {
    var p = data.playlist;
    var meta = p.meta || {};
    var cover = meta.coverUrlBig || meta.coverUrl;

    var disabled = !p.items.length || p.loading || p.collecting ? ' disabled' : '';
    var head = '<div class="hero">' +
      coverHtml(cover, 'cover--hero', meta.name, I.album) +
      '<div class="hero__meta">' +
      '<div class="hero__kind">' + esc(meta.isAlbum ? T('playlist.kind.album') : T('playlist.kind.playlist')) + '</div>' +
      '<h1 class="hero__title">' + esc(meta.name || '') + '</h1>' +
      '<div class="hero__sub">' +
      (meta.ownerName ? esc(meta.ownerName) + ' · ' : '') +
      esc(p.collecting || (!p.items.length && p.loading) ? T('list.loading') : p.loadError && !p.items.length ? '' : plural(p.hasMore ? Math.max(meta.trackCount || 0, p.items.length) : p.items.length)) +
      '</div>' +
      '<div class="row">' +
      '<button class="btn btn--primary" data-action="play-all"' + disabled + '>' + I.play + esc(T('playlist.playAll')) + '</button>' +
      '<button class="btn" data-action="download-all"' + disabled + '>' + I.download + esc(T('playlist.downloadAll')) + '</button>' +
      (safeUrl(meta.pageUrl) ? '<button class="btn btn--ghost" data-action="open-url" data-url="' +
        safeUrl(meta.pageUrl) + '">' + I.external + esc(T('playlist.openWeb')) + '</button>' : '') +
      '</div></div></div>';

    var body;
    if (p.loading && !p.items.length) body = skeletonRows(10);
    else if (!p.items.length) body = listStateHtml(p, T('empty.title'), T('playlist.empty'), I.empty, 'retry-playlist');
    else body = trackList(p.items);

    var more = p.hasMore
      ? '<div class="row" style="justify-content:center;margin-top:22px">' +
        '<button class="btn" data-action="load-more"' + (p.loading ? ' disabled' : '') + '>' +
        esc(p.loading ? T('list.loading') : T('list.more')) + '</button></div>'
      : '';

    return '<section class="view">' + backRow() + head + body + more + '</section>';
  }

  function renderArtist() {
    var a = data.artist;
    var meta = a.meta || {};

    var head = '<div class="hero">' +
      coverHtml(meta.avatarUrlBig || meta.avatarUrl, 'cover--hero cover--artist', meta.name, I.music) +
      '<div class="hero__meta">' +
      '<div class="hero__kind">' + esc(T('artist.kind')) + '</div>' +
      '<h1 class="hero__title">' + esc(meta.name || a.q) + '</h1>' +
      (meta.playCount ? '<div class="hero__sub">' + esc(T('artist.playcount')) + ': ' +
        esc(Number(meta.playCount).toLocaleString()) + '</div>' : '') +
      '<div class="row">' +
      '<button class="btn btn--primary" data-action="play-all">' + I.play + esc(T('artist.playTop')) + '</button>' +
      (safeUrl(meta.page) ? '<button class="btn" data-action="open-url" data-url="' + safeUrl(meta.page) + '">' +
        I.external + esc(T('artist.open')) + '</button>' : '') +
      '</div></div></div>';

    var body;
    if (a.loading && !a.items.length) body = skeletonRows(8);
    else if (!a.items.length) body = listStateHtml(a, T('empty.title'), T('artist.empty'), I.empty, 'retry-artist');
    else body = trackList(a.items);

    var more = a.hasMore ? '<div class="row" style="justify-content:center;margin-top:22px">' +
      '<button class="btn" data-action="load-more"' + (a.loading ? ' disabled' : '') + '>' +
      esc(a.loading ? T('list.loading') : T('list.more')) + '</button></div>' : '';
    return '<section class="view">' + backRow() + head + body + more + '</section>';
  }

  function renderSearch() {
    var s = data.search;
    var q = s.query || '';

    var head = viewHead(T('view.search.title'), q ? '"' + q + '"' : T('view.search.subtitle'));

    if (!q) {
      return '<section class="view">' + head +
        emptyHtml(T('search.hint'), T('search.hint.sub'), I.empty) + '</section>';
    }

    var localBlock;
    if (s.localError) localBlock = errorHtml(s.localError, 'retry-search');
    else if (s.busy) localBlock = skeletonRows(2);
    else if (s.local.length) {
      localBlock = trackList(s.local);
    } else {
      localBlock = emptyHtml(T('search.local.empty'), '', I.note);
    }

    var remoteBlock;
    if (s.remoteBusy && !s.remote.length) {
      remoteBlock = skeletonRows(4);
    } else if (s.remote.length) {
      var shown = s.truncated
        ? '<p class="muted" style="margin:0 0 10px;font-size:12px">' +
          esc(T('search.shown').replace('{n}', s.remote.length)) + '</p>'
        : '';
      remoteBlock = shown + trackList(s.remote) +
        '<p class="muted" style="margin:14px 0 0;font-size:12px">' +
        esc(T('search.note')) + '</p>';
    } else {
      remoteBlock = listStateHtml(s, T('search.empty'), '', I.empty, 'retry-search');
    }

    // mail.ru иногда уводит запрос на страницу артиста — это не ошибка,
    // а полезный факт, о котором стоит сказать прямо.
    var redirectBlock = '';
    if (s.redirectedToArtist) {
      redirectBlock = '<div class="chips" style="margin:0 0 10px">' +
        '<button class="chip chip--sm" data-action="open-artist" data-q="' +
        esc(s.redirectedToArtist) + '">' + esc(T('search.redirected')) + ': ' +
        esc(s.redirectedToArtist) + '</button></div>';
    }

    return '<section class="view">' + head +
      '<h2 class="panel__title" style="margin:6px 0 10px">' + esc(T('search.local')) + '</h2>' +
      localBlock +
      '<h2 class="panel__title" style="margin:26px 0 10px">' + esc(T('search.remote')) + '</h2>' +
      redirectBlock + remoteBlock +
      '</section>';
  }

  function renderLibrary() {
    var l = data.library;

    var filters = [
      { id: 'all', label: T('library.filter.all') },
      { id: 'downloaded', label: T('library.filter.downloaded') }
    ];
    var chips = '<div class="chips" style="margin-bottom:14px">';
    for (var i = 0; i < filters.length; i++) {
      chips += '<button class="chip' + (l.filter === filters[i].id ? ' is-active' : '') +
        '" data-action="library-filter" data-filter="' + filters[i].id + '">' +
        esc(filters[i].label) + '</button>';
    }
    chips += '</div>';

    var sorts = ['added', 'artist', 'title'];
    var sortSelect = '<select class="input" data-change="library-sort" aria-label="' +
      esc(T('library.sort')) + '">';
    for (var s = 0; s < sorts.length; s++) {
      sortSelect += '<option value="' + sorts[s] + '"' +
        (l.sort === sorts[s] ? ' selected' : '') + '>' +
        esc(T('library.sort.' + sorts[s])) + '</option>';
    }
    sortSelect += '</select>';

    var head = viewHead(T('view.library.title'),
      l.items.length ? plural(l.items.length) : T('view.library.subtitle'),
      '<div class="row">' + sortSelect + '</div>');

    var body;
    if (l.loading && !l.items.length) body = skeletonRows(10);
    else if (!l.items.length) {
      body = listStateHtml(l, T('library.empty'),
        l.filter === 'downloaded' ? T('library.empty.downloaded') : T('library.empty.hint'), I.heart, 'retry-library');
    } else body = trackList(l.items);

    return '<section class="view">' + head + chips + body + '</section>';
  }

  function renderPlaylists() {
    var p = data.playlists;
    var head = viewHead(T('view.playlists.title'), T('view.playlists.subtitle'),
      '<button class="btn btn--primary" data-action="playlist-create">' + I.plus +
      esc(T('playlists.new')) + '</button>');

    var body;
    if (p.loading && !p.items.length) body = skeletonCards(6);
    else if (!p.items.length) {
      body = listStateHtml(p, T('playlists.empty'), T('playlists.empty.hint'), I.note, 'retry-playlists');
    } else {
      body = '<div class="grid grid--playlists">';
      for (var i = 0; i < p.items.length; i++) {
        var pl = p.items[i];
        body += '<button class="card" data-action="open-local-playlist" data-id="' + esc(pl.id) + '">' +
          '<div class="cover cover--card">' + I.note + '</div>' +
          '<div class="card__title">' + esc(pl.name || '') + '</div>' +
          '<div class="card__sub">' + esc(plural(pl.trackCount || 0)) + '</div>' +
          '</button>';
      }
      body += '</div>';
    }

    return '<section class="view">' + head + body + '</section>';
  }

  function renderLocalPlaylist() {
    var p = data.localPlaylist;
    var meta = p.meta || {};

    var head = '<div class="view-head">' +
      '<div><h1>' + esc(meta.name || '') + '</h1>' +
      '<p>' + esc(p.loading ? T('list.loading') : plural(p.items.length)) + '</p></div>' +
      '<div class="row">' +
      (p.items.length ? '<button class="btn btn--primary" data-action="play-all">' + I.play + esc(T('playlist.playAll')) + '</button>' +
        '<button class="btn" data-action="download-all">' + I.download + esc(T('playlist.downloadAll')) + '</button>' : '') +
      '<button class="btn btn--ghost btn--sm" data-action="playlist-rename" data-id="' + esc(meta.id || p.id) + '">' +
      I.edit + esc(T('playlists.rename')) + '</button>' +
      '<button class="btn btn--danger btn--sm" data-action="playlist-delete" data-id="' + esc(meta.id || p.id) + '">' +
      I.trash + esc(T('playlists.delete')) + '</button>' +
      '</div></div>';

    var body;
    if (p.loading && !p.items.length) body = skeletonRows(8);
    else if (!p.items.length) body = listStateHtml(p, T('playlists.tracks.empty'), T('playlists.tracks.empty.hint'), I.note, 'retry-local');
    else body = trackList(p.items);

    return '<section class="view">' + backRow() + head + body + '</section>';
  }

  function downloadRow(d) {
    var state = d.state || 'queued';
    var pct = d.totalBytes > 0 ? Math.min(100, (d.receivedBytes / d.totalBytes) * 100) : 0;
    var cls = state === 'done' ? ' is-done' : state === 'failed' ? ' is-failed' : '';

    var sub = '';
    if (state === 'running') {
      sub = fmtBytes(d.receivedBytes) + ' / ' + fmtBytes(d.totalBytes) +
        (d.bytesPerSecond ? ' · ' + fmtSpeed(d.bytesPerSecond) : '');
    } else if (state === 'failed') {
      sub = d.errorCode ? T('error.' + d.errorCode, d.errorMessage || T('error.unknown')) : (d.errorMessage || '');
    } else {
      sub = T('downloads.state.' + state);
    }

    var action = '';
    if (state === 'running' || state === 'queued') {
      action = '<button class="icon-btn icon-btn--sm" data-action="download-cancel" data-file-id="' +
        esc(d.fileId) + '" aria-label="' + esc(T('downloads.cancel')) + '">' + I.close + '</button>';
    } else if (state === 'failed' || state === 'cancelled') {
      action = '<button class="icon-btn icon-btn--sm" data-action="download-retry" data-file-id="' +
        esc(d.fileId) + '" aria-label="' + esc(T('downloads.retry')) + '">' + I.download + '</button>';
    }

    return '<div class="dl-row' + cls + '" data-file-id="' + esc(d.fileId) + '">' +
      '<div><div class="dl-row__title">' + esc(d.title || d.fileId) + '</div>' +
      '<div class="dl-row__sub" data-role="sub">' + esc(sub) + '</div>' +
      '<div class="bar"><div class="bar__fill" data-role="fill" style="width:' + pct.toFixed(1) + '%"></div></div></div>' +
      '<div class="dl-row__state" data-role="state">' + Math.round(pct) + '%</div>' +
      '<div>' + action + '</div>' +
      '</div>';
  }

  function renderDownloads() {
    var d = data.downloads;
    var head = viewHead(T('view.downloads.title'), T('view.downloads.subtitle'));

    var body;
    if (d.loading && !d.items.length) body = skeletonRows(5);
    else if (!d.items.length) body = emptyHtml(T('downloads.empty'), T('downloads.empty.hint'), I.download);
    else {
      body = '';
      for (var i = 0; i < d.items.length; i++) body += downloadRow(d.items[i]);
    }

    return '<section class="view">' + head + body + '</section>';
  }

  function settingField(name, hint, control) {
    return '<div class="field"><div class="field__label">' +
      '<div class="field__name">' + esc(name) + '</div>' +
      (hint ? '<div class="field__hint">' + esc(hint) + '</div>' : '') +
      '</div><div class="field__control">' + control + '</div></div>';
  }

  function renderSettings() {
    var s = AppState.get().settings || {};
    var stats = data.settings.stats || {};

    var themes = ['dark', 'light', 'auto'];
    var themeSelect = '<select class="input" data-change="setting" data-field="theme" aria-label="' +
      esc(T('settings.theme')) + '">';
    for (var i = 0; i < themes.length; i++) {
      themeSelect += '<option value="' + themes[i] + '"' +
        ((s.theme || 'dark') === themes[i] ? ' selected' : '') + '>' +
        esc(T('settings.theme.' + themes[i])) + '</option>';
    }
    themeSelect += '</select>';

    var langs = ['ru', 'en'];
    var langSelect = '<select class="input" data-change="setting" data-field="language" aria-label="' +
      esc(T('settings.language')) + '">';
    for (var l = 0; l < langs.length; l++) {
      langSelect += '<option value="' + langs[l] + '"' +
        (s.language === langs[l] ? ' selected' : '') + '>' +
        (langs[l] === 'ru' ? T('lang.ru') : T('lang.en')) + '</option>';
    }
    langSelect += '</select>';

    // 4294967296 (4 ГБ) — значение по умолчанию в SettingsStore. Раньше его
    // не было в списке, и <select> молча выбирал первый пункт: свежая
    // установка показывала «Без ограничения» при реальном лимите 4 ГБ.
    // Текущее значение добавляем всегда, даже если его нет среди вариантов.
    var limits = [0, 536870912, 1073741824, 2147483648, 4294967296, 5368709120, 10737418240];
    var currentLimit = Number(s.cacheLimitBytes) || 0;
    if (limits.indexOf(currentLimit) < 0) limits.push(currentLimit);
    limits.sort(function (a, b) { return a - b; });

    var limitSelect = '<select class="input" data-change="setting" data-field="cacheLimitBytes" aria-label="' +
      esc(T('settings.cache.limit')) + '">';
    for (var c = 0; c < limits.length; c++) {
      limitSelect += '<option value="' + limits[c] + '"' +
        (Number(s.cacheLimitBytes) === limits[c] ? ' selected' : '') + '>' +
        (limits[c] === 0 ? esc(T('settings.cache.unlimited')) : fmtBytes(limits[c])) + '</option>';
    }
    limitSelect += '</select>';

    var parallels = [1, 2, 3, 4, 5, 6, 7, 8];
    var currentParallels = Number(s.maxParallelDownloads) || 2;
    var parallelSelect = '<select class="input" data-change="setting" data-field="maxParallelDownloads" aria-label="' +
      esc(T('settings.parallel')) + '">';
    for (var p = 0; p < parallels.length; p++) {
      parallelSelect += '<option value="' + parallels[p] + '"' +
        (currentParallels === parallels[p] ? ' selected' : '') + '>' +
        parallels[p] + '</option>';
    }
    parallelSelect += '</select>';

    // Если папка не выбрана, показываем РЕАЛЬНЫЙ путь по умолчанию, а не
    // слова «папка по умолчанию»: человек должен видеть, куда упадут файлы,
    // не открывая проводник наугад. Путь приходит из app.info (downloadDir).
    var defaultDir = (data.appInfo && data.appInfo.defaultDownloadDir) || '';
    var dirValue = s.downloadDir
      ? s.downloadDir
      : (defaultDir || T('settings.dir.default'));

    var picker = data.appInfo && data.appInfo.usesDocumentPicker;
    if (picker && s.downloadDir) {
      try { dirValue = decodeURIComponent(s.downloadDir.split('/tree/').pop()).replace(/^primary:/, ''); }
      catch (e) { dirValue = s.downloadDir; }
    }
    if (picker && !s.downloadDir && !defaultDir) dirValue = T('settings.dir.private');
    var dirControl = '<div class="row export-folder">' +
      '<span dir="auto">' + esc(dirValue) + '</span>' +
      '<button class="btn btn--sm" data-action="pick-folder">' + I.folder + esc(T('settings.pick')) + '</button>' +
      (s.downloadDir ? '<button class="btn btn--sm" data-action="default-folder">' + esc(T('settings.dir.default')) + '</button>' : '') +
      (picker ? '' : '<button class="btn btn--sm" data-action="reveal-folder">' + esc(T('settings.reveal')) + '</button>') + '</div>';

    var toggle = function (field, on, label) {
      return '<button class="switch" role="switch" aria-checked="' + (on ? 'true' : 'false') +
        '" aria-label="' + esc(label) + '" data-action="toggle-setting" data-field="' + field + '"></button>';
    };

    // --- Эквалайзер -----------------------------------------------------
    //
    // Ползунки горизонтальные, по два в ряд. Вертикальные выглядели бы
    // «как в плеере», но в Chromium их делает вертикальными либо
    // -webkit-appearance: slider-vertical (устарел), либо writing-mode
    // (поддержка появилась недавно). На телефоне важнее, чтобы работало.
    var eqBands = (global.Equalizer && global.Equalizer.bands)
      ? global.Equalizer.bands()
      : [31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];

    var eqRaw = String(s.equalizerBands || '').split(',');
    var eqGains = [];
    for (var eb = 0; eb < eqBands.length; eb++) {
      var eqv = parseFloat(eqRaw[eb]);
      if (!isFinite(eqv)) eqv = 0;
      eqGains.push(Math.max(-12, Math.min(12, eqv)));
    }

    var presetNames = ['flat', 'rock', 'pop', 'jazz', 'classical', 'bass', 'vocal', 'electronic', 'custom'];
    var presetSelect = '<select class="input" data-change="eq-preset" aria-label="' +
      esc(T('settings.eq.preset')) + '" style="min-width:150px">';
    for (var pn = 0; pn < presetNames.length; pn++) {
      var pname = presetNames[pn];
      // «Свой» — не выбор, а состояние: показываем, но выбрать нельзя.
      var disabled = pname === 'custom' ? ' disabled' : '';
      presetSelect += '<option value="' + pname + '"' +
        ((s.equalizerPreset || 'flat') === pname ? ' selected' : '') + disabled + '>' +
        esc(T('settings.eq.preset.' + pname, pname)) + '</option>';
    }
    presetSelect += '</select>';

    var bandHtml = '';
    for (var bi = 0; bi < eqBands.length; bi++) {
      var hz = eqBands[bi];
      var hzLabel = hz >= 1000 ? (hz / 1000) + 'k' : String(hz);
      var gainVal = eqGains[bi];

      bandHtml += '<label class="eq__band">' +
        '<span class="eq__cap"><span>' + esc(hzLabel) + '</span>' +
        '<span data-eq-db="' + bi + '">' + (gainVal > 0 ? '+' : '') + gainVal + '</span></span>' +
        '<input class="range eq__range" type="range" min="-12" max="12" step="1" value="' + gainVal +
        '" style="--val:' + ((gainVal + 12) * 100 / 24) + '%" data-input="eq-band" data-band="' + bi + '" aria-label="' + esc(hzLabel) + '">' +
        '</label>';
    }

    var preampVal = Number(s.equalizerPreamp) || 0;
    if (!isFinite(preampVal)) preampVal = 0;

    var eqControls =
      '<div class="eq">' +
      '<div class="eq__head">' + presetSelect +
      '<span class="faint" data-eq-preamp>' + (preampVal > 0 ? '+' : '') + preampVal + '&nbsp;' +
      esc(T('settings.eq.db')) + '</span>' +
      '</div>' +
      '<div class="eq__bands">' + bandHtml + '</div>' +
      '<div class="row eq__preamp" style="align-items:center;gap:10px">' +
      '<span class="faint" style="min-width:96px">' + esc(T('settings.eq.preamp')) + '</span>' +
      '<input class="range" type="range" min="-12" max="12" step="1" value="' + preampVal +
      '" data-input="eq-preamp" aria-label="' + esc(T('settings.eq.preamp')) + '" style="flex:1 1 120px;min-width:120px;--val:' + ((preampVal + 12) * 100 / 24) + '%">' +
      '<button class="btn btn--sm" data-action="eq-reset">' + esc(T('settings.eq.reset')) + '</button>' +
      '</div>' +
      '</div>';

    var eqPanel = '<div class="panel"><h2 class="panel__title">' + esc(T('settings.eq')) + '</h2>' +
      settingField(T('settings.eq.enabled'), T('settings.eq.hint'),
        toggle('equalizerEnabled', !!s.equalizerEnabled, T('settings.eq.enabled'))) +
      (s.equalizerEnabled
        ? (global.Equalizer
            ? eqControls
            : '<div class="faint">' + esc(T('settings.eq.unsupported')) + '</div>')
        : '') +
      '</div>';

    var used = stats.totalBytes != null ? fmtBytes(stats.totalBytes) : '—';
    var files = stats.fileCount != null ? String(stats.fileCount) : '—';
    var volumePct = Math.round((typeof s.volume === 'number' ? s.volume : 0.8) * 100);
    var body =
      '<div class="settings">' +

      '<div class="panel"><h2 class="panel__title">' + esc(T('settings.appearance')) + '</h2>' +
      settingField(T('settings.theme'), '', themeSelect) +
      settingField(T('settings.language'), '', langSelect) +
      '</div>' +

      '<div class="panel"><h2 class="panel__title">' + esc(T('settings.playback')) + '</h2>' +
      settingField(T('settings.volume'), '', '<input class="range" type="range" min="0" max="100" step="1" value="' +
        volumePct + '" data-input="setting-volume" aria-label="' +
        esc(T('settings.volume')) + '" style="width:180px;--val:' + volumePct + '%">') +
      '</div>' +

      eqPanel +

      '<div class="panel"><h2 class="panel__title">' + esc(T('settings.downloads')) + '</h2>' +
      settingField(T('settings.dir'), T(picker ? 'settings.dir.picker' : 'settings.dir.hint'), dirControl) +
      settingField(T('settings.organize'), T('settings.organize.hint'),
        toggle('organizeByArtist', !!s.organizeByArtist, T('settings.organize'))) +
      settingField(T('settings.parallel'), '', parallelSelect) +
      '</div>' +

      '<div class="panel"><h2 class="panel__title">' + esc(T('settings.cache')) + '</h2>' +
      settingField(T('settings.cache.used'), files + ' · ' + used, limitSelect) +
      '<div class="row" style="margin-top:6px">' +
      '<button class="btn btn--sm" data-action="cache-clear">' + esc(T('settings.clearKeep')) + '</button>' +
      '<button class="btn btn--danger btn--sm" data-action="cache-clear-all">' + esc(T('settings.clearAll')) + '</button>' +
      '</div></div>' +

      '</div>';

    return '<section class="view">' +
      viewHead(T('view.settings.title'), T('view.settings.subtitle')) + body + '</section>';
  }

  function renderError() {
    var e = data.error || {};
    var code = e.code || 'unknown';
    return '<section class="view">' +
      '<div class="empty" style="padding-top:90px">' +
      '<div class="empty__icon">' + I.empty + '</div>' +
      '<div class="empty__title">' + esc(T('error.title')) + '</div>' +
      '<div>' + esc(T('error.' + code, T('error.unknown'))) + '</div>' +
      '<div class="faint" style="font-size:12px">' + esc(code) + '</div>' +
      '<button class="btn btn--primary" style="margin-top:8px" data-action="retry">' +
      esc(T('error.retry')) + '</button>' +
      '</div></section>';
  }

  /* -------------------------------------------------------------------
     Публичный рендер
     ------------------------------------------------------------------- */

  function render(opts) {
    opts = opts || {};
    if (!root) return;

    var scroll = root.scrollTop;

    // Запоминаем, что было в фокусе: render() заменяет innerHTML целиком, и
    // клавиатурный пользователь после «Показать ещё» или смены сортировки
    // оказывался в начале документа. Возвращаем фокус на тот же элемент.
    var active = document.activeElement;
    var focusKey = null;
    if (active && active !== root && root.contains(active)) {
      focusKey = elementKey(active);
    }

    var view = AppState.get().view;
    var html;

    switch (view) {
      case 'genre': html = renderGenre(); break;
      case 'playlist': html = renderPlaylist(); break;
      case 'artist': html = renderArtist(); break;
      case 'search': html = renderSearch(); break;
      case 'library': html = renderLibrary(); break;
      case 'playlists': html = renderPlaylists(); break;
      case 'localPlaylist': html = renderLocalPlaylist(); break;
      case 'downloads': html = renderDownloads(); break;
      case 'settings': html = renderSettings(); break;
      case 'error': html = renderError(); break;
      default: html = renderGenres();
    }

    root.innerHTML = html;
    if (opts.keepScroll) root.scrollTop = scroll;

    if (focusKey) {
      var candidates = root.querySelectorAll('[data-action], [data-tab], [data-field]');
      for (var i = 0; i < candidates.length; i++) {
        if (elementKey(candidates[i]) !== focusKey) continue;

        try {
          candidates[i].focus({ preventScroll: true });
        } catch (e) {
          // Старые WebView не знают preventScroll — фокус без него.
          candidates[i].focus();
        }

        break;
      }
    }
  }

  // Ключ элемента для восстановления фокуса после перерисовки.
  function elementKey(el) {
    var d = el.dataset || {};
    var row = el.closest('.track');
    return [el.tagName, row ? row.dataset.fileId : '', d.id || '', d.action || '', d.index || '', d.keyword || '', d.field || '',
      d.q || '', d.tab || '', d.filter || ''].join('|');
  }

  function setNav(view) {
    var items = document.querySelectorAll('[data-nav]');
    for (var i = 0; i < items.length; i++) {
      items[i].classList.toggle('is-active', items[i].getAttribute('data-nav') === view);
    }
  }

  /* Подсветка играющей строки без полной перерисовки: иначе список
     прыгает на каждый play/pause. */
  function highlight(fileId, playing) {
    if (!root) return;
    var rows = root.querySelectorAll('.track');
    for (var i = 0; i < rows.length; i++) {
      var on = rows[i].getAttribute('data-file-id') === fileId && playing;
      rows[i].classList.toggle('is-playing', !!on);
      var btn = rows[i].querySelector('.track__play');
      if (btn) btn.setAttribute('aria-label', on ? T('track.pause') : T('track.play'));
    }
  }

  /* Загрузки обновляются событиями часто — патчим только цифры и полоски,
     без innerHTML на весь список. */
  function patchDownloads() {
    if (!root || AppState.get().view !== 'downloads') return;
    var map = {};
    var items = data.downloads.items || [];
    for (var i = 0; i < items.length; i++) map[items[i].fileId] = items[i];

    var rows = root.querySelectorAll('.dl-row');
    for (var r = 0; r < rows.length; r++) {
      var d = map[rows[r].getAttribute('data-file-id')];
      if (!d) continue;
      var pct = d.totalBytes > 0 ? Math.min(100, (d.receivedBytes / d.totalBytes) * 100) : 0;
      var fill = rows[r].querySelector('[data-role="fill"]');
      var stateEl = rows[r].querySelector('[data-role="state"]');
      var subEl = rows[r].querySelector('[data-role="sub"]');
      if (fill) fill.style.width = pct.toFixed(1) + '%';
      if (stateEl) stateEl.textContent = Math.round(pct) + '%';
      if (subEl) {
        subEl.textContent = d.state === 'running'
          ? fmtBytes(d.receivedBytes) + ' / ' + fmtBytes(d.totalBytes) +
            (d.bytesPerSecond ? ' · ' + fmtSpeed(d.bytesPerSecond) : '')
          : (d.state === 'failed'
            ? T('error.' + (d.errorCode || 'unknown'), T('error.unknown'))
            : T('downloads.state.' + d.state));
      }
      rows[r].classList.toggle('is-done', d.state === 'done');
      rows[r].classList.toggle('is-failed', d.state === 'failed');
    }
  }

  /* -------------------------------------------------------------------
     Тосты и модалки
     ------------------------------------------------------------------- */

  function toast(message, level, ms) {
    if (!toastsEl || !message) return;
    var el = document.createElement('div');
    el.className = 'toast toast--' + (level || 'info');
    var bar = document.createElement('span');
    bar.className = 'toast__bar';
    var text = document.createElement('span');
    text.textContent = message;
    el.appendChild(bar);
    el.appendChild(text);
    toastsEl.appendChild(el);

    var ttl = ms || 3200;
    setTimeout(function () {
      el.classList.add('is-hiding');
      setTimeout(function () {
        if (el.parentNode) el.parentNode.removeChild(el);
      }, 200);
    }, ttl);

    // Больше четырёх одновременно — уже стена текста.
    while (toastsEl.children.length > 4) {
      toastsEl.removeChild(toastsEl.firstChild);
    }
  }

  // Что делать при закрытии модалки без явного ответа (Esc, клик по фону,
  // системная «назад» на Android). Без этого промис confirm/prompt висел
  // вечно: замыкание с данными не освобождалось, а будущий код после await
  // никогда бы не выполнился.
  var modalCancel = null;

  function closeModal() {
    if (!modalRoot) return;

    var cancel = modalCancel;
    modalCancel = null;

    modalRoot.innerHTML = '';

    if (cancel) {
      try {
        cancel();
      } catch (e) {
        // Отмена не должна ломать закрытие.
      }
    }
  }

  function openModal(cfg) {
    closeModal();
    var wrap = document.createElement('div');
    // Свой затемняющий слой: drawer на телефоне использует другой элемент,
    // и они не должны гасить друг друга.
    var html =
      '<div class="scrim" data-modal-scrim></div>' +
      '<div class="modal" role="dialog" aria-modal="true" aria-label="' + esc(cfg.title || '') + '">' +
      '<div class="modal__head"><h2 class="modal__title">' + esc(cfg.title || '') + '</h2>' +
      '<button class="icon-btn" data-modal-close aria-label="' + esc(T('modal.close')) + '">' + I.close + '</button></div>' +
      '<div class="modal__body">' + (cfg.body || '') + '</div>' +
      '<div class="modal__foot">' + (cfg.foot || '') + '</div>' +
      '</div>';
    wrap.innerHTML = html;
    modalRoot.appendChild(wrap);

    var modal = wrap.querySelector('.modal');

    modal.addEventListener('click', function (e) {
      var closer = e.target.closest('[data-modal-close]');
      if (closer) closeModal();
    });

    var first = modal.querySelector('input, select, button');
    if (first) setTimeout(function () { first.focus(); }, 30);

    return modal;
  }

  function confirmDialog(title, text, okLabel, danger) {
    return new Promise(function (resolve) {
      var done = false;

      function finish(value) {
        if (done) return;
        done = true;
        modalCancel = null;
        closeModal();
        resolve(value);
      }

      var modal = openModal({
        title: title,
        body: '<p>' + esc(text) + '</p>',
        foot: '<button class="btn" data-modal-close>' + esc(T('modal.cancel')) + '</button>' +
          '<button class="btn ' + (danger ? 'btn--danger' : 'btn--primary') + '" data-role="ok">' +
          esc(okLabel) + '</button>'
      });

      // Закрытие любым способом (Esc, фон, «назад») считается отменой.
      modalCancel = function () { finish(false); };

      modal.querySelector('[data-role="ok"]').addEventListener('click', function () {
        finish(true);
      });
      modal.addEventListener('click', function (e) {
        if (e.target.closest('[data-modal-close]')) finish(false);
      });
    });
  }

  /* -------------------------------------------------------------------
     События
     ------------------------------------------------------------------- */

  function onClick(e) {
    var el = e.target.closest('[data-action]');
    if (!el || !root.contains(el)) return;
    var action = el.getAttribute('data-action');

    // Останавливаем всплытие: обработчик действия может ПЕРЕРИСОВАТЬ #view
    // (например, «Назад» заменяет экран целиком). Тогда к моменту всплытия
    // до document кликнутая кнопка уже не лежит в #view, и глобальный
    // обработчик в app.js считает клик «чужим» и вызывает действие второй
    // раз. Именно из-за этого «Назад» прыгал на два уровня: из pop уводил
    // в «Жанры» вместо Rock.
    if (e.stopPropagation) e.stopPropagation();
    try { e.__mmmmHandled = true; } catch (err) { /* старый WebView */ }

    if (action === 'play') {
      // Строка трека: play обрабатывается отдельно, чтобы взять индекс.
      var row = el.closest('.track');
      if (row && actions['track-play']) {
        actions['track-play']({
          list: row.getAttribute('data-list'),
          index: Number(row.getAttribute('data-index'))
        });
        return;
      }
    }
    if (actions[action]) actions[action](el.dataset || {}, el, e);
  }

  function onChange(e) {
    var el = e.target.closest('[data-change]');
    if (!el) return;
    var action = el.getAttribute('data-change');
    if (actions[action]) actions[action](el.dataset || {}, el, e);
  }

  function onInput(e) {
    var el = e.target.closest('[data-input]');
    if (!el) return;
    var action = el.getAttribute('data-input');
    if (actions[action]) actions[action](el.dataset || {}, el, e);
  }

  function onKeyDown(e) {
    if (e.key === 'Escape') {
      closeModal();
      return;
    }
    var row = e.target.closest ? e.target.closest('.track') : null;
    if (!row) return;

    if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
      e.preventDefault();
      var sib = e.key === 'ArrowDown' ? row.nextElementSibling : row.previousElementSibling;
      while (sib && !sib.classList.contains('track')) {
        sib = e.key === 'ArrowDown' ? sib.nextElementSibling : sib.previousElementSibling;
      }
      if (sib) {
        row.setAttribute('tabindex', '-1');
        sib.setAttribute('tabindex', '0');
        sib.focus();
      }
      return;
    }

    if (e.key === 'Enter' && e.target === row) {
      e.preventDefault();
      var btn = row.querySelector('[data-action="play"]');
      if (btn) btn.click();
    }
  }

  /* Картинки с чужих CDN могут не загрузиться (офлайн) — показываем
     заглушку, а не битую иконку. */
  function onImageError(e) {
    var img = e.target;
    if (!img || img.tagName !== 'IMG') return;
    var box = img.closest('.cover');
    if (box) box.classList.add('is-broken');
  }

  function init(opts) {
    opts = opts || {};
    T = opts.t || T;
    actions = opts.actions || {};

    root = document.getElementById('view');
    scrim = document.getElementById('scrim');
    toastsEl = document.getElementById('toasts');
    modalRoot = document.getElementById('modal-root');

    root.addEventListener('click', onClick);
    root.addEventListener('change', onChange);
    root.addEventListener('input', onInput);
    root.addEventListener('keydown', onKeyDown);
    root.addEventListener('error', onImageError, true);

    if (scrim) {
      scrim.addEventListener('click', function () {
        if (actions['nav-toggle']) actions['nav-toggle']();
      });
    }

    // Клик по фону модалки закрывает её.
    if (modalRoot) {
      modalRoot.addEventListener('click', function (e) {
        if (e.target.hasAttribute && e.target.hasAttribute('data-modal-scrim')) closeModal();
      });
    }
  }

  global.UI = {
    init: init,
    render: render,
    setNav: setNav,
    highlight: highlight,
    patchDownloads: patchDownloads,
    toast: toast,
    openModal: openModal,
    closeModal: closeModal,
    // Регистрирует, что делать при закрытии модалки любым способом, кроме
    // явной кнопки: Esc, клик по фону, системная «назад» на Android.
    // Нужно промисам подтверждения/ввода — иначе они висят вечно.
    setModalCancel: function (fn) { modalCancel = fn; },
    confirm: confirmDialog,
    data: data,
    getList: getList,
    esc: esc,
    safeUrl: safeUrl,
    fmtTime: fmtTime,
    fmtBytes: fmtBytes,
    plural: plural,
    setT: function (fn) { T = fn; }
  };
})(window);
