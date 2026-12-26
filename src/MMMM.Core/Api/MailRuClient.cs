using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MMMM.Core.Abstractions;
using MMMM.Core.Ipc;
using MMMM.Core.Models;
using MMMM.Core.Storage;

namespace MMMM.Core.Api
{
    /// <summary>
    /// Чтение каталога mail.ru через JSON-эндпоинты <c>/+/music/...</c>.
    ///
    /// Авторизации нет: всё, что здесь используется, отдаётся анониму
    /// (docs/research/mailru-music-api.md §2). Эндпоинты, требующие логин
    /// (top_listeners, auto_playlist, RPC-поиск), здесь сознательно отсутствуют.
    ///
    /// Кэш прозрачный: сначала память, при промахе — сеть. Наружу видны только
    /// <see cref="MusicApiException"/> с кодами из BridgeContract.ErrorCodes.
    /// </summary>
    public sealed class MailRuClient : ICatalogApi
    {
        private const string BaseUrl = "https://my.mail.ru";
        private const string Prefix = "/+/music/";
        private const int DefaultLimit = 50;

        private readonly HttpJson _http;
        private readonly CatalogCache _cache;
        private readonly GenreCatalog _genres;

        public MailRuClient(HttpJson http, CatalogCache cache, GenreCatalog genres)
        {
            if (http == null) throw new ArgumentNullException(nameof(http));
            if (cache == null) throw new ArgumentNullException(nameof(cache));
            if (genres == null) throw new ArgumentNullException(nameof(genres));

            _http = http;
            _cache = cache;
            _genres = genres;
        }

        // ------------------------------------------------------------------
        //  Жанры
        // ------------------------------------------------------------------

        public async Task<Page<Track>> GetGenreTracksAsync(string keyword, int limit, int offset, CancellationToken ct)
        {
            keyword = NormalizeKeyword(keyword);
            limit = NormalizeLimit(limit);
            offset = NormalizeOffset(offset);

            string url = Prefix + "tag/" + Uri.EscapeDataString(keyword) + "/tracks/" + Query(limit, offset);
            string key = "tracks:" + keyword + ":" + limit.ToString(CultureInfo.InvariantCulture)
                         + ":" + offset.ToString(CultureInfo.InvariantCulture);

            string json = await FetchAsync(key, url, CatalogCache.ListTtl, ct).ConfigureAwait(false);

            var page = new Page<Track>();
            using (JsonDocument doc = ParseDoc(json, url))
            {
                JsonElement root = doc.RootElement;
                JsonElement data;
                if (MailRuMapper.TryGet(root, "data", out data))
                    page.Items = MailRuMapper.ToTracks(data);

                JsonElement extra = MailRuMapper.Obj(root, "extra");
                ReadExtra(extra, out page.Total, out page.NextOffset);

                JsonElement tag = MailRuMapper.Obj(extra, "tag");
                page.TagKeyword = MailRuMapper.Str(tag, "keyword");
            }

            // extra.tag.keyword бывает пустым при неизвестном жанре, а data при
            // этом валиден (§3.2). Тогда отдаём запрошенный ключ, не пустоту.
            if (page.TagKeyword.Length == 0) page.TagKeyword = keyword;

            // offset в ответе равен total на последней странице — дальше некуда.
            if (page.NextOffset >= 0 && page.NextOffset <= offset) page.NextOffset = -1;

            return page;
        }

        public async Task<Page<Playlist>> GetGenreAlbumsAsync(string keyword, int limit, int offset, CancellationToken ct)
        {
            keyword = NormalizeKeyword(keyword);
            limit = NormalizeLimit(limit);
            offset = NormalizeOffset(offset);

            string url = Prefix + "tag/" + Uri.EscapeDataString(keyword) + "/albums/" + Query(limit, offset);
            string key = "albums:" + keyword + ":" + limit.ToString(CultureInfo.InvariantCulture)
                         + ":" + offset.ToString(CultureInfo.InvariantCulture);

            string json = await FetchAsync(key, url, CatalogCache.ListTtl, ct).ConfigureAwait(false);

            var page = new Page<Playlist>();
            using (JsonDocument doc = ParseDoc(json, url))
            {
                JsonElement root = doc.RootElement;
                JsonElement data;
                if (MailRuMapper.TryGet(root, "data", out data))
                    page.Items = MailRuMapper.ToPlaylists(data);

                JsonElement extra = MailRuMapper.Obj(root, "extra");
                ReadExtra(extra, out page.Total, out page.NextOffset);

                JsonElement tag = MailRuMapper.Obj(extra, "tag");
                page.TagKeyword = MailRuMapper.Str(tag, "keyword");
            }

            if (page.TagKeyword.Length == 0) page.TagKeyword = keyword;
            if (page.NextOffset >= 0 && page.NextOffset <= offset) page.NextOffset = -1;

            return page;
        }

        public async Task<Page<Artist>> GetGenreArtistsAsync(string keyword, int limit, int offset, CancellationToken ct)
        {
            keyword = NormalizeKeyword(keyword);
            limit = NormalizeLimit(limit);
            offset = NormalizeOffset(offset);

            string url = Prefix + "tag/" + Uri.EscapeDataString(keyword) + "/artists/" + Query(limit, offset);
            string key = "artists:" + keyword + ":" + limit.ToString(CultureInfo.InvariantCulture)
                         + ":" + offset.ToString(CultureInfo.InvariantCulture);

            string json = await FetchAsync(key, url, CatalogCache.ListTtl, ct).ConfigureAwait(false);

            var page = new Page<Artist>();
            page.TagKeyword = keyword;

            using (JsonDocument doc = ParseDoc(json, url))
            {
                JsonElement root = doc.RootElement;
                JsonElement data;
                if (MailRuMapper.TryGet(root, "data", out data))
                    page.Items = MailRuMapper.ToArtists(data);
                ReadExtra(MailRuMapper.Obj(root, "extra"), out page.Total, out page.NextOffset);
            }

            // Сервер иногда продвигает курсор на большее число строк, чем выдаёт.
            if (page.NextOffset < 0) page.NextOffset = NextOffsetFromCount(page.Items.Count, limit, offset);
            if (page.Items.Count == 0 || page.NextOffset <= offset) page.NextOffset = -1;

            return page;
        }

        public async Task<Page<Playlist>> GetGenrePlaylistsAsync(string keyword, int limit, int offset, CancellationToken ct)
        {
            keyword = NormalizeKeyword(keyword);
            limit = NormalizeLimit(limit);
            offset = NormalizeOffset(offset);

            string url = Prefix + "tag/" + Uri.EscapeDataString(keyword) + "/catalogue_playlists/" + Query(limit, offset);
            string key = "playlists:" + keyword + ":" + limit.ToString(CultureInfo.InvariantCulture)
                         + ":" + offset.ToString(CultureInfo.InvariantCulture);

            string json = await FetchAsync(key, url, CatalogCache.ListTtl, ct).ConfigureAwait(false);

            var page = new Page<Playlist>();
            using (JsonDocument doc = ParseDoc(json, url))
            {
                JsonElement root = doc.RootElement;
                JsonElement data;
                if (MailRuMapper.TryGet(root, "data", out data))
                    page.Items = MailRuMapper.ToPlaylists(data);

                JsonElement extra = MailRuMapper.Obj(root, "extra");
                ReadExtra(extra, out page.Total, out page.NextOffset);

                JsonElement tag = MailRuMapper.Obj(extra, "tag");
                page.TagKeyword = MailRuMapper.Str(tag, "keyword");
            }

            if (page.TagKeyword.Length == 0) page.TagKeyword = keyword;
            if (page.NextOffset >= 0 && page.NextOffset <= offset) page.NextOffset = -1;

            return page;
        }

        public async Task<GenreInfo> GetGenreInfoAsync(string keyword, CancellationToken ct)
        {
            keyword = NormalizeKeyword(keyword);

            // Trailing slash здесь обязателен по той же причине, что и у списков:
            // без него маршрут /tag/{keyword} не находится (404).
            string url = Prefix + "tag/" + Uri.EscapeDataString(keyword) + "/";
            string key = "genreinfo:" + keyword;

            string json = await FetchAsync(key, url, CatalogCache.ListTtl, ct).ConfigureAwait(false);

            var info = new GenreInfo();
            info.Keyword = keyword;

            using (JsonDocument doc = ParseDoc(json, url))
            {
                JsonElement root = doc.RootElement;
                JsonElement data = MailRuMapper.Obj(root, "data");
                if (data.ValueKind != JsonValueKind.Object) return info;

                info.Keyword = MailRuMapper.Str(data, "keyword");
                if (info.Keyword.Length == 0) info.Keyword = keyword;
                info.Name = MailRuMapper.Str(data, "name");
                if (info.Name.Length == 0) info.Name = info.Keyword;
                info.Id = MailRuMapper.Int(data, "id");

                JsonElement description = MailRuMapper.Obj(data, "description");
                info.DescriptionShort = MailRuMapper.Str(description, "short");
                info.DescriptionFull = MailRuMapper.Str(description, "full");

                JsonElement urls = MailRuMapper.Obj(data, "urls");
                info.CoverUrl = MailRuMapper.Str(urls, "cover");

                foreach (JsonElement item in MailRuMapper.Arr(data, "similars"))
                {
                    var dto = new GenreDto();
                    dto.Keyword = MailRuMapper.Str(item, "keyword");
                    dto.Title = MailRuMapper.Str(item, "name");
                    if (dto.Title.Length == 0) dto.Title = dto.Keyword;
                    dto.Id = MailRuMapper.Int(item, "id");
                    if (dto.Keyword.Length == 0) continue;
                    info.Similars.Add(dto);
                }
            }

            return info;
        }

        public IReadOnlyList<GenreDto> GetGenres()
        {
            return _genres.All;
        }

        // ------------------------------------------------------------------
        //  Плейлисты
        // ------------------------------------------------------------------

        public async Task<Playlist> GetPlaylistAsync(string playlistId, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(playlistId))
                throw new MusicApiException(BridgeContract.ErrorCodes.BadRequest, "empty playlist id");

            // Здесь trailing slash НЕ нужен: /playlist/{id} — конечный ресурс,
            // с косой чертой он уходит в 404.
            string url = Prefix + "playlist/" + Uri.EscapeDataString(playlistId);
            string key = "playlist:" + playlistId;

            string json = await FetchAsync(key, url, CatalogCache.ListTtl, ct).ConfigureAwait(false);

            using (JsonDocument doc = ParseDoc(json, url))
            {
                JsonElement data = Data(doc.RootElement);
                Playlist playlist = MailRuMapper.ToPlaylist(data);

                // Отдельно не проверяем пустой id: UI сам покажет «не найдено»,
                // а бросать ради отсутствующего поля хуже — пришёл валидный JSON.
                return playlist;
            }
        }

        public async Task<Page<Track>> GetPlaylistTracksAsync(string playlistId, int limit, int offset, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(playlistId))
                throw new MusicApiException(BridgeContract.ErrorCodes.BadRequest, "empty playlist id");

            limit = NormalizeLimit(limit);
            offset = NormalizeOffset(offset);

            string url = Prefix + "playlist/" + Uri.EscapeDataString(playlistId)
                         + "/tracks/" + Query(limit, offset);
            string key = "playlisttracks:" + playlistId + ":" + limit.ToString(CultureInfo.InvariantCulture)
                         + ":" + offset.ToString(CultureInfo.InvariantCulture);

            string json = await FetchAsync(key, url, CatalogCache.ListTtl, ct).ConfigureAwait(false);

            var page = new Page<Track>();
            using (JsonDocument doc = ParseDoc(json, url))
            {
                JsonElement root = doc.RootElement;

                // data здесь объект { playlist, items }, а не массив (§3.6):
                // массив треков лежит в items, и это не ошибка источника.
                JsonElement data = Data(root);
                if (data.ValueKind == JsonValueKind.Object)
                {
                    JsonElement items;
                    if (data.TryGetProperty("items", out items))
                        page.Items = MailRuMapper.ToTracks(items);
                }
                else if (data.ValueKind == JsonValueKind.Array)
                {
                    // Терпимость к смене формата: если однажды придёт массив,
                    // страница останется рабочей.
                    page.Items = MailRuMapper.ToTracks(data);
                }

                JsonElement extra = MailRuMapper.Obj(root, "extra");
                ReadExtra(extra, out page.Total, out page.NextOffset);
            }

            // Последняя страница: offset в extra равен total, items может быть
            // меньше limit — это норма, а не ошибка (§3.6).
            if (page.NextOffset >= 0 && page.NextOffset <= offset) page.NextOffset = -1;

            return page;
        }

        // ------------------------------------------------------------------
        //  Треки
        // ------------------------------------------------------------------

        public async Task<Track> GetTrackAsync(string fileId, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(fileId))
                throw new MusicApiException(BridgeContract.ErrorCodes.BadRequest, "empty fileId");

            string url = Prefix + "track/" + Uri.EscapeDataString(fileId);
            string key = "track:" + fileId;

            // 24 часа: название, исполнитель и длительность не меняются,
            // меняется только playCount (§9). Перезапрашивать ради него глупо.
            string json = await FetchAsync(key, url, CatalogCache.TrackTtl, ct).ConfigureAwait(false);

            using (JsonDocument doc = ParseDoc(json, url))
            {
                return MailRuMapper.ToTrack(Data(doc.RootElement));
            }
        }

        // ------------------------------------------------------------------
        //  Исполнители
        // ------------------------------------------------------------------

        public async Task<Artist> GetArtistAsync(string idOrName, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(idOrName))
                throw new MusicApiException(BridgeContract.ErrorCodes.BadRequest, "empty artist id");

            // Имя артиста содержит пробелы и точки — без экранирования путь
            // ломается. Регистр значим (§3.8), поэтому не нормализуем его.
            string url = Prefix + "artist/" + Uri.EscapeDataString(idOrName);
            string key = "artist:" + idOrName;

            string json = await FetchAsync(key, url, CatalogCache.TrackTtl, ct).ConfigureAwait(false);

            using (JsonDocument doc = ParseDoc(json, url))
            {
                return MailRuMapper.ToArtist(Data(doc.RootElement));
            }
        }

        public async Task<Page<Track>> GetArtistTracksAsync(string idOrName, int limit, int offset, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(idOrName))
                throw new MusicApiException(BridgeContract.ErrorCodes.BadRequest, "empty artist id");

            limit = NormalizeLimit(limit);
            offset = NormalizeOffset(offset);

            string url = Prefix + "artist/" + Uri.EscapeDataString(idOrName)
                         + "/tracks/" + Query(limit, offset);
            string key = "artisttracks:" + idOrName + ":" + limit.ToString(CultureInfo.InvariantCulture)
                         + ":" + offset.ToString(CultureInfo.InvariantCulture);

            string json = await FetchAsync(key, url, CatalogCache.ListTtl, ct).ConfigureAwait(false);

            var page = new Page<Track>();
            using (JsonDocument doc = ParseDoc(json, url))
            {
                JsonElement data = Data(doc.RootElement);
                page.Items = MailRuMapper.ToTracks(data);
            }

            // extra нет вовсе (§3.9), размер страницы большой: недобор — конец.
            page.Total = -1;
            page.NextOffset = NextOffsetFromCount(page.Items.Count, limit, offset);

            return page;
        }

        // ------------------------------------------------------------------
        //  Рекомендации
        // ------------------------------------------------------------------

        public async Task<List<Track>> GetRecommendationsAsync(int page, CancellationToken ct)
        {
            if (page < 1) page = 1;

            string url = Prefix + "recommendation/?page=" + page.ToString(CultureInfo.InvariantCulture)
                         + "&ret_json=1";
            string key = "recommendations:" + page.ToString(CultureInfo.InvariantCulture);

            string json = await FetchAsync(key, url, CatalogCache.ListTtl, ct).ConfigureAwait(false);

            var result = new List<Track>();
            int dropped = 0;

            using (JsonDocument doc = ParseDoc(json, url))
            {
                JsonElement data = Data(doc.RootElement);
                foreach (JsonElement item in MailRuMapper.ArrValue(data))
                {
                    Track track = MailRuMapper.ToTrack(item);

                    // isRestricted без подписки не играет (§3.11): в списке такой
                    // трек — гарантированная ошибка при нажатии.
                    if (track.IsRestricted)
                    {
                        dropped++;
                        continue;
                    }

                    if (track.FileId.Length == 0) continue;
                    result.Add(track);
                }
            }

            if (dropped > 0)
                Log.Info("API", "Рекомендации: отброшено закрытых треков " + dropped.ToString(CultureInfo.InvariantCulture));

            return result;
        }

        // ------------------------------------------------------------------
        //  Внутреннее
        // ------------------------------------------------------------------

        /// <summary>Кэш → сеть. Пустой ответ не кэшируется, чтобы не залипало «ничего».</summary>
        private async Task<string> FetchAsync(string cacheKey, string relativeUrl, TimeSpan ttl, CancellationToken ct)
        {
            string cached;
            if (_cache.TryGet(cacheKey, out cached) && !string.IsNullOrEmpty(cached))
                return cached;

            string url = BaseUrl + relativeUrl;
            string json = await _http.GetStringAsync(url, ct).ConfigureAwait(false);

            // Временная HTML-страница ошибки с HTTP 200 не должна занимать слот кэша.
            using (JsonDocument doc = ParseDoc(json, relativeUrl))
            {
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error) &&
                    error.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(error.GetString()))
                    throw new MusicApiException(BridgeContract.ErrorCodes.Parse, "Ошибка каталога: " + error.GetString());
                if (root.ValueKind == JsonValueKind.Object || root.ValueKind == JsonValueKind.Array)
                    _cache.Set(cacheKey, json, ttl);
            }

            return json;
        }

        private static JsonDocument ParseDoc(string json, string relativeUrl)
        {
            try
            {
                return JsonDocument.Parse(json);
            }
            catch (JsonException ex)
            {
                // Ошибку разбора помечаем отдельным кодом: UI покажет «сервер
                // ответил непонятно», а не «нет сети» — разные советы пользователю.
                Log.Error("API", "Ответ не является JSON: " + relativeUrl + ": " + ex.Message);
                throw new MusicApiException(BridgeContract.ErrorCodes.Parse,
                    "bad json from " + relativeUrl + ": " + ex.Message, ex);
            }
        }

        /// <summary>
        /// total и следующий offset из extra. Отсутствующий total — это -1
        /// («источник не сообщает»), а не 0: ноль означает «ничего нет», и UI
        /// перестал бы листать по ошибке разбора.
        /// </summary>
        private static void ReadExtra(JsonElement extra, out int total, out int nextOffset)
        {
            if (extra.ValueKind != JsonValueKind.Object)
            {
                total = -1;
                nextOffset = -1;
                return;
            }

            JsonElement totalEl;
            total = extra.TryGetProperty("total", out totalEl) ? MailRuMapper.IntValue(totalEl) : -1;

            JsonElement offsetEl;
            nextOffset = extra.TryGetProperty("offset", out offsetEl) ? MailRuMapper.IntValue(offsetEl) : -1;
        }

        private static JsonElement Data(JsonElement root)
        {
            JsonElement data;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out data))
                return data;

            // Некоторые ответы (track, playlist) — сам объект без обёртки.
            return root;
        }

        private static string Query(int limit, int offset)
        {
            return "?limit=" + limit.ToString(CultureInfo.InvariantCulture)
                   + "&offset=" + offset.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>Конец страницы при неизвестном total: недобор значит «дальше нет».</summary>
        private static int NextOffsetFromCount(int count, int limit, int offset)
        {
            if (count <= 0) return -1;
            if (count < limit) return -1;
            return offset + count;
        }

        private static string NormalizeKeyword(string keyword)
        {
            if (string.IsNullOrEmpty(keyword))
                throw new MusicApiException(BridgeContract.ErrorCodes.BadRequest, "empty genre keyword");

            return keyword.Trim();
        }

        private static int NormalizeLimit(int limit)
        {
            if (limit <= 0) return DefaultLimit;
            // Больше 200 за раз не просим: ответ треков исполнителя ~280 КБ на 50.
            if (limit > 200) return 200;
            return limit;
        }

        private static int NormalizeOffset(int offset)
        {
            return offset < 0 ? 0 : offset;
        }
    }
}
