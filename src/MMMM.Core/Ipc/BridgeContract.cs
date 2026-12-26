using System;
using System.Collections.Generic;

namespace MMMM.Core.Ipc
{
    /// <summary>
    /// Протокол моста «UI ↔ платформа». Один файл на все платформы.
    ///
    /// Зачем отдельный контракт, а не строки по месту: UI общий для Windows и
    /// Android, поэтому имя команды, поля запроса и поля ответа обязаны
    /// совпадать байт в байт. Строка, написанная в JS как "library.add" и в C#
    /// как "library.Add", даёт молча неработающую кнопку — самый дорогой вид
    /// ошибки, потому что сборка зелёная.
    ///
    /// Правила:
    ///   * имена команд — только строчные, через точку: "catalog.genre.tracks";
    ///   * запрос: { cmd: string, id?: string, ...поля };
    ///   * ответ: { id, ok: true, data } либо { id, ok: false, error: { code, message } };
    ///   * события: { event: string, data } — без id, их не ждут.
    ///
    /// Ответ на команду приходит ровно один раз и всегда. Это правило
    /// рождается из грабель AutoZapret: обработчик умирал молча, кнопка
    /// оставалась в состоянии «…» навсегда, и снаружи это выглядело как
    /// «приложение зависло».
    /// </summary>
    public static class BridgeContract
    {
        /// <summary>Версия протокола. UI сверяет её при старте и предупреждает о рассинхроне.</summary>
        public const int ProtocolVersion = 1;

        // ------------------------------------------------------------------
        //  Команды
        // ------------------------------------------------------------------

        public static class Commands
        {
            // --- приложение -------------------------------------------------
            /// <summary>Версия, платформа, пути, флаги. Ответ: <see cref="AppInfoDto"/>.</summary>
            public const string AppInfo = "app.info";
            /// <summary>Открыть внешнюю ссылку в системном браузере. { url }.</summary>
            public const string AppOpenUrl = "app.openUrl";
            /// <summary>Показать системный диалог выбора каталога для экспорта.</summary>
            public const string AppPickFolder = "app.pickFolder";
            /// <summary>Показать папку с музыкой в проводнике / файловом менеджере.</summary>
            public const string AppRevealFolder = "app.revealFolder";
            /// <summary>
            /// Сообщить платформе текущую тему интерфейса. { theme: "dark" | "light" }.
            ///
            /// На Android содержимое WebView рисуется под строкой статуса, и в
            /// светлой теме белые иконки времени/батареи пропадают на белом.
            /// Платформа сама про смену темы не узнает — её надо позвать.
            /// </summary>
            public const string AppTheme = "app.theme";

            // --- каталог ----------------------------------------------------
            /// <summary>Список жанров из встроенного каталога. Ответ: GenreDto[].</summary>
            public const string CatalogGenres = "catalog.genres";
            public const string CatalogGenreTracks = "catalog.genre.tracks";
            public const string CatalogGenreAlbums = "catalog.genre.albums";
            public const string CatalogGenreArtists = "catalog.genre.artists";
            public const string CatalogGenrePlaylists = "catalog.genre.playlists";
            /// <summary>Описание жанра и похожие жанры. { keyword }.</summary>
            public const string CatalogGenreInfo = "catalog.genre.info";

            public const string PlaylistGet = "playlist.get";
            public const string PlaylistTracks = "playlist.tracks";
            public const string TrackGet = "track.get";
            public const string ArtistGet = "artist.get";
            public const string ArtistTracks = "artist.tracks";
            public const string RecommendationsGet = "recommendations.get";

            // --- поиск ------------------------------------------------------
            /// <summary>Поиск по локальной библиотеке и кэшу. Мгновенный, без сети.</summary>
            public const string SearchLocal = "search.local";
            /// <summary>Поиск на mail.ru. Максимум 18 треков — см. §7 разбора API.</summary>
            public const string SearchWeb = "search.web";

            // --- библиотека -------------------------------------------------
            /// <summary>Список сохранённых треков. { filter?: "all"|"downloaded", sort?: "added"|"artist"|"title" }.</summary>
            public const string LibraryList = "library.list";
            public const string LibraryAdd = "library.add";
            public const string LibraryRemove = "library.remove";
            /// <summary>Есть ли трек в библиотеке. { fileId } → { saved: bool }.</summary>
            public const string LibraryHas = "library.has";

            // --- локальные плейлисты ----------------------------------------
            public const string LocalPlaylistsList = "localPlaylists.list";
            public const string LocalPlaylistCreate = "localPlaylists.create";
            public const string LocalPlaylistRename = "localPlaylists.rename";
            public const string LocalPlaylistDelete = "localPlaylists.delete";
            public const string LocalPlaylistAddTrack = "localPlaylists.addTrack";
            public const string LocalPlaylistRemoveTrack = "localPlaylists.removeTrack";

            /// <summary>
            /// Треки ЛОКАЛЬНОГО плейлиста. { playlistId }.
            ///
            /// Отдельная команда, а не playlist.tracks: у локального
            /// плейлиста id вида "p_&lt;guid&gt;", такого плейлиста на mail.ru
            /// нет, и запрос туда возвращал 404. Раньше UI звал
            /// playlist.tracks и получал пустой список — выглядело как
            /// потеря данных: трек в плейлист добавлен, а не показывается.
            /// </summary>
            public const string LocalPlaylistTracks = "localPlaylists.tracks";

            // --- скачивание и кэш -------------------------------------------
            /// <summary>{ tracks: TrackDto[] } или { fileIds: string[] }. Ответ: { accepted }.</summary>
            public const string DownloadEnqueue = "download.enqueue";
            public const string DownloadCancel = "download.cancel";
            /// <summary>Текущее состояние очереди. Ответ: DownloadStateDto[].</summary>
            public const string DownloadList = "download.list";
            public const string CacheStats = "cache.stats";
            /// <summary>Очистить кэш. { keepSaved?: bool } — не удалять треки из библиотеки.</summary>
            public const string CacheClear = "cache.clear";

            // --- воспроизведение --------------------------------------------
            /// <summary>
            /// Ссылка для тега audio. { fileId } → { url: "http://127.0.0.1:PORT/media/ID.mp3" }.
            /// Всегда локальный сервер: он же кэш и офлайн (см. §6 разбора API).
            /// </summary>
            public const string PlayerMediaUrl = "player.mediaUrl";

            /// <summary>
            /// { playing: bool } — играет ли музыка сейчас.
            ///
            /// Нужен только Android: WebView-звук продолжается в фоне, но
            /// система может выгрузить процесс. Foreground-уведомление
            /// удерживает его живым, и без него музыка обрывается через
            /// несколько минут после свёртывания приложения.
            /// На Windows команда ничего не делает.
            /// </summary>
            public const string PlayerSetPlaying = "player.setPlaying";

            // --- настройки ---------------------------------------------------
            public const string SettingsGet = "settings.get";
            public const string SettingsSet = "settings.set";

            /// <summary>Ответ на любую неизвестную команду — явная ошибка, а не тишина.</summary>
            public const string Unknown = "";
        }

        // ------------------------------------------------------------------
        //  События (платформа → UI)
        // ------------------------------------------------------------------

        public static class Events
        {
            /// <summary>DownloadStateDto: receivedBytes, totalBytes и состояние.</summary>
            public const string DownloadProgress = "download.progress";
            /// <summary>{ fileId, path, sizeBytes }.</summary>
            public const string DownloadDone = "download.done";
            /// <summary>DownloadStateDto: errorCode, errorMessage и состояние.</summary>
            public const string DownloadFailed = "download.failed";
            /// <summary>Библиотека изменилась: UI перечитывает список.</summary>
            public const string LibraryChanged = "library.changed";
            /// <summary>{ message, level: "info"|"warn"|"error" }.</summary>
            public const string Toast = "toast";
            /// <summary>{ level, scope, message } — для панели журнала.</summary>
            public const string Log = "log";
            /// <summary>Сеть пропала/появилась: { online: bool }.</summary>
            public const string Network = "network";
            /// <summary>{ fileId, reason } — трек не отдаётся (истёк/удалён/подписка).</summary>
            public const string TrackUnavailable = "track.unavailable";

            /// <summary>
            /// { action: "toggle"|"play"|"pause"|"next"|"prev" } — нажали кнопку
            /// в системном плеере (шторка Android, экран блокировки, наушники).
            ///
            /// Идёт ОТ платформы К UI: кнопка нажата вне страницы, поэтому
            /// страница не может узнать об этом сама.
            /// </summary>
            public const string PlayerCommand = "player.command";
        }

        // ------------------------------------------------------------------
        //  Коды ошибок
        // ------------------------------------------------------------------

        /// <summary>
        /// Коды намеренно короткие и стабильные: UI показывает по ним текст,
        /// а журнал — по ним фильтруется. Новый код = новая строка в
        /// assets/i18n, а не «просто сообщение».
        /// </summary>
        public static class ErrorCodes
        {
            public const string Unknown = "unknown";
            public const string BadRequest = "bad_request";
            public const string NotFound = "not_found";
            public const string Network = "network";
            public const string Timeout = "timeout";
            public const string Parse = "parse";
            public const string Unavailable = "unavailable";
            public const string Restricted = "restricted";
            public const string DiskFull = "disk_full";
            public const string Permission = "permission";
            public const string Export = "export";
            public const string Cancelled = "cancelled";
        }
    }

    // ----------------------------------------------------------------------
    //  DTO ответов. Простые классы с полями: сериализуются System.Text.Json
    //  с camelCase, поэтому имена полей совпадают с JSON в JS один в один.
    // ----------------------------------------------------------------------

    public sealed class AppInfoDto
    {
        public int ProtocolVersion;
        public string Version = "";
        public string Platform = "";          // "windows" | "android"
        public string OsVersion = "";
        public string CacheDir = "";
        public string DownloadDir = "";
        public string DefaultDownloadDir = "";
        public bool UsesDocumentPicker;
        public long CacheSizeBytes;
        public bool Online;
        public string AccountHint = "";       // пусто: работаем без логина
    }

    public sealed class GenreDto
    {
        public string Keyword = "";
        public string Title = "";
        public int Id;
    }

    public sealed class TrackDto
    {
        public string FileId = "";
        public long TrackId;
        public string Title = "";
        public string Artist = "";
        public long ArtistId;
        public string Album = "";
        public int DurationSeconds;
        public string DurationText = "";
        public long SizeBytes;
        public long PlayCount;
        public bool IsHq;
        public bool IsRestricted;
        public string CoverUrl = "";
        public string UrlId = "";
        /// <summary>Есть ли файл в локальном кэше. Приходит из хранилища, не из сети.</summary>
        public bool IsCached;
        /// <summary>Сохранён ли трек в библиотеку.</summary>
        public bool IsSaved;
    }

    public sealed class PlaylistDto
    {
        public string Id = "";
        public string Name = "";
        public string Description = "";
        public string UrlId = "";
        public string CoverUrl = "";
        public string CoverUrlBig = "";
        public string OwnerName = "";
        public int TrackCount;
        public long PlayCount;
        public bool IsAlbum;
        public int Year;
        public bool IsDefault;
        public List<string> Tags = new List<string>();
        public string PageUrl = "";
    }

    public sealed class ArtistDto
    {
        public long Id;
        public string Name = "";
        public string Page = "";
        public string AvatarUrl = "";
        public string AvatarUrlBig = "";
        public long PlayCount;
        public List<string> Tags = new List<string>();
    }

    public sealed class PageDto<T>
    {
        public List<T> Items = new List<T>();
        public int Total = -1;
        public int NextOffset = -1;
        public bool HasMore;
        public string TagKeyword = "";
        /// <summary>Подборка из публичных плейлистов жанра при пустой выдаче треков.</summary>
        public bool FromPlaylists;
    }

    public sealed class SearchResultDto
    {
        /// <summary>Локальные совпадения (библиотека + кэш).</summary>
        public List<TrackDto> Local = new List<TrackDto>();
        /// <summary>Совпадения с mail.ru.</summary>
        public List<TrackDto> Remote = new List<TrackDto>();
        /// <summary>
        /// Сайт не даёт пагинацию, поэтому это всё, что он отдал, — но не
        /// всё, что у него есть. UI пишет «показано N», а не «найдено N».
        /// </summary>
        public bool RemoteTruncated;
        /// <summary>
        /// Непусто, если mail.ru увёл запрос на страницу артиста. Тогда
        /// Remote — это треки с его страницы, а не выдача поиска.
        /// </summary>
        public string RedirectedToArtist = "";
        public string Query = "";
    }

    public sealed class LocalPlaylistDto
    {
        public string Id = "";
        public string Name = "";
        public long CreatedAt;
        public long UpdatedAt;
        public int TrackCount;
    }

    public sealed class DownloadStateDto
    {
        public string FileId = "";
        public string Title = "";
        /// <summary>"queued" | "running" | "done" | "failed" | "cancelled".</summary>
        public string State = "queued";
        public long ReceivedBytes;
        public long TotalBytes;
        public double BytesPerSecond;
        public string ErrorCode = "";
        public string ErrorMessage = "";
        public bool IsCached;
    }

    public sealed class CacheStatsDto
    {
        public long TotalBytes;
        public int FileCount;
        public long LimitBytes;
    }

    public sealed class SettingsDto
    {
        /// <summary>Лимит кэша в байтах. 0 — без ограничения.</summary>
        public long CacheLimitBytes;
        /// <summary>Каталог скачивания (для экспорта). Пусто — каталог по умолчанию.</summary>
        public string DownloadDir = "";
        /// <summary>Складывать скачанное в подпапки «Исполнитель/Альбом».</summary>
        public bool OrganizeByArtist;
        /// <summary>Параллельных загрузок.</summary>
        public int MaxParallelDownloads;
        /// <summary>Тема: "dark" | "light" | "auto".</summary>
        public string Theme = "dark";
        /// <summary>Язык: "ru" | "en".</summary>
        public string Language = "ru";
        /// <summary>Громкость 0..1.</summary>
        public double Volume = 0.8;

        /// <summary>Эквалайзер включён.</summary>
        public bool EqualizerEnabled;
        /// <summary>Пресет эквалайзера ("flat", "rock", … или "custom").</summary>
        public string EqualizerPreset = "flat";
        /// <summary>Предусиление в дБ, -12..+12. Нужно, чтобы подъём полос не срезался в клиппинг.</summary>
        public double EqualizerPreamp;
        /// <summary>
        /// Усиление полос в дБ через запятую: 10 значений для 31…16000 Гц.
        /// Строкой, а не массивом, чтобы старые settings.json читались без
        /// миграции: отсутствующее поле просто означает «плоский» пресет.
        /// </summary>
        public string EqualizerBands = "";
    }

    /// <summary>Обёртка ошибки для ответа моста.</summary>
    public sealed class BridgeError
    {
        public string Code = BridgeContract.ErrorCodes.Unknown;
        public string Message = "";

        public BridgeError() { }

        public BridgeError(string code, string message)
        {
            Code = code ?? BridgeContract.ErrorCodes.Unknown;
            Message = message ?? "";
        }
    }
}
