using System;
using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using MMMM.Core.Models;

namespace MMMM.Core.Ipc
{
    /// <summary>
    /// Перевод внутренних моделей в DTO моста.
    ///
    /// Зачем отдельный слой, а не отдавать модели напрямую: модели ядра
    /// меняются свободно, а DTO — это публичный контракт с UI. Если бы UI
    /// читал модели, любое переименование поля в ядре молча ломало бы JS
    /// (он бы просто получил undefined вместо ошибки).
    /// </summary>
    public static class DtoMapper
    {
        /// <summary>
        /// Единые настройки сериализации для всего моста.
        ///
        /// Encoder обязателен: по умолчанию System.Text.Json экранирует всю
        /// кириллицу в \uXXXX, и журнал/ответы становятся нечитаемыми при
        /// отладке. UnsafeRelaxedJsonEscaping всё ещё экранирует кавычки и
        /// угловые скобки в строках, так что в HTML это вставлять безопасно
        /// только через esc() на стороне UI.
        /// </summary>
        public static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DictionaryKeyPolicy = JsonNamingPolicy.CamelCase,
            IncludeFields = true,
            WriteIndented = false,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public static TrackDto ToDto(Track t)
        {
            if (t == null) return null;

            return new TrackDto
            {
                FileId = t.FileId ?? "",
                TrackId = t.TrackId,
                Title = t.Title ?? "",
                Artist = t.Artist ?? "",
                ArtistId = t.ArtistId,
                Album = t.Album ?? "",
                DurationSeconds = t.DurationSeconds,
                DurationText = t.DurationText,
                SizeBytes = t.SizeBytes,
                PlayCount = t.PlayCount,
                IsHq = t.IsHq,
                IsRestricted = t.IsRestricted || !t.IsValid,
                CoverUrl = t.CoverUrl ?? "",
                UrlId = t.UrlId ?? ""
            };
        }

        public static List<TrackDto> ToDtoList(IEnumerable<Track> tracks)
        {
            var result = new List<TrackDto>();
            if (tracks == null) return result;

            foreach (Track t in tracks)
            {
                TrackDto dto = ToDto(t);
                if (dto != null) result.Add(dto);
            }

            return result;
        }

        public static PageDto<TrackDto> ToDtoPage(Page<Track> page)
        {
            var result = new PageDto<TrackDto>();

            if (page == null) return result;

            result.Items = ToDtoList(page.Items);
            result.Total = page.Total;
            result.NextOffset = page.NextOffset;
            result.HasMore = page.HasMore;
            result.TagKeyword = page.TagKeyword ?? "";

            return result;
        }

        public static PlaylistDto ToDto(Playlist p)
        {
            if (p == null) return null;

            return new PlaylistDto
            {
                Id = p.Id ?? "",
                Name = p.Name ?? "",
                Description = p.Description ?? "",
                UrlId = p.UrlId ?? "",
                CoverUrl = p.CoverUrl ?? "",
                CoverUrlBig = p.CoverUrlBig ?? "",
                OwnerName = p.OwnerName ?? "",
                TrackCount = p.TrackCount,
                PlayCount = p.PlayCount,
                IsAlbum = p.IsAlbum,
                Year = p.Year,
                IsDefault = p.IsDefault,
                Tags = p.Tags ?? new List<string>(),
                PageUrl = p.PageUrl ?? ""
            };
        }

        public static List<PlaylistDto> ToDtoList(IEnumerable<Playlist> items)
        {
            var result = new List<PlaylistDto>();
            if (items == null) return result;

            foreach (Playlist p in items)
            {
                PlaylistDto dto = ToDto(p);
                if (dto != null) result.Add(dto);
            }

            return result;
        }

        public static PageDto<PlaylistDto> ToDtoPage(Page<Playlist> page)
        {
            var result = new PageDto<PlaylistDto>();

            if (page == null) return result;

            result.Items = ToDtoList(page.Items);
            result.Total = page.Total;
            result.NextOffset = page.NextOffset;
            result.HasMore = page.HasMore;
            result.TagKeyword = page.TagKeyword ?? "";

            return result;
        }

        public static ArtistDto ToDto(Artist a)
        {
            if (a == null) return null;

            return new ArtistDto
            {
                Id = a.Id,
                Name = a.Name ?? "",
                Page = a.Page ?? "",
                AvatarUrl = a.AvatarUrl ?? "",
                AvatarUrlBig = a.AvatarUrlBig ?? "",
                PlayCount = a.PlayCount,
                Tags = a.Tags ?? new List<string>()
            };
        }

        public static List<ArtistDto> ToDtoList(IEnumerable<Artist> items)
        {
            var result = new List<ArtistDto>();
            if (items == null) return result;

            foreach (Artist a in items)
            {
                ArtistDto dto = ToDto(a);
                if (dto != null) result.Add(dto);
            }

            return result;
        }

        public static PageDto<ArtistDto> ToDtoPage(Page<Artist> page)
        {
            var result = new PageDto<ArtistDto>();

            if (page == null) return result;

            result.Items = ToDtoList(page.Items);
            result.Total = page.Total;
            result.NextOffset = page.NextOffset;
            result.HasMore = page.HasMore;
            result.TagKeyword = page.TagKeyword ?? "";

            return result;
        }
    }
}
