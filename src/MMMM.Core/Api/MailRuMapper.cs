using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using MMMM.Core.Models;

namespace MMMM.Core.Api
{
    /// <summary>
    /// Перевод JSON mail.ru в модели MMMM.
    ///
    /// Разбор ручной, через <see cref="JsonElement"/>, а не через
    /// десериализацию в POCO. Причина: одни и те же поля приходят то числом,
    /// то строкой — JSON-каталог даёт <c>"isHq": 1</c> и
    /// <c>"durationInSeconds": 155</c>, HTML-поиск — <c>"isHQ": 0</c> и
    /// <c>"durationInSeconds": "155"</c> в кавычках. Строгая десериализация
    /// падает на первом же расхождении, а каталог обязан переживать
    /// неожиданный тип поля.
    ///
    /// Второе правило: ни один метод не бросает. Отсутствующее поле — это
    /// значение по умолчанию, а не исключение, иначе один кривой трек в
    /// списке из пятидесяти роняет всю страницу.
    /// </summary>
    public static class MailRuMapper
    {
        // ------------------------------------------------------------------
        //  Терпимые геттеры
        // ------------------------------------------------------------------

        /// <summary>Строка из скаляра любого вида. null/missing/объект/массив → "".</summary>
        public static string Str(JsonElement parent, string name)
        {
            JsonElement el;
            if (!TryGet(parent, name, out el)) return "";
            return StrValue(el);
        }

        public static string StrValue(JsonElement el)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.String:
                    return el.GetString() ?? "";
                case JsonValueKind.Number:
                    // id приходят числом там, где модель ждёт строку ("id": 1168382633442).
                    return el.GetRawText();
                case JsonValueKind.True:
                    return "true";
                case JsonValueKind.False:
                    return "false";
                default:
                    return "";
            }
        }

        /// <summary>long из числа или строки. Мусор → 0.</summary>
        public static long Long(JsonElement parent, string name)
        {
            JsonElement el;
            if (!TryGet(parent, name, out el)) return 0;
            return LongValue(el);
        }

        public static long LongValue(JsonElement el)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.Number:
                {
                    long v;
                    if (el.TryGetInt64(out v)) return v;
                    double d;
                    if (el.TryGetDouble(out d)) return (long)d;
                    return 0;
                }
                case JsonValueKind.String:
                {
                    string s = el.GetString();
                    if (string.IsNullOrEmpty(s)) return 0;

                    long v;
                    if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v))
                        return v;

                    // Дробное в строке — редкость, но пусть не теряется.
                    double d;
                    if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d))
                        return (long)d;

                    return 0;
                }
                default:
                    return 0;
            }
        }

        public static int Int(JsonElement parent, string name)
        {
            long v = Long(parent, name);
            if (v > int.MaxValue) return int.MaxValue;
            if (v < int.MinValue) return int.MinValue;
            return (int)v;
        }

        public static int IntValue(JsonElement el)
        {
            long v = LongValue(el);
            if (v > int.MaxValue) return int.MaxValue;
            if (v < int.MinValue) return int.MinValue;
            return (int)v;
        }

        /// <summary>bool из true/1/"1"/"true". Всё остальное — false.</summary>
        public static bool Bool(JsonElement parent, string name)
        {
            JsonElement el;
            if (!TryGet(parent, name, out el)) return false;
            return BoolValue(el);
        }

        public static bool BoolValue(JsonElement el)
        {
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

        public static double Double(JsonElement parent, string name)
        {
            JsonElement el;
            if (!TryGet(parent, name, out el)) return 0;

            switch (el.ValueKind)
            {
                case JsonValueKind.Number:
                {
                    double d;
                    return el.TryGetDouble(out d) ? d : 0;
                }
                case JsonValueKind.String:
                {
                    string s = el.GetString();
                    if (string.IsNullOrEmpty(s)) return 0;

                    double d;
                    // Разделитель — точка: это машинный JSON, не локаль пользователя.
                    return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? d : 0;
                }
                default:
                    return 0;
            }
        }

        /// <summary>Вложенный объект по имени. Нет или не объект → false, el = Undefined.</summary>
        public static bool TryGet(JsonElement parent, string name, out JsonElement el)
        {
            el = default(JsonElement);
            if (parent.ValueKind != JsonValueKind.Object) return false;
            if (!parent.TryGetProperty(name, out el)) return false;
            return el.ValueKind != JsonValueKind.Undefined;
        }

        /// <summary>Именованный объект (artist, album, duration, url). Может быть null.</summary>
        public static JsonElement Obj(JsonElement parent, string name)
        {
            JsonElement el;
            if (!TryGet(parent, name, out el)) return default(JsonElement);
            return el.ValueKind == JsonValueKind.Object ? el : default(JsonElement);
        }

        /// <summary>Именованный массив. Нет или не массив → пустая последовательность.</summary>
        public static IEnumerable<JsonElement> Arr(JsonElement parent, string name)
        {
            JsonElement el;
            if (!TryGet(parent, name, out el)) return EmptyArray;
            return ArrValue(el);
        }

        public static IEnumerable<JsonElement> ArrValue(JsonElement el)
        {
            if (el.ValueKind != JsonValueKind.Array) return EmptyArray;
            return el.EnumerateArray();
        }

        private static readonly JsonElement[] EmptyArray = new JsonElement[0];

        // ------------------------------------------------------------------
        //  Модели
        // ------------------------------------------------------------------

        /// <summary>Трек по §4 разбора API. FileId пустой — трек невалиден для скачивания.</summary>
        public static Track ToTrack(JsonElement el)
        {
            var track = new Track();
            if (el.ValueKind != JsonValueKind.Object) return track;

            track.FileId = Str(el, "fileId");
            track.TrackId = Long(el, "trackId");
            track.Title = Str(el, "name");
            track.PlayCount = Long(el, "playCount");
            track.SizeBytes = Long(el, "size");
            track.UrlId = Str(el, "urlId");
            track.IsRestricted = Bool(el, "isRestricted");

            // HQ приходит числом 0/1 в JSON и строкой в HTML — Bool терпит оба.
            track.IsHq = Bool(el, "isHq") || Bool(el, "isHQ");

            // artist может быть null, пустым или отсутствовать — отсюда защита
            // на каждом уровне, а не один раз.
            JsonElement artist = Obj(el, "artist");
            track.Artist = Str(artist, "name");
            track.ArtistId = Long(artist, "id");

            JsonElement album = Obj(el, "album");
            track.Album = Str(album, "name");

            // duration: { second, string }. Длительность 0 допустима — «неизвестна».
            JsonElement duration = Obj(el, "duration");
            track.DurationSeconds = Int(duration, "second");

            // url.cover — уже с размерами. url.file не берём: k2 истекает,
            // DirectUrl собирается из FileId свойством модели.
            JsonElement url = Obj(el, "url");
            track.CoverUrl = Str(url, "cover");
            if (track.CoverUrl.Length == 0) track.CoverUrl = Str(url, "trackCover");
            if (track.CoverUrl.Length == 0) track.CoverUrl = Str(url, "albumCover");

            return track;
        }

        /// <summary>Список треков из массива data.</summary>
        public static List<Track> ToTracks(JsonElement data)
        {
            var list = new List<Track>();
            foreach (JsonElement item in ArrValue(data))
            {
                Track t = ToTrack(item);
                list.Add(t);
            }
            return list;
        }

        /// <summary>
        /// Плейлист или альбом по §5. Различие принципиальное: у альбома автор —
        /// группа (group.name/id) и есть albumYear, у обычного плейлиста —
        /// владелец (owner.name.full/id).
        /// </summary>
        public static Playlist ToPlaylist(JsonElement el)
        {
            var pl = new Playlist();
            if (el.ValueKind != JsonValueKind.Object) return pl;

            // id приходит строкой, но иногда числом — Str приводит оба.
            pl.Id = Str(el, "id");
            pl.Name = Str(el, "name");
            pl.Description = Str(el, "description");
            pl.UrlId = Str(el, "urlId");
            pl.IsAlbum = Bool(el, "isAlbum");
            pl.IsDefault = Bool(el, "isDefault");
            pl.Year = Int(el, "albumYear");

            if (pl.IsAlbum)
            {
                // У сообщества group может быть другое имя и отрицательный id.
                JsonElement artist = Obj(el, "artist");
                pl.OwnerName = Str(artist, "name");
                if (pl.OwnerName.Length == 0)
                    pl.OwnerName = Str(Obj(artist, "name"), "full");
                if (pl.OwnerName.Length > 0)
                    pl.OwnerId = Long(artist, "id");

                if (pl.OwnerName.Length == 0)
                {
                    JsonElement group = Obj(el, "group");
                    pl.OwnerName = Str(group, "name");
                    if (pl.OwnerName.Length == 0) pl.OwnerName = Str(Obj(group, "name"), "full");
                    if (pl.OwnerId == 0) pl.OwnerId = Long(group, "id");
                }
                if (pl.OwnerName.Length == 0) pl.OwnerName = Str(el, "artistName");
            }
            else
            {
                JsonElement owner = Obj(el, "owner");
                JsonElement ownerName = Obj(owner, "name");
                pl.OwnerName = Str(ownerName, "full");
                if (pl.OwnerName.Length == 0) pl.OwnerName = Str(owner, "name");
                pl.OwnerId = Long(owner, "id");
            }

            JsonElement counts = Obj(el, "counts");
            pl.TrackCount = Int(counts, "tracks");
            pl.PlayCount = Long(counts, "play");

            // Обложки: cover — превью 154px, filed — крупная. url.raw не берём:
            // он тяжёлый и в UI не нужен.
            JsonElement url = Obj(el, "url");
            pl.CoverUrl = Str(url, "cover");
            pl.CoverUrlBig = Str(url, "filed");
            if (pl.CoverUrlBig.Length == 0) pl.CoverUrlBig = pl.CoverUrl;

            // У альбомов обложка часто только в urls, поэтому смотрим оба места.
            if (pl.CoverUrl.Length == 0)
            {
                JsonElement urls = Obj(el, "urls");
                pl.CoverUrl = Str(urls, "cover");
                if (pl.CoverUrlBig.Length == 0)
                {
                    pl.CoverUrlBig = Str(urls, "filed");
                    if (pl.CoverUrlBig.Length == 0) pl.CoverUrlBig = pl.CoverUrl;
                }
            }

            pl.Tags = ReadTags(el, "tagList");
            if (pl.Tags.Count == 0) pl.Tags = ReadTags(el, "tags");

            return pl;
        }

        public static List<Playlist> ToPlaylists(JsonElement data)
        {
            var list = new List<Playlist>();
            foreach (JsonElement item in ArrValue(data))
            {
                list.Add(ToPlaylist(item));
            }
            return list;
        }

        /// <summary>Исполнитель. Page — ключ для запросов, надёжнее числового id (§3.8).</summary>
        public static Artist ToArtist(JsonElement el)
        {
            var artist = new Artist();
            if (el.ValueKind != JsonValueKind.Object) return artist;

            artist.Id = Long(el, "id");
            artist.Name = Str(el, "name");
            artist.PlayCount = Long(el, "playCount");

            JsonElement urls = Obj(el, "urls");
            artist.Page = Str(urls, "page");
            artist.AvatarUrl = Str(urls, "avatar180");
            artist.AvatarUrlBig = Str(urls, "avatar600");
            if (artist.AvatarUrlBig.Length == 0) artist.AvatarUrlBig = artist.AvatarUrl;

            if (artist.Page.Contains('%')) artist.Page = Uri.UnescapeDataString(artist.Page);

            // Иногда обложка лежит в url, а не в urls: имена не совпадают намеренно.
            if (artist.AvatarUrl.Length == 0)
            {
                JsonElement url = Obj(el, "url");
                artist.AvatarUrl = Str(url, "cover");
                if (artist.AvatarUrlBig.Length == 0) artist.AvatarUrlBig = artist.AvatarUrl;
            }

            artist.Tags = ReadTags(el, "tagList");
            if (artist.Tags.Count == 0) artist.Tags = ReadTags(el, "tags");

            return artist;
        }

        public static List<Artist> ToArtists(JsonElement data)
        {
            var list = new List<Artist>();
            foreach (JsonElement item in ArrValue(data))
            {
                list.Add(ToArtist(item));
            }
            return list;
        }

        /// <summary>tagList: [{ keyword, name, id }]. Берём keyword — это ключ для /tag/.</summary>
        private static List<string> ReadTags(JsonElement parent, string name)
        {
            var tags = new List<string>();
            foreach (JsonElement item in Arr(parent, name))
            {
                string keyword = Str(item, "keyword");
                if (keyword.Length == 0) keyword = Str(item, "name");
                if (keyword.Length > 0) tags.Add(keyword);
            }
            return tags;
        }
    }
}
