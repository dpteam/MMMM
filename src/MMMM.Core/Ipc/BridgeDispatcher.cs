using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MMMM.Core.Abstractions;
using MMMM.Core.Models;
using MMMM.Core.Storage;

namespace MMMM.Core.Ipc
{
    /// <summary>
    /// Диспетчер моста: принимает JSON-запрос из UI, вызывает нужный сервис,
    /// возвращает JSON-ответ.
    ///
    /// Один на всё приложение и единственное место, где встречаются UI и
    /// ядро. Платформа (WinForms/Android) только передаёт сюда строку и
    /// отправляет обратно то, что вернулось — никакой своей логики.
    ///
    /// Главное правило: **каждый запрос получает ровно один ответ**. Ни
    /// одного пути, где обработчик выходит молча. Поэтому тело целиком
    /// обёрнуто в try/catch, а неизвестная команда — это явная ошибка, а не
    /// тишина: иначе кнопка в UI висит в состоянии «…» навсегда, и это
    /// выглядит как «приложение зависло».
    /// </summary>
    public sealed class BridgeDispatcher
    {
        private readonly ICatalogApi _catalog;
        private readonly ISearchService _search;
        private readonly ILibraryStore _library;
        private readonly IMediaCache _cache;
        private readonly IDownloadManager _downloads;
        private readonly IMediaServer _server;
        private readonly ISettingsStore _settings;
        private readonly IPlatformHost _host;

        /// <summary>
        /// Событие для платформы: «отправь этот JSON в UI». Платформа
        /// подписывается и толкает строку в WebView.
        /// </summary>
        public event Action<string> Outgoing;

        public BridgeDispatcher(
            ICatalogApi catalog,
            ISearchService search,
            ILibraryStore library,
            IMediaCache cache,
            IDownloadManager downloads,
            IMediaServer server,
            ISettingsStore settings,
            IPlatformHost host)
        {
            _catalog = catalog;
            _search = search;
            _library = library;
            _cache = cache;
            _downloads = downloads;
            _server = server;
            _settings = settings;
            _host = host;
        }

        /// <summary>
        /// Сообщить UI, что нажали кнопку системного плеера: шторка Android,
        /// медиа-клавиша на клавиатуре, пункт меню в трее Windows.
        ///
        /// Один вход на все платформы: страница обрабатывает событие так же,
        /// как нажатие своей кнопки, поэтому поведение не разъезжается.
        /// </summary>
        public void EmitPlayerCommand(string action)
        {
            if (string.IsNullOrEmpty(action)) return;

            Emit(BridgeContract.Events.PlayerCommand,
                new Dictionary<string, object> { { "action", action } });
        }

        /// <summary>
        /// Подписаться на события сервисов и превратить их в события UI.
        /// Вызывать один раз после конструктора.
        /// </summary>
        public void AttachEvents()
        {
            _downloads.ProgressChanged += dto => Emit(BridgeContract.Events.DownloadProgress, dto);

            _downloads.Completed += (track, path) =>
            {
                // Отмечаем в библиотеке, что файл теперь в кэше. Без этого
                // фильтр «Скачанные» всегда пуст: он смотрит на сохранённый
                // флаг Cached, а тот никто не выставлял — UI показывал
                // «в кэше» из живого Contains, а фильтр — из файла.
                MarkCached(track.FileId, true);

                Emit(BridgeContract.Events.DownloadDone, new Dictionary<string, object>
                {
                    { "fileId", track.FileId },
                    { "path", path },
                    { "sizeBytes", _cache.GetSize(track.FileId) },
                    // Название передаём тоже: без него UI подставлял вместо
                    // заголовка 32-символьный fileId.
                    { "title", track.Title ?? "" },
                    { "artist", track.Artist ?? "" }
                });
            };

            _downloads.Failed += dto =>
            {
                dto.IsCached = _cache.Contains(dto.FileId, 0);
                Emit(BridgeContract.Events.DownloadFailed, dto);
            };
        }

        /// <summary>
        /// Отметить трек как скачанный в библиотеке. В фоне: запись в файл
        /// не должна задерживать событие для UI.
        /// </summary>
        private void MarkCached(string fileId, bool cached)
        {
            if (string.IsNullOrEmpty(fileId)) return;

            _ = Task.Run(async () =>
            {
                try
                {
                    await _library.SetCachedAsync(fileId, cached, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Warn("LIB", "флаг кэша для " + fileId + ": " + ex.Message);
                }
            });
        }

        /// <summary>
        /// Обработать запрос. Возвращает готовую JSON-строку для отправки в UI.
        /// Никогда не бросает исключение и никогда не возвращает null.
        /// </summary>
        public async Task<string> HandleAsync(string requestJson, CancellationToken ct)
        {
            string id = "";
            string cmd = "";

            try
            {
                using (JsonDocument doc = JsonDocument.Parse(requestJson ?? ""))
                {
                    JsonElement root = doc.RootElement;

                    id = ReadString(root, "id");
                    cmd = ReadString(root, "cmd");

                    object data = await RouteAsync(cmd, root, id, ct).ConfigureAwait(false);

                    return Ok(id, data);
                }
            }
            catch (JsonException ex)
            {
                Log.Warn("IPC", "битый запрос: " + ex.Message);
                return Fail(id, BridgeContract.ErrorCodes.BadRequest, "Некорректный JSON запроса");
            }
            catch (MusicApiException ex)
            {
                // Ожидаемые отказы сети/разбора: логируем коротко, UI покажет
                // перевод по коду.
                Log.Warn("IPC", cmd + ": " + ex.Code + " " + ex.Message);
                return Fail(id, ex.Code, ex.Message);
            }
            catch (OperationCanceledException)
            {
                return Fail(id, BridgeContract.ErrorCodes.Cancelled, "Отменено");
            }
            catch (UnauthorizedAccessException ex)
            {
                Log.Error("IPC", cmd + ": " + ex.Message);
                return Fail(id, BridgeContract.ErrorCodes.Permission, "Нет доступа к файлу или каталогу");
            }
            catch (IOException ex) when (IsDiskFull(ex))
            {
                Log.Error("IPC", cmd + ": диск заполнен: " + ex.Message);
                return Fail(id, BridgeContract.ErrorCodes.DiskFull, "Недостаточно места на диске");
            }
            catch (Exception ex)
            {
                // Последний рубеж. Сюда попадать не должны, но если попали —
                // UI всё равно обязан получить ответ.
                Log.Error("IPC", cmd + ": " + ex.GetType().Name + " " + ex.Message);
                return Fail(id, BridgeContract.ErrorCodes.Unknown, ex.Message);
            }
        }

        // ------------------------------------------------------------------
        //  Маршрутизация
        // ------------------------------------------------------------------

        private async Task<object> RouteAsync(string cmd, JsonElement req, string id, CancellationToken ct)
        {
            switch (cmd)
            {
                // ----------------------------------------------------------
                //  Приложение
                // ----------------------------------------------------------
                case BridgeContract.Commands.AppInfo:
                    return BuildAppInfo();

                case BridgeContract.Commands.AppOpenUrl:
                {
                    string url = ReadString(req, "url");
                    if (!IsSafeUrl(url))
                        throw new MusicApiException(BridgeContract.ErrorCodes.BadRequest, "Разрешены только ссылки http/https");

                    await _host.OpenUrlAsync(url, ct).ConfigureAwait(false);
                    return null;
                }

                case BridgeContract.Commands.AppPickFolder:
                {
                    // Ошибку записи (нет прав, отключён диск) показываем как
                    // permission: UI переведёт её по коду, а не покажет
                    // сырой текст исключения.
                    try
                    {
                        string folder = await _host.PickFolderAsync(ct).ConfigureAwait(false);
                        return new Dictionary<string, object> { { "path", folder ?? "" } };
                    }
                    catch (InvalidOperationException ex)
                    {
                        throw new MusicApiException(
                            BridgeContract.ErrorCodes.Permission, ex.Message, ex);
                    }
                }

                case BridgeContract.Commands.AppRevealFolder:
                {
                    SettingsDto s = _settings.Current ?? new SettingsDto();
                    string path = ReadString(req, "path");
                    if (path.Length == 0) path = EffectiveDownloadDir(s);

                    await _host.RevealFolderAsync(path, ct).ConfigureAwait(false);
                    return null;
                }

                case BridgeContract.Commands.AppTheme:
                {
                    string theme = ReadString(req, "theme");
                    await _host.SetThemeAsync(theme, ct).ConfigureAwait(false);
                    return null;
                }

                // ----------------------------------------------------------
                //  Каталог
                // ----------------------------------------------------------
                case BridgeContract.Commands.CatalogGenres:
                    return _catalog.GetGenres();

                case BridgeContract.Commands.CatalogGenreTracks:
                {
                    string keyword = RequireKeyword(req);
                    int limit = ReadLimit(req, 50);
                    int offset = ReadOffset(req);
                    Page<Track> page = await _catalog
                        .GetGenreTracksAsync(keyword, limit, offset, ct)
                        .ConfigureAwait(false);

                    PageDto<TrackDto> dto = DtoMapper.ToDtoPage(page);
                    if (offset == 0 && dto.Items.Count == 0 && !dto.HasMore &&
                        _catalog.GetGenres().Any(g => string.Equals(g.Keyword, keyword, StringComparison.OrdinalIgnoreCase)))
                        dto = await GenreSelectionAsync(keyword, limit, ct).ConfigureAwait(false);
                    await EnrichAsync(dto.Items, ct).ConfigureAwait(false);
                    return dto;
                }

                case BridgeContract.Commands.CatalogGenreAlbums:
                {
                    string keyword = RequireKeyword(req);
                    Page<Playlist> page = await _catalog
                        .GetGenreAlbumsAsync(keyword, ReadLimit(req, 50), ReadOffset(req), ct)
                        .ConfigureAwait(false);

                    return DtoMapper.ToDtoPage(page);
                }

                case BridgeContract.Commands.CatalogGenreArtists:
                {
                    string keyword = RequireKeyword(req);
                    Page<Artist> page = await _catalog
                        .GetGenreArtistsAsync(keyword, ReadLimit(req, 50), ReadOffset(req), ct)
                        .ConfigureAwait(false);

                    return DtoMapper.ToDtoPage(page);
                }

                case BridgeContract.Commands.CatalogGenrePlaylists:
                {
                    string keyword = RequireKeyword(req);
                    Page<Playlist> page = await _catalog
                        .GetGenrePlaylistsAsync(keyword, ReadLimit(req, 50), ReadOffset(req), ct)
                        .ConfigureAwait(false);

                    return DtoMapper.ToDtoPage(page);
                }

                case BridgeContract.Commands.CatalogGenreInfo:
                {
                    string keyword = RequireKeyword(req);
                    GenreInfo info = await _catalog.GetGenreInfoAsync(keyword, ct).ConfigureAwait(false);
                    return info;
                }

                // ----------------------------------------------------------
                //  Плейлист / трек / исполнитель
                // ----------------------------------------------------------
                case BridgeContract.Commands.PlaylistGet:
                {
                    string playlistId = RequireString(req, "playlistId");
                    Playlist p = await _catalog.GetPlaylistAsync(playlistId, ct).ConfigureAwait(false);
                    return DtoMapper.ToDto(p);
                }

                case BridgeContract.Commands.PlaylistTracks:
                {
                    string playlistId = RequireString(req, "playlistId");
                    Page<Track> page = await _catalog
                        .GetPlaylistTracksAsync(playlistId, ReadLimit(req, 100), ReadOffset(req), ct)
                        .ConfigureAwait(false);

                    PageDto<TrackDto> dto = DtoMapper.ToDtoPage(page);
                    await EnrichAsync(dto.Items, ct).ConfigureAwait(false);
                    return dto;
                }

                case BridgeContract.Commands.TrackGet:
                {
                    string fileId = RequireFileId(req);
                    Track t = await _catalog.GetTrackAsync(fileId, ct).ConfigureAwait(false);
                    TrackDto dto = DtoMapper.ToDto(t);
                    await EnrichAsync(new List<TrackDto> { dto }, ct).ConfigureAwait(false);
                    return dto;
                }

                case BridgeContract.Commands.ArtistGet:
                {
                    string q = RequireString(req, "q");
                    Artist a = await _catalog.GetArtistAsync(q, ct).ConfigureAwait(false);
                    return DtoMapper.ToDto(a);
                }

                case BridgeContract.Commands.ArtistTracks:
                {
                    string q = RequireString(req, "q");
                    Page<Track> page = await _catalog
                        .GetArtistTracksAsync(q, ReadLimit(req, 50), ReadOffset(req), ct)
                        .ConfigureAwait(false);

                    PageDto<TrackDto> dto = DtoMapper.ToDtoPage(page);
                    await EnrichAsync(dto.Items, ct).ConfigureAwait(false);
                    return dto;
                }

                case BridgeContract.Commands.RecommendationsGet:
                {
                    List<Track> tracks = await _catalog
                        .GetRecommendationsAsync(ReadInt(req, "page", 1), ct)
                        .ConfigureAwait(false);

                    List<TrackDto> dto = DtoMapper.ToDtoList(tracks);
                    await EnrichAsync(dto, ct).ConfigureAwait(false);
                    return dto;
                }

                // ----------------------------------------------------------
                //  Поиск
                // ----------------------------------------------------------
                case BridgeContract.Commands.SearchLocal:
                {
                    string query = ReadString(req, "query");
                    List<Track> tracks = await _search
                        .SearchLocalAsync(query, ReadLimit(req, 50), ct)
                        .ConfigureAwait(false);

                    List<TrackDto> dto = DtoMapper.ToDtoList(tracks);
                    await EnrichAsync(dto, ct).ConfigureAwait(false);
                    return dto;
                }

                case BridgeContract.Commands.SearchWeb:
                {
                    string query = ReadString(req, "query");
                    ValidateQuery(query);

                    SearchResult result = await _search
                        .SearchWebAsync(query, ct)
                        .ConfigureAwait(false);

                    List<TrackDto> dto = DtoMapper.ToDtoList(result.Tracks);
                    await EnrichAsync(dto, ct).ConfigureAwait(false);

                    return new SearchResultDto
                    {
                        Query = query,
                        Remote = dto,
                        RemoteTruncated = result.Truncated,
                        // Непусто — mail.ru увёл на страницу артиста. UI
                        // покажет «вы искали артиста» вместо «ничего не найдено»,
                        // и это будет правдой.
                        RedirectedToArtist = result.RedirectedToArtist ?? ""
                    };
                }

                // ----------------------------------------------------------
                //  Библиотека
                // ----------------------------------------------------------
                case BridgeContract.Commands.LibraryList:
                {
                    string filter = ReadString(req, "filter");
                    string sort = ReadString(req, "sort");

                    if (filter.Length == 0) filter = "all";
                    if (sort.Length == 0) sort = "added";

                    // Перед фильтром «Скачанные» сверяем флаг с диском: файл
                    // мог исчезнуть мимо приложения (очистка кэша, вытеснение
                    // по лимиту, удаление руками). Иначе вкладка показывала бы
                    // треки, которых уже нет.
                    if (string.Equals(filter, "downloaded", StringComparison.OrdinalIgnoreCase))
                    {
                        await _library
                            .RefreshCachedFlagsAsync(id => _cache.Contains(id, 0), ct)
                            .ConfigureAwait(false);
                    }

                    List<Track> tracks = await _library.ListTracksAsync(filter, sort, ct).ConfigureAwait(false);
                    List<TrackDto> dto = DtoMapper.ToDtoList(tracks);
                    foreach (var item in dto)
                    {
                        item.IsSaved = true;
                        item.IsCached = _cache.Contains(item.FileId, 0);
                    }
                    return dto;
                }

                case BridgeContract.Commands.LibraryAdd:
                {
                    Track track = ReadTrack(req);
                    await _library.AddTrackAsync(track, ct).ConfigureAwait(false);
                    EmitChanged();
                    return new Dictionary<string, object> { { "saved", true } };
                }

                case BridgeContract.Commands.LibraryRemove:
                {
                    string fileId = RequireFileId(req);
                    await _library.RemoveTrackAsync(fileId, ct).ConfigureAwait(false);
                    EmitChanged();
                    return new Dictionary<string, object> { { "saved", false } };
                }

                case BridgeContract.Commands.LibraryHas:
                {
                    string fileId = RequireFileId(req);
                    bool has = await _library.HasTrackAsync(fileId, ct).ConfigureAwait(false);
                    return new Dictionary<string, object> { { "saved", has } };
                }

                // ----------------------------------------------------------
                //  Локальные плейлисты
                // ----------------------------------------------------------
                case BridgeContract.Commands.LocalPlaylistsList:
                    return await _library.ListPlaylistsAsync(ct).ConfigureAwait(false);

                case BridgeContract.Commands.LocalPlaylistCreate:
                {
                    string name = ReadString(req, "name");
                    return await _library.CreatePlaylistAsync(name, ct).ConfigureAwait(false);
                }

                case BridgeContract.Commands.LocalPlaylistRename:
                {
                    string playlistId = RequireString(req, "playlistId");
                    string name = ReadString(req, "name");
                    await _library.RenamePlaylistAsync(playlistId, name, ct).ConfigureAwait(false);
                    return null;
                }

                case BridgeContract.Commands.LocalPlaylistDelete:
                {
                    string playlistId = RequireString(req, "playlistId");
                    await _library.DeletePlaylistAsync(playlistId, ct).ConfigureAwait(false);
                    return null;
                }

                case BridgeContract.Commands.LocalPlaylistAddTrack:
                {
                    string playlistId = RequireString(req, "playlistId");

                    // Принимаем и объект трека, и голый fileId.
                    //
                    // Раньше читался только fileId, а метаданные при открытии
                    // плейлиста брались из библиотеки. Трек, добавленный в
                    // плейлист из жанра/поиска (он не в библиотеке), исчезал:
                    // плейлист выглядел пустым.
                    Track track = ReadTrack(req);

                    if (!IsFileId(track.FileId))
                        throw new MusicApiException(BridgeContract.ErrorCodes.BadRequest, "некорректный fileId");

                    await _library.AddToPlaylistAsync(playlistId, track, ct).ConfigureAwait(false);
                    return null;
                }

                case BridgeContract.Commands.LocalPlaylistRemoveTrack:
                {
                    string playlistId = RequireString(req, "playlistId");
                    string fileId = RequireFileId(req);
                    await _library.RemoveFromPlaylistAsync(playlistId, fileId, ct).ConfigureAwait(false);
                    return null;
                }

                case BridgeContract.Commands.LocalPlaylistTracks:
                {
                    string playlistId = RequireString(req, "playlistId");
                    List<Track> tracks = await _library.GetPlaylistTracksAsync(playlistId, ct).ConfigureAwait(false);
                    foreach (var item in tracks)
                    {
                        if (!item.MissingMetadata) continue;
                        item.Title = item.FileId;
                        item.IsRestricted = !_cache.Contains(item.FileId, 0);
                    }
                    List<TrackDto> dto = DtoMapper.ToDtoList(tracks);
                    await EnrichAsync(dto, ct).ConfigureAwait(false);
                    return dto;
                }

                // ----------------------------------------------------------
                //  Скачивание и кэш
                // ----------------------------------------------------------
                case BridgeContract.Commands.DownloadEnqueue:
                {
                    List<Track> tracks = await ReadTrackListAsync(req, ct).ConfigureAwait(false);
                    int accepted = await _downloads.EnqueueAsync(tracks, ct).ConfigureAwait(false);
                    return new Dictionary<string, object> { { "accepted", accepted } };
                }

                case BridgeContract.Commands.DownloadCancel:
                {
                    string fileId = RequireFileId(req);
                    _downloads.Cancel(fileId);
                    return null;
                }

                case BridgeContract.Commands.DownloadList:
                    return _downloads.Snapshot();

                case BridgeContract.Commands.CacheStats:
                {
                    CacheStatsDto stats = _cache.GetStats();
                    stats.LimitBytes = (_settings.Current ?? new SettingsDto()).CacheLimitBytes;
                    return stats;
                }

                case BridgeContract.Commands.CacheClear:
                {
                    bool keepSaved = ReadBool(req, "keepSaved", true);

                    // Что нельзя удалять: файлы сохранённых треков, если
                    // пользователь просил их сохранить. Иначе «очистить кэш»
                    // стирает библиотеку, и это выглядит как потеря данных.
                    var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    if (keepSaved)
                    {
                        List<Track> saved = await _library.ListTracksAsync("all", "added", ct).ConfigureAwait(false);
                        foreach (Track t in saved)
                            if (t != null && t.IsValid) keep.Add(t.FileId);
                    }
                    foreach (var job in _downloads.Snapshot())
                        if (job.State == "queued" || job.State == "running") keep.Add(job.FileId);

                    int removed = _cache.Clear(keep);

                    var cached = new List<string>();
                    foreach (var fileId in keep) if (_cache.Contains(fileId, 0)) cached.Add(fileId);
                    return new Dictionary<string, object> { { "removed", removed }, { "kept", cached.Count }, { "cached", cached } };
                }

                // ----------------------------------------------------------
                //  Плеер
                // ----------------------------------------------------------
                case BridgeContract.Commands.PlayerMediaUrl:
                {
                    string fileId = RequireFileId(req);

                    if (_server.Port == 0)
                    {
                        try { await _server.StartAsync(ct).ConfigureAwait(false); }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            throw new MusicApiException(BridgeContract.ErrorCodes.Unavailable,
                                "Не удалось запустить локальный плеер", ex);
                        }
                    }
                    return new Dictionary<string, object> { { "url", _server.GetMediaUrl(fileId) } };
                }

                case BridgeContract.Commands.PlayerSetPlaying:
                {
                    // Android: обновить медиа-уведомление (заголовок, кнопки,
                    // состояние). Windows: пустышка.
                    var info = new PlaybackInfo
                    {
                        Playing = ReadBool(req, "playing", false),
                        Title = ReadString(req, "title"),
                        Artist = ReadString(req, "artist"),
                        CoverUrl = ReadString(req, "coverUrl"),
                        DurationMs = ReadLong(req, "durationMs", 0),
                        PositionMs = ReadLong(req, "positionMs", 0)
                    };

                    await _host.SetPlayingAsync(info, ct).ConfigureAwait(false);
                    return null;
                }

                // ----------------------------------------------------------
                //  Настройки
                // ----------------------------------------------------------
                case BridgeContract.Commands.SettingsGet:
                    return _settings.Current;

                case BridgeContract.Commands.SettingsSet:
                {
                    SettingsDto incoming = ReadSettings(req);
                    await _settings.SaveAsync(incoming, ct).ConfigureAwait(false);
                    return _settings.Current;
                }

                default:
                    throw new MusicApiException(
                        BridgeContract.ErrorCodes.BadRequest,
                        "Неизвестная команда: " + (cmd ?? ""));
            }
        }

        // ------------------------------------------------------------------
        //  Вспомогательное
        // ------------------------------------------------------------------

        /// <summary>
        /// Версия приложения для UI: "0.1.3-alpha", а не "0.1.0.0".
        /// </summary>
        private static string ReadInformationalVersion()
        {
            try
            {
                var assembly = typeof(BridgeDispatcher).Assembly;

                AssemblyInformationalVersionAttribute attr =
                    assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();

                if (attr != null && !string.IsNullOrEmpty(attr.InformationalVersion))
                {
                    // SDK дописывает "+<sha>"; пользователю это не нужно.
                    string value = attr.InformationalVersion;
                    int plus = value.IndexOf('+');
                    if (plus > 0) value = value.Substring(0, plus);
                    return value;
                }

                return assembly.GetName().Version?.ToString() ?? "0.1.0";
            }
            catch (Exception)
            {
                return "0.1.0";
            }
        }

        // У Lofi и ряда других жанров нет собственного топа, но есть подборки.
        // Берём до трёх списков последовательно и явно помечаем источник в UI.
        private async Task<PageDto<TrackDto>> GenreSelectionAsync(string keyword, int limit, CancellationToken ct)
        {
            var lists = await _catalog.GetGenrePlaylistsAsync(keyword, 50, 0, ct).ConfigureAwait(false);
            var selection = new PageDto<TrackDto> { TagKeyword = keyword };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int requested = 0;
            MusicApiException failure = null;
            foreach (var playlist in lists.Items)
            {
                if (selection.Items.Count >= limit || requested >= 3) break;
                if (!playlist.IsValid) continue;
                requested++;
                try
                {
                    var page = await _catalog.GetPlaylistTracksAsync(playlist.Id, limit, 0, ct).ConfigureAwait(false);
                    foreach (var track in page.Items)
                    {
                        if (track.IsValid && !track.IsRestricted && seen.Add(track.FileId))
                            selection.Items.Add(DtoMapper.ToDto(track));
                        if (selection.Items.Count >= limit) break;
                    }
                }
                catch (MusicApiException ex)
                {
                    if (ex.Code == BridgeContract.ErrorCodes.Network || ex.Code == BridgeContract.ErrorCodes.Timeout)
                    {
                        failure = ex;
                        break;
                    }
                    Log.Warn("API", "Плейлист жанра: " + ex.Code);
                }
            }
            if (failure != null && selection.Items.Count == 0) throw failure;
            selection.Total = selection.Items.Count;
            selection.FromPlaylists = selection.Total != 0;
            return selection;
        }

        private AppInfoDto BuildAppInfo()
        {
            SettingsDto s = _settings.Current ?? new SettingsDto();
            CacheStatsDto stats = _cache.GetStats();

            return new AppInfoDto
            {
                ProtocolVersion = BridgeContract.ProtocolVersion,
                // InformationalVersion, а не AssemblyName.Version.
                //
                // AssemblyVersion зафиксирован на 0.1.0.0 (менять его на каждом
                // релизе — ломать привязки), поэтому UI показывал «0.1.0.0»
                // вместо «0.1.3-alpha». InformationalVersion — это ровно то,
                // что задано в Directory.Build.props <Version>.
                Version = ReadInformationalVersion(),
                Platform = _host.Platform ?? "",
                OsVersion = Environment.OSVersion.ToString(),
                CacheDir = AppPaths.CacheDir,
                DownloadDir = EffectiveDownloadDir(s),
                DefaultDownloadDir = EffectiveDownloadDir(null),
                UsesDocumentPicker = _host is IExportProvider,
                CacheSizeBytes = stats.TotalBytes,
                Online = _host.IsOnline(),
                AccountHint = ""
            };
        }

        /// <summary>
        /// Проставить флаги «уже в кэше» и «уже в библиотеке».
        ///
        /// Делается пачкой, а не по треку: 50 отдельных обращений к диску на
        /// каждый список — это заметное подвисание прокрутки, особенно на
        /// телефоне с медленной памятью.
        /// </summary>
        private async Task EnrichAsync(List<TrackDto> items, CancellationToken ct)
        {
            if (items == null || items.Count == 0) return;

            var saved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                List<Track> library = await _library.ListTracksAsync("all", "added", ct).ConfigureAwait(false);
                foreach (Track t in library)
                    if (t != null && t.FileId != null) saved.Add(t.FileId);
            }
            catch (Exception ex)
            {
                // Библиотека может быть недоступна (первый запуск, битый файл).
                // Это не повод ронять список из сети: флаги просто останутся
                // false, а UI покажет кнопку «сохранить».
                Log.Warn("IPC", "не удалось прочитать библиотеку: " + ex.Message);
            }

            foreach (TrackDto dto in items)
            {
                if (dto == null || dto.FileId == null) continue;

                // Убедиться в наличии готового файла тем же способом, что и локальный сервер.
                dto.IsCached = _cache.Contains(dto.FileId, 0);
                dto.IsSaved = saved.Contains(dto.FileId);
            }
        }

        private string EffectiveDownloadDir(SettingsDto s)
        {
            if (s != null && !string.IsNullOrEmpty(s.DownloadDir))
                return s.DownloadDir;

            return (_host as IExportProvider)?.DefaultFolder ?? AppPaths.DownloadsDir;
        }

        private void EmitChanged()
        {
            Emit(BridgeContract.Events.LibraryChanged, new Dictionary<string, object> { { "changed", true } });
        }

        private void Emit(string eventName, object data)
        {
            Action<string> handler = Outgoing;
            if (handler == null) return;

            try
            {
                string json = JsonSerializer.Serialize(
                    new Dictionary<string, object>
                    {
                        { "event", eventName },
                        { "data", data }
                    },
                    DtoMapper.Json);

                handler(json);
            }
            catch (Exception ex)
            {
                // Событие не должно ломать вызывающий код: подписчик — это UI,
                // и его проблема не повод прерывать скачивание.
                Log.Warn("IPC", "не удалось отправить событие " + eventName + ": " + ex.Message);
            }
        }

        private static string Ok(string id, object data)
        {
            return JsonSerializer.Serialize(
                new Dictionary<string, object>
                {
                    { "id", id ?? "" },
                    { "ok", true },
                    { "data", data }
                },
                DtoMapper.Json);
        }

        private static string Fail(string id, string code, string message)
        {
            return JsonSerializer.Serialize(
                new Dictionary<string, object>
                {
                    { "id", id ?? "" },
                    { "ok", false },
                    { "error", new BridgeError(code, message) }
                },
                DtoMapper.Json);
        }

        // ------------------------------------------------------------------
        //  Чтение полей запроса. Все методы терпимы к отсутствию поля:
        //  UI может прислать неполный объект, и это не должно быть ошибкой
        //  разбора — пусть лучше сработает значение по умолчанию.
        // ------------------------------------------------------------------

        private static string ReadString(JsonElement el, string name)
        {
            JsonElement v;
            if (!el.TryGetProperty(name, out v)) return "";
            if (v.ValueKind == JsonValueKind.String) return v.GetString() ?? "";
            if (v.ValueKind == JsonValueKind.Number) return v.GetRawText();
            return "";
        }

        private static int ReadInt(JsonElement el, string name, int fallback)
        {
            JsonElement v;
            if (!el.TryGetProperty(name, out v)) return fallback;

            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n)) return n;

            if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int parsed)) return parsed;

            return fallback;
        }

        private static bool ReadBool(JsonElement el, string name, bool fallback)
        {
            JsonElement v;
            if (!el.TryGetProperty(name, out v)) return fallback;

            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;

            return fallback;
        }

        /// <summary>
        /// Отдельно от ReadInt: размер кэша в байтах легко переваливает за
        /// int, и обрезка через TryGetInt32 молча превратила бы 4 ГБ в
        /// отрицательное число.
        /// </summary>
        private static long ReadLong(JsonElement el, string name, long fallback)
        {
            JsonElement v;
            if (!el.TryGetProperty(name, out v)) return fallback;

            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n)) return n;

            if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out long parsed)) return parsed;

            return fallback;
        }

        private static double ReadDouble(JsonElement el, string name, double fallback)
        {
            JsonElement v;
            if (!el.TryGetProperty(name, out v)) return fallback;

            if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d)) return d;

            if (v.ValueKind == JsonValueKind.String
                && double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double parsed))
                return parsed;

            return fallback;
        }

        private static int ReadLimit(JsonElement el, int fallback)
        {
            int limit = ReadInt(el, "limit", fallback);

            // Жёсткий потолок: UI не должен уметь попросить 100000 и
            // положить и сервер, и парсер.
            if (limit < 1) limit = 1;
            if (limit > 200) limit = 200;

            return limit;
        }

        private static int ReadOffset(JsonElement el)
        {
            int offset = ReadInt(el, "offset", 0);
            return offset < 0 ? 0 : offset;
        }

        private static string RequireString(JsonElement el, string name)
        {
            string value = ReadString(el, name);

            if (value.Length == 0)
                throw new MusicApiException(BridgeContract.ErrorCodes.BadRequest, "Не указано поле " + name);

            return value;
        }

        private static string RequireKeyword(JsonElement el)
        {
            string keyword = RequireString(el, "keyword");

            // Ключ жанра уходит в URL: пробел допустим (кодируется), а «/» и
            // «?» — нет, иначе можно собрать произвольный путь на чужом
            // сервере.
            if (keyword.IndexOf('/') >= 0 || keyword.IndexOf('?') >= 0 || keyword.IndexOf('#') >= 0)
                throw new MusicApiException(BridgeContract.ErrorCodes.BadRequest, "Недопустимый ключ жанра");

            return keyword;
        }

        private static string RequireFileId(JsonElement el)
        {
            string fileId = ReadString(el, "fileId");

            if (!IsFileId(fileId))
                throw new MusicApiException(BridgeContract.ErrorCodes.BadRequest, "Некорректный fileId");

            return fileId;
        }

        /// <summary>
        /// fileId — это 32 шестнадцатеричных символа. Проверка обязательна:
        /// значение идёт и в URL, и в имя файла на диске.
        /// </summary>
        private static bool IsFileId(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length != 32) return false;

            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!hex) return false;
            }

            return true;
        }

        private static bool IsSafeUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return false;

            return url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
        }

        private static void ValidateQuery(string query)
        {
            if (string.IsNullOrEmpty(query) || query.Trim().Length == 0)
                throw new MusicApiException(BridgeContract.ErrorCodes.BadRequest, "Пустой поисковый запрос");

            if (query.Length > 256)
                throw new MusicApiException(BridgeContract.ErrorCodes.BadRequest, "Слишком длинный поисковый запрос");
        }

        private static Track ReadTrack(JsonElement el)
        {
            JsonElement src;
            if (!el.TryGetProperty("track", out src)) src = el;

            var track = new Track
            {
                FileId = ReadString(src, "fileId"),
                TrackId = ReadLong(src, "trackId", 0),
                Title = ReadString(src, "title"),
                Artist = ReadString(src, "artist"),
                ArtistId = ReadLong(src, "artistId", 0),
                Album = ReadString(src, "album"),
                DurationSeconds = ReadInt(src, "durationSeconds", 0),
                SizeBytes = ReadLong(src, "sizeBytes", 0),
                PlayCount = ReadLong(src, "playCount", 0),
                IsHq = ReadBool(src, "isHq", false),
                IsRestricted = ReadBool(src, "isRestricted", false),
                CoverUrl = ReadString(src, "coverUrl"),
                UrlId = ReadString(src, "urlId")
            };

            if (!track.IsValid)
                throw new MusicApiException(BridgeContract.ErrorCodes.BadRequest, "Некорректный трек: нужен fileId из 32 hex");

            return track;
        }

        private static List<Track> ReadTrackList(JsonElement el)
        {
            var result = new List<Track>();

            JsonElement arr;
            if (!el.TryGetProperty("tracks", out arr) || arr.ValueKind != JsonValueKind.Array)
                throw new MusicApiException(BridgeContract.ErrorCodes.BadRequest, "Не передан список треков");

            foreach (JsonElement item in arr.EnumerateArray())
            {
                try
                {
                    result.Add(ReadTrack(item));
                }
                catch (MusicApiException)
                {
                    // Один битый трек в пачке не должен отменять всю пачку:
                    // остальные скачаются, а проблемный просто не попадёт в
                    // очередь.
                }
            }

            if (result.Count == 0)
                throw new MusicApiException(BridgeContract.ErrorCodes.BadRequest, "В списке нет валидных треков");

            return result;
        }

        /// <summary>
        /// Прочитать список треков для скачивания.
        ///
        /// UI присылает ДВА разных формата, и оба законны:
        ///   * { tracks: [ {fileId, title, ...} ] } — когда трек уже есть на руках;
        ///   * { fileIds: ["32hex", ...] }        — когда известен только id
        ///                                          (кнопка «Скачать всё», повтор).
        ///
        /// Во втором случае метаданных нет, и их надо дотянуть: без названия
        /// файл попадёт в кэш безымянным, а в папке экспорта будет
        /// «Неизвестный исполнитель — Без названия». Поэтому идём в каталог
        /// за метаданными, но не роняем всю пачку, если конкретный трек не
        /// нашёлся: скачивание важнее красивого имени.
        /// </summary>
        private async Task<List<Track>> ReadTrackListAsync(JsonElement el, CancellationToken ct)
        {
            JsonElement arr;

            if (el.TryGetProperty("tracks", out arr) && arr.ValueKind == JsonValueKind.Array)
                return ReadTrackList(el);

            if (!el.TryGetProperty("fileIds", out arr) || arr.ValueKind != JsonValueKind.Array)
                throw new MusicApiException(BridgeContract.ErrorCodes.BadRequest,
                    "Не передан список треков (нужен tracks или fileIds)");

            var result = new List<Track>();

            foreach (JsonElement item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) continue;

                string fileId = item.GetString() ?? "";
                if (!IsFileId(fileId)) continue;

                Track track = _downloads.PreviousTrack(fileId);
                if (track != null)
                {
                    result.Add(track);
                    continue;
                }

                try
                {
                    track = await _catalog.GetTrackAsync(fileId, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (MusicApiException ex) when (ex.Code == BridgeContract.ErrorCodes.Restricted) { throw; }
                catch (Exception ex)
                {
                    // Сеть могла отвалиться ровно сейчас. Скачивание от этого
                    // не зависит: файл тянется с moosic напрямую, метаданные
                    // нужны только для имени. Идём дальше с минимумом.
                    Log.Warn("DL", "нет метаданных для " + fileId + ": " + ex.Message);
                }

                if (track == null || !track.IsValid)
                    track = new Track { FileId = fileId };

                result.Add(track);
            }

            if (result.Count == 0)
                throw new MusicApiException(BridgeContract.ErrorCodes.BadRequest, "В списке нет валидных fileId");

            return result;
        }

        private static SettingsDto ReadSettings(JsonElement el)
        {
            JsonElement src;
            if (!el.TryGetProperty("settings", out src)) src = el;

            var s = new SettingsDto
            {
                CacheLimitBytes = ReadLong(src, "cacheLimitBytes", 0),
                DownloadDir = ReadString(src, "downloadDir"),
                OrganizeByArtist = ReadBool(src, "organizeByArtist", true),
                MaxParallelDownloads = ReadInt(src, "maxParallelDownloads", 3),
                Theme = ReadString(src, "theme"),
                Language = ReadString(src, "language"),
                // UI присылает 0..1. Значение по умолчанию — 0.8, а не 80:
                // перепутанная шкала даёт либо тишину, либо громкость 8000 %.
                Volume = ReadDouble(src, "volume", 0.8),
                EqualizerEnabled = ReadBool(src, "equalizerEnabled", false),
                EqualizerPreset = ReadString(src, "equalizerPreset"),
                EqualizerPreamp = ReadDouble(src, "equalizerPreamp", 0),
                EqualizerBands = ReadString(src, "equalizerBands")
            };

            return s;
        }

        private static bool IsDiskFull(IOException ex)
        {
            // 112 (ERROR_DISK_FULL) и 39 (ERROR_HANDLE_DISK_FULL) на Windows,
            // ENOSPC на Linux/Android приходит как 28.
            int code = ex.HResult & 0xFFFF;
            return code == 112 || code == 39 || code == 28;
        }
    }
}
