using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MMMM.Core.Abstractions;
using MMMM.Core.Api;
using MMMM.Core.Ipc;
using MMMM.Core.Models;
using MMMM.Core.Storage;

namespace MMMM.Core.Search
{
    /// <summary>
    /// Поиск: локальный по своей библиотеке и сетевой по HTML-странице mail.ru.
    ///
    /// Локальный — главный путь: он мгновенный, работает без сети и не имеет
    /// ограничения по числу результатов. Сетевой нужен, чтобы найти то, чего
    /// у пользователя ещё нет; он честно помечается как неполный.
    /// </summary>
    public sealed class SearchService : ISearchService
    {
        /// <summary>Страница поиска. Именно HTML: RPC без логина невозможен (§7).</summary>
        private const string SearchUrlBase = "https://my.mail.ru/music/search/";

        private readonly ICatalogApi _catalog;
        private readonly ILibraryStore _library;
        private readonly HttpJson _http;

        public SearchService(ICatalogApi catalog, ILibraryStore library, HttpJson http)
        {
            if (catalog == null) throw new ArgumentNullException(nameof(catalog));
            if (library == null) throw new ArgumentNullException(nameof(library));
            if (http == null) throw new ArgumentNullException(nameof(http));

            _catalog = catalog;
            _library = library;
            _http = http;
        }

        // ------------------------------------------------------------------
        //  Локальный поиск
        // ------------------------------------------------------------------

        /// <summary>
        /// Поиск по сохранённому: библиотека и всё, что пользователь уже
        /// добавлял. Сеть не трогаем — ответ должен быть мгновенным даже
        /// в самолёте.
        /// </summary>
        public async Task<List<Track>> SearchLocalAsync(string query, int limit, CancellationToken ct)
        {
            string needle = Normalize(query);
            if (needle.Length == 0 || limit <= 0) return new List<Track>();

            List<Track> all = await _library.ListTracksAsync("all", "added", ct).ConfigureAwait(false);
            if (all == null || all.Count == 0) return new List<Track>();

            // Два списка вместо сортировки: совпадения «с начала» важнее
            // совпадений «где-то внутри», а порядок внутри групп должен
            // остаться тем, в котором библиотека отдала треки.
            var starts = new List<Track>();
            var contains = new List<Track>();

            for (int i = 0; i < all.Count; i++)
            {
                Track track = all[i];
                if (track == null) continue;

                string title = (track.Title ?? "").ToLowerInvariant();
                string artist = (track.Artist ?? "").ToLowerInvariant();
                string display = track.DisplayName.ToLowerInvariant();
                string album = (track.Album ?? "").ToLowerInvariant();

                // DisplayName уже склеивает «исполнитель — название», поэтому
                // одного Contains хватает на оба поля сразу.
                if (!display.Contains(needle) && !album.Contains(needle)) continue;

                if (title.StartsWith(needle, StringComparison.Ordinal)
                    || artist.StartsWith(needle, StringComparison.Ordinal))
                {
                    starts.Add(track);
                }
                else
                {
                    contains.Add(track);
                }
            }

            var result = new List<Track>(Math.Min(limit, starts.Count + contains.Count));
            for (int i = 0; i < starts.Count && result.Count < limit; i++) result.Add(starts[i]);
            for (int i = 0; i < contains.Count && result.Count < limit; i++) result.Add(contains[i]);

            return result;
        }

        // ------------------------------------------------------------------
        //  Сетевой поиск
        // ------------------------------------------------------------------

        /// <summary>
        /// Поиск на mail.ru.
        ///
        /// Что выяснилось на живых запросах (и чего не было в первой версии
        /// разбора API):
        ///   * обычный запрос отдаёт от 18 до ~100 треков — число зависит от
        ///     того, сколько сайт решил показать, а не от нашего лимита;
        ///   * запрос, похожий на имя артиста («sting», «кино»), отвечает
        ///     редиректом на /music/artists/... — там 200+ треков: топ,
        ///     альбомы, похожие. Это не ошибка, а другой, более полезный
        ///     экран, и UI должен сказать об этом честно.
        ///
        /// Пагинации по-прежнему нет: ?page, ?offset, ?p и /2 игнорируются.
        /// Поэтому Truncated выставляется всегда, когда что-то нашлось:
        /// «это всё, что отдал сайт» — правда, «это всё, что есть» — нет.
        /// </summary>
        public async Task<SearchResult> SearchWebAsync(string query, CancellationToken ct)
        {
            var result = new SearchResult { Query = query ?? "" };

            string needle = Normalize(query);
            if (needle.Length == 0) return result;

            string url = SearchUrlBase + Uri.EscapeDataString(needle);

            HttpText response = await _http.GetTextAsync(url, ct).ConfigureAwait(false);

            result.Tracks = MailRuSearchParser.Parse(response.Body);

            // Редирект на страницу артиста — отдельный, полезный случай.
            // Разбираем его из адреса, а не из разметки: разметка меняется,
            // а путь /music/artists/<имя> стабилен.
            string artist = ExtractArtistPage(response.FinalUrl);
            if (artist.Length > 0)
            {
                result.RedirectedToArtist = artist;
                Log.Info("SRCH", "«" + needle + "» → страница артиста «" + artist + "», треков: " + result.Tracks.Count);
            }
            else
            {
                Log.Debug("SRCH", "веб-поиск «" + needle + "»: " + result.Tracks.Count + " треков");
            }

            // Результаты не кэшируем: каждый запрос уникален, а кэш каталога
            // рассчитан на повторяемые списки, не на поисковые строки.
            result.Truncated = result.Tracks.Count > 0;

            return result;
        }

        /// <summary>
        /// Достать имя артиста из адреса страницы артиста. Пусто — это не она.
        ///
        /// Адрес приходит уже раскодированным HttpClient'ом, но кириллица
        /// может остаться в процентной форме — поэтому декодируем ещё раз.
        /// </summary>
        private static string ExtractArtistPage(string finalUrl)
        {
            if (string.IsNullOrEmpty(finalUrl)) return "";

            const string Marker = "/music/artists/";
            int index = finalUrl.IndexOf(Marker, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return "";

            string tail = finalUrl.Substring(index + Marker.Length);

            int cut = tail.IndexOfAny(new[] { '?', '#' });
            if (cut >= 0) tail = tail.Substring(0, cut);

            if (tail.Length == 0) return "";

            try
            {
                return Uri.UnescapeDataString(tail).Replace('+', ' ').Trim();
            }
            catch (UriFormatException)
            {
                // Битую процентную последовательность не разбираем: лучше
                // показать обычную выдачу, чем упасть на разборе адреса.
                return tail.Trim();
            }
        }

        // ------------------------------------------------------------------
        //  Подсказки жанров (не входит в интерфейс, нужно UI)
        // ------------------------------------------------------------------

        /// <summary>
        /// Жанры, подходящие под введённое: по keyword и по локализованному
        /// title. Сеть не нужна — список встроен в сборку.
        /// </summary>
        public Task<List<GenreDto>> SuggestGenresAsync(string query, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            var result = new List<GenreDto>();

            string needle = Normalize(query);
            if (needle.Length == 0) return Task.FromResult(result);

            IReadOnlyList<GenreDto> genres = _catalog.GetGenres();
            if (genres == null) return Task.FromResult(result);

            var starts = new List<GenreDto>();
            var contains = new List<GenreDto>();

            for (int i = 0; i < genres.Count; i++)
            {
                GenreDto genre = genres[i];
                if (genre == null) continue;

                string keyword = (genre.Keyword ?? "").ToLowerInvariant();
                string title = (genre.Title ?? "").ToLowerInvariant();

                if (!keyword.Contains(needle) && !title.Contains(needle)) continue;

                if (keyword.StartsWith(needle, StringComparison.Ordinal)
                    || title.StartsWith(needle, StringComparison.Ordinal))
                {
                    starts.Add(genre);
                }
                else
                {
                    contains.Add(genre);
                }
            }

            starts.AddRange(contains);
            return Task.FromResult(starts);
        }

        // ------------------------------------------------------------------
        //  Нормализация запроса
        // ------------------------------------------------------------------

        /// <summary>
        /// trim, нижний регистр и один пробел вместо серии. Причина: «  Sting
        ///   &amp;  Cheb  » и «sting &amp; cheb» для пользователя одно и то же,
        /// а для Contains — разные строки.
        /// </summary>
        private static string Normalize(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";

            string trimmed = value.Trim();
            if (trimmed.Length == 0) return "";

            var sb = new StringBuilder(trimmed.Length);
            bool pendingSpace = false;

            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                if (char.IsWhiteSpace(c))
                {
                    // Ведущие пробелы уже срезаны Trim, поэтому флаг ставим
                    // только если что-то реально написано.
                    if (sb.Length > 0) pendingSpace = true;
                    continue;
                }

                if (pendingSpace)
                {
                    sb.Append(' ');
                    pendingSpace = false;
                }

                sb.Append(c);
            }

            return sb.ToString().ToLowerInvariant();
        }
    }
}
