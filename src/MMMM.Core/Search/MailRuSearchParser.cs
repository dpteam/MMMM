using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using MMMM.Core.Models;
using MMMM.Core.Storage;

namespace MMMM.Core.Search
{
    /// <summary>
    /// Разбор HTML-страницы поиска mail.ru.
    ///
    /// Факт из docs/research/mailru-music-api.md §7: треки лежат в
    /// <c>&lt;script class="data-song" type="text/plain"&gt;{...}&lt;/script&gt;</c>.
    /// Поля те же, что в JSON каталога, но ВСЕ значения — строки
    /// («durationInSeconds»: «155», «trackId»: «50206511»), а isHQ — числом.
    /// Поэтому чтение терпимое: число и строка принимаются одинаково.
    ///
    /// Парсер не бросает наружу ничего. Один битый блок (обрезанный HTML,
    /// экранирование, новый формат поля) пропускается с записью в журнал —
    /// иначе редкий трек роняет всю выдачу поиска.
    /// </summary>
    public static class MailRuSearchParser
    {
        /// <summary>
        /// Не жадная регулярка: блок заканчивается на первом «}&lt;/script&gt;»,
        /// иначе один шаблон «съел» бы все треки страницы разом.
        ///
        /// Атрибуты вокруг class допускаются в любом порядке: разметка mail.ru
        /// меняется чаще, чем смысл блока.
        /// </summary>
        private static readonly Regex SongBlock = new Regex(
            "<script[^>]*class=\"data-song\"[^>]*>\\s*(\\{.*?\\})\\s*</script>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled,
            TimeSpan.FromSeconds(3));

        public static List<Track> Parse(string html)
        {
            var result = new List<Track>();
            if (string.IsNullOrEmpty(html)) return result;

            MatchCollection matches;
            try
            {
                matches = SongBlock.Matches(html);
            }
            catch (RegexMatchTimeoutException ex)
            {
                // Страница ~900 КБ; если регулярка не уложилась, лучше пустой
                // результат с записью в журнал, чем зависший поток.
                Log.Warn("SRCH", "разбор HTML поиска не уложился в таймаут: " + ex.Message);
                return result;
            }

            // Дедупликация по FileId с сохранением порядка: на странице один
            // и тот же трек встречается в разных блоках (выдача, похожие,
            // альбомы артиста).
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (Match match in matches)
            {
                string json = match.Groups[1].Value;
                Track track;

                try
                {
                    using (JsonDocument doc = JsonDocument.Parse(json))
                    {
                        track = ToTrack(doc.RootElement);
                    }
                }
                catch (Exception ex)
                {
                    // JsonException и всё, что может выкинуть кривой блок.
                    Log.Warn("SRCH", "битый блок data-song пропущен: " + ex.Message);
                    continue;
                }

                // Без fileId трек не скачать и не сопоставить с кэшем.
                if (!track.IsValid) continue;
                if (!seen.Add(track.FileId)) continue;

                result.Add(track);
            }

            return result;
        }

        private static Track ToTrack(JsonElement el)
        {
            var track = new Track();
            if (el.ValueKind != JsonValueKind.Object) return track;

            track.FileId = Str(el, "file");
            track.TrackId = Long(el, "trackId");
            track.Title = Str(el, "name");
            track.Artist = Str(el, "author");
            track.DurationSeconds = Int(el, "durationInSeconds");
            track.UrlId = Str(el, "urlId");
            track.SizeBytes = Long(el, "size");
            track.IsHq = Bool(el, "isHQ") || Bool(el, "isHq");

            // isRestricted в HTML-выдаче отсутствует; читаем на случай, если
            // mail.ru начнёт его отдавать, — иначе трек молча не заиграет.
            track.IsRestricted = Bool(el, "isRestricted");

            // Обложки в поиске лежат отдельными полями, а не в url-объекте.
            // filedAlbumCoverURL — подписанная ссылка, годится как запасная.
            string cover = Str(el, "albumCoverURL");
            if (cover.Length == 0) cover = Str(el, "filedAlbumCoverURL");

            if (cover.Length == 0)
            {
                JsonElement url = Obj(el, "url");
                cover = Str(url, "albumCover");
                if (cover.Length == 0) cover = Str(url, "filedAlbumCover");
                if (cover.Length == 0) cover = Str(url, "cover");
            }

            track.CoverUrl = cover;

            // Альбома в поисковой выдаче обычно нет вовсе; если появится
            // объектом — берём name, строкой — как есть.
            JsonElement album = Obj(el, "album");
            track.Album = album.ValueKind == JsonValueKind.Object
                ? Str(album, "name")
                : Str(el, "album");

            return track;
        }

        // ------------------------------------------------------------------
        //  Терпимые геттеры: строка и число читаются одинаково.
        // ------------------------------------------------------------------

        private static string Str(JsonElement parent, string name)
        {
            JsonElement el;
            if (!TryGet(parent, name, out el)) return "";

            switch (el.ValueKind)
            {
                case JsonValueKind.String:
                    // В HTML-выдаче кавычки и амперсанды закодированы сущностями
                    // («STING &quot;SHAPE...&quot;»). Декодируем один раз на
                    // значение: декодировать весь JSON нельзя — вставит кавычки
                    // внутрь строк и развалит разбор.
                    return WebUtility.HtmlDecode(el.GetString() ?? "");
                case JsonValueKind.Number:
                    // id и trackId иногда приходят числом там, где модель ждёт строку.
                    return el.GetRawText();
                case JsonValueKind.True:
                    return "true";
                case JsonValueKind.False:
                    return "false";
                default:
                    return "";
            }
        }

        private static long Long(JsonElement parent, string name)
        {
            JsonElement el;
            if (!TryGet(parent, name, out el)) return 0;

            switch (el.ValueKind)
            {
                case JsonValueKind.Number:
                {
                    long v;
                    if (el.TryGetInt64(out v)) return v;

                    double d;
                    return el.TryGetDouble(out d) ? (long)d : 0;
                }
                case JsonValueKind.String:
                {
                    string s = el.GetString();
                    if (string.IsNullOrEmpty(s)) return 0;

                    long v;
                    if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v))
                        return v;

                    double d;
                    return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d)
                        ? (long)d
                        : 0;
                }
                default:
                    return 0;
            }
        }

        private static int Int(JsonElement parent, string name)
        {
            long v = Long(parent, name);
            if (v > int.MaxValue) return int.MaxValue;
            if (v < int.MinValue) return int.MinValue;
            return (int)v;
        }

        private static bool Bool(JsonElement parent, string name)
        {
            JsonElement el;
            if (!TryGet(parent, name, out el)) return false;

            switch (el.ValueKind)
            {
                case JsonValueKind.True:
                    return true;
                case JsonValueKind.False:
                    return false;
                case JsonValueKind.Number:
                {
                    long v;
                    return el.TryGetInt64(out v) && v != 0;
                }
                case JsonValueKind.String:
                {
                    string s = el.GetString();
                    if (string.IsNullOrEmpty(s)) return false;

                    long v;
                    if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v))
                        return v != 0;

                    return string.Equals(s, "true", StringComparison.OrdinalIgnoreCase);
                }
                default:
                    return false;
            }
        }

        private static bool TryGet(JsonElement parent, string name, out JsonElement el)
        {
            el = default(JsonElement);
            if (parent.ValueKind != JsonValueKind.Object) return false;
            if (!parent.TryGetProperty(name, out el)) return false;
            return el.ValueKind != JsonValueKind.Undefined;
        }

        private static JsonElement Obj(JsonElement parent, string name)
        {
            JsonElement el;
            if (!TryGet(parent, name, out el)) return default(JsonElement);
            return el.ValueKind == JsonValueKind.Object ? el : default(JsonElement);
        }
    }
}
