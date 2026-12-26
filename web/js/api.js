/* =====================================================================
   api.js — тонкая обёртка над командами моста.

   Имена команд — ровно из BridgeContract.Commands. Никаких «улучшений»:
   опечатка в строке даёт молча неработающую кнопку при зелёной сборке.
   Ошибки приводятся к { code, message } (объект, не строка), чтобы UI
   мог перевести код в текст через i18n.
   ===================================================================== */

(function (global) {
  'use strict';

  var b = global.bridge;

  var CMD = {
    APP_INFO: 'app.info',
    APP_OPEN_URL: 'app.openUrl',
    APP_PICK_FOLDER: 'app.pickFolder',
    APP_REVEAL_FOLDER: 'app.revealFolder',
    APP_THEME: 'app.theme',

    CATALOG_GENRES: 'catalog.genres',
    CATALOG_GENRE_TRACKS: 'catalog.genre.tracks',
    CATALOG_GENRE_ALBUMS: 'catalog.genre.albums',
    CATALOG_GENRE_ARTISTS: 'catalog.genre.artists',
    CATALOG_GENRE_PLAYLISTS: 'catalog.genre.playlists',
    CATALOG_GENRE_INFO: 'catalog.genre.info',

    PLAYLIST_GET: 'playlist.get',
    PLAYLIST_TRACKS: 'playlist.tracks',
    TRACK_GET: 'track.get',
    ARTIST_GET: 'artist.get',
    ARTIST_TRACKS: 'artist.tracks',
    RECOMMENDATIONS: 'recommendations.get',

    SEARCH_LOCAL: 'search.local',
    SEARCH_WEB: 'search.web',

    LIBRARY_LIST: 'library.list',
    LIBRARY_ADD: 'library.add',
    LIBRARY_REMOVE: 'library.remove',
    LIBRARY_HAS: 'library.has',

    PLAYLISTS_LIST: 'localPlaylists.list',
    PLAYLISTS_CREATE: 'localPlaylists.create',
    PLAYLISTS_RENAME: 'localPlaylists.rename',
    PLAYLISTS_DELETE: 'localPlaylists.delete',
    PLAYLISTS_ADD_TRACK: 'localPlaylists.addTrack',
    PLAYLISTS_REMOVE_TRACK: 'localPlaylists.removeTrack',
    PLAYLISTS_TRACKS: 'localPlaylists.tracks',

    DOWNLOAD_ENQUEUE: 'download.enqueue',
    DOWNLOAD_CANCEL: 'download.cancel',
    DOWNLOAD_LIST: 'download.list',
    CACHE_STATS: 'cache.stats',
    CACHE_CLEAR: 'cache.clear',

    PLAYER_MEDIA_URL: 'player.mediaUrl',
    PLAYER_SET_PLAYING: 'player.setPlaying',

    SETTINGS_GET: 'settings.get',
    SETTINGS_SET: 'settings.set'
  };

  function call(cmd, params) {
    return b.send(cmd, params || {}).then(null, function (e) {
      throw {
        code: (e && e.code) || 'unknown',
        message: (e && e.message) || ''
      };
    });
  }

  /* Пустой ответ (команда без данных) приводим к null, а не к undefined —
     так проще проверять в UI. */
  function value(cmd, params) {
    return call(cmd, params).then(function (data) {
      return data === undefined ? null : data;
    });
  }

  var api = {
    /* --- приложение --- */
    appInfo: function () { return call(CMD.APP_INFO); },
    openUrl: function (url) { return value(CMD.APP_OPEN_URL, { url: url }); },
    pickFolder: function () { return call(CMD.APP_PICK_FOLDER); },
    revealFolder: function () { return value(CMD.APP_REVEAL_FOLDER); },

    // Сообщить платформе тему: на Android от неё зависит цвет иконок в
    // строке статуса (иначе в светлой теме они белые на белом).
    theme: function (name) { return call(CMD.APP_THEME, { theme: name }); },

    /* --- каталог --- */
    genres: function () { return call(CMD.CATALOG_GENRES); },
    genreTracks: function (p) {
      p = p || {};
      return call(CMD.CATALOG_GENRE_TRACKS, {
        keyword: p.keyword || '',
        limit: p.limit || 50,
        offset: p.offset || 0
      });
    },
    genreAlbums: function (p) {
      p = p || {};
      return call(CMD.CATALOG_GENRE_ALBUMS, {
        keyword: p.keyword || '',
        limit: p.limit || 50,
        offset: p.offset || 0
      });
    },
    genreArtists: function (p) {
      p = p || {};
      return call(CMD.CATALOG_GENRE_ARTISTS, {
        keyword: p.keyword || '',
        limit: p.limit || 50,
        offset: p.offset || 0
      });
    },
    genrePlaylists: function (p) {
      p = p || {};
      return call(CMD.CATALOG_GENRE_PLAYLISTS, {
        keyword: p.keyword || '',
        limit: p.limit || 50,
        offset: p.offset || 0
      });
    },
    genreInfo: function (keyword) {
      return call(CMD.CATALOG_GENRE_INFO, { keyword: keyword || '' });
    },

    /* --- плейлисты и треки --- */
    //
    // ВАЖНО: параметр называется playlistId, а не id.
    //
    // "id" в протоколе моста занят идентификатором самого запроса:
    // bridge.js собирает { cmd, id } и затем перезаписывает id своим
    // порядковым номером. Любой параметр с именем id молча превращался в
    // "r17", и C# получал его вместо реального значения. Из-за этого
    // открытие альбома/плейлиста падало с "Invalid parameter: playlist_id",
    // а переименование и удаление локального плейлиста молча ничего не
    // делали. Имена параметров в этом файле не должны совпадать с cmd/id.
    playlistGet: function (id) { return call(CMD.PLAYLIST_GET, { playlistId: id }); },
    playlistTracks: function (p) {
      p = p || {};
      return call(CMD.PLAYLIST_TRACKS, {
        playlistId: p.id,
        limit: p.limit || 50,
        offset: p.offset || 0
      });
    },
    trackGet: function (fileId) { return call(CMD.TRACK_GET, { fileId: fileId }); },
    artistGet: function (q) { return call(CMD.ARTIST_GET, { q: q || '' }); },
    artistTracks: function (p) {
      p = p || {};
      return call(CMD.ARTIST_TRACKS, {
        q: p.q || '',
        limit: p.limit || 50,
        offset: p.offset || 0
      });
    },
    recommendations: function (page) {
      return call(CMD.RECOMMENDATIONS, { page: page || 0 });
    },

    /* --- поиск --- */
    searchLocal: function (query) { return call(CMD.SEARCH_LOCAL, { query: query || '' }); },
    searchWeb: function (query) { return call(CMD.SEARCH_WEB, { query: query || '' }); },

    /* --- библиотека --- */
    libraryList: function (p) {
      p = p || {};
      return call(CMD.LIBRARY_LIST, {
        filter: p.filter || 'all',
        sort: p.sort || 'added'
      });
    },
    libraryAdd: function (track) {
      // TrackDto раскладываем плоско: формат запроса — { cmd, id, ...поля },
      // и C#-обработчик десериализует DTO прямо из запроса.
      return value(CMD.LIBRARY_ADD, track || {});
    },
    libraryRemove: function (fileId) { return value(CMD.LIBRARY_REMOVE, { fileId: fileId }); },
    libraryHas: function (fileId) { return call(CMD.LIBRARY_HAS, { fileId: fileId }); },

    /* --- локальные плейлисты (playlistId — строковый идентификатор плейлиста) --- */
    //
    // Здесь тоже playlistId, а не id: см. комментарий у playlistGet выше.
    localPlaylistsList: function () { return call(CMD.PLAYLISTS_LIST); },
    localPlaylistCreate: function (name) { return call(CMD.PLAYLISTS_CREATE, { name: name }); },
    localPlaylistRename: function (id, name) {
      return value(CMD.PLAYLISTS_RENAME, { playlistId: id, name: name });
    },
    localPlaylistDelete: function (id) { return value(CMD.PLAYLISTS_DELETE, { playlistId: id }); },
    // Передаём объект трека, а не только fileId: метаданные сохраняются в
    // плейлисте снимком. Иначе трек, добавленный из жанра/поиска (его нет в
    // библиотеке), при открытии плейлиста исчезал — показывалась пустота.
    localPlaylistAddTrack: function (id, track) {
      return value(CMD.PLAYLISTS_ADD_TRACK, { playlistId: id, track: track });
    },
    localPlaylistRemoveTrack: function (id, fileId) {
      return value(CMD.PLAYLISTS_REMOVE_TRACK, { playlistId: id, fileId: fileId });
    },

    // Треки локального плейлиста. Отдельная команда: id вида "p_<guid>"
    // на mail.ru не существует, и playlist.tracks для него даёт 404.
    localPlaylistTracks: function (id) {
      return call(CMD.PLAYLISTS_TRACKS, { playlistId: id });
    },

    /* --- загрузки и кэш --- */
    downloadEnqueue: function (tracks) {
      // У альбома уже есть названия и признаки доступности. Повторные запросы
      // метаданных для каждого трека могли занять весь таймаут моста.
      if (tracks && tracks.every(function (x) { return typeof x === 'string'; }))
        return call(CMD.DOWNLOAD_ENQUEUE, { fileIds: tracks });
      return call(CMD.DOWNLOAD_ENQUEUE, { tracks: tracks || [] });
    },
    downloadCancel: function (fileId) { return value(CMD.DOWNLOAD_CANCEL, { fileId: fileId }); },
    downloadList: function () { return call(CMD.DOWNLOAD_LIST); },
    cacheStats: function () { return call(CMD.CACHE_STATS); },
    cacheClear: function (keepSaved) {
      // keepSaved по умолчанию true: очистка кэша не должна стирать
      // сохранённые треки, если пользователь не попросил обратное.
      return value(CMD.CACHE_CLEAR, { keepSaved: keepSaved !== false });
    },

    /* --- воспроизведение --- */
    mediaUrl: function (fileId) { return call(CMD.PLAYER_MEDIA_URL, { fileId: fileId }); },

    // Android: удержать процесс живым и обновить шторку.
    // Windows: пустышка, но вызывать можно на обеих платформах.
    //
    // meta — что показать в системном плеере: название, исполнитель,
    // длительность. Без неё в шторке будет «MMMM играет музыку» вместо
    // названия трека.
    setPlaying: function (playing, meta) {
      meta = meta || {};
      return call(CMD.PLAYER_SET_PLAYING, {
        playing: !!playing,
        title: meta.title || '',
        artist: meta.artist || '',
        coverUrl: meta.coverUrl || '',
        durationMs: meta.durationMs || 0,
        positionMs: meta.positionMs || 0
      });
    },

    /* --- настройки --- */
    settingsGet: function () { return call(CMD.SETTINGS_GET); },
    settingsSet: function (settings) {
      // SettingsDto тоже плоско: поля — это поля запроса.
      return value(CMD.SETTINGS_SET, settings || {});
    }
  };

  global.api = api;
})(window);
