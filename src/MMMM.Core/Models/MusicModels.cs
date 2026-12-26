using System;
using System.Collections.Generic;

namespace MMMM.Core.Models
{
    /// <summary>
    /// Трек. Одна модель и для JSON-каталога, и для HTML-парсера: поля,
    /// которых нет в источнике, остаются значениями по умолчанию, а не null,
    /// чтобы UI не спотыкался о NullReferenceException на редком ответе.
    ///
    /// Всё, что приходит из сети, — недоверенные данные (см.
    /// docs/research/mailru-music-api.md §4).
    /// </summary>
    public sealed class Track
    {
        /// <summary>32 hex-символа. Имя файла на moosic без «.mp3». Ключ кэша.</summary>
        public string FileId = "";

        /// <summary>Числовой id трека в базе mail.ru. 0 — неизвестен (HTML-поиск иногда не даёт).</summary>
        public long TrackId;

        /// <summary>Название. Пустое — показывать «Без названия».</summary>
        public string Title = "";

        /// <summary>Исполнитель. Пустой — «Неизвестный исполнитель».</summary>
        public string Artist = "";

        /// <summary>Id исполнителя, 0 если нет.</summary>
        public long ArtistId;

        /// <summary>Альбом. Пустой — одиночный трек.</summary>
        public string Album = "";

        /// <summary>Длительность в секундах. 0 — неизвестна, не блокировать скачивание.</summary>
        public int DurationSeconds;

        /// <summary>Размер файла в байтах из JSON. 0 — неизвестен, узнаем из Content-Range.</summary>
        public long SizeBytes;

        /// <summary>Число прослушиваний. Меняется, поэтому не кэшируется надолго.</summary>
        public long PlayCount;

        /// <summary>HQ-версия. В JSON приходит числом 0/1, в HTML — строкой.</summary>
        public bool IsHq;

        /// <summary>
        /// Трек недоступен без подписки. Такие не играют и не качаются —
        /// в UI показывать серым и не пытаться открыть поток.
        /// </summary>
        public bool IsRestricted;
        internal bool MissingMetadata;

        /// <summary>Обложка 154×154 или около. Может быть пустой.</summary>
        public string CoverUrl = "";

        /// <summary>Человекочитаемый urlId для ссылки на страницу трека.</summary>
        public string UrlId = "";

        /// <summary>
        /// Готовая ссылка на mp3 без подписи k2. Собирается из FileId,
        /// а не берётся из ответа: k2 истекает, а файл без него отдаётся
        /// (проверено, 206).
        /// </summary>
        public string DirectUrl
        {
            get { return FileId.Length == 0 ? "" : "https://moosic.my.mail.ru/file/" + FileId + ".mp3"; }
        }

        /// <summary>Строка длительности «12:28». Для списков.</summary>
        public string DurationText
        {
            get
            {
                if (DurationSeconds <= 0) return "--:--";
                int m = DurationSeconds / 60;
                int s = DurationSeconds % 60;
                return m.ToString("0") + ":" + s.ToString("00");
            }
        }

        /// <summary>«Исполнитель — Название» для уведомлений, имён файлов и поиска.</summary>
        public string DisplayName
        {
            get
            {
                string a = Artist.Length == 0 ? "Неизвестный исполнитель" : Artist;
                string t = Title.Length == 0 ? "Без названия" : Title;
                return a + " — " + t;
            }
        }

        /// <summary>Стабильный ключ для дедупликации и кэша. Пустой FileId — невалидный трек.</summary>
        public bool IsValid
        {
            get
            {
                if (FileId?.Length != 32) return false;
                foreach (char c in FileId) if (!Uri.IsHexDigit(c)) return false;
                return true;
            }
        }
    }

    /// <summary>
    /// Плейлист или альбом. Различие — в <see cref="IsAlbum"/>: у альбома
    /// автор лежит в <see cref="OwnerName"/> и есть <see cref="Year"/>.
    /// </summary>
    public sealed class Playlist
    {
        /// <summary>Строковый id: у mail.ru он выходит за int (1168382633442).</summary>
        public string Id = "";

        public string Name = "";

        public string Description = "";

        /// <summary>Человекочитаемый id для URL страницы.</summary>
        public string UrlId = "";

        /// <summary>Обложка 154×154.</summary>
        public string CoverUrl = "";

        /// <summary>Крупная обложка для карточки/плеера.</summary>
        public string CoverUrlBig = "";

        /// <summary>Автор: имя владельца или название группы для альбома.</summary>
        public string OwnerName = "";

        public long OwnerId;

        /// <summary>Число треков. В JSON приходит числом, в HTML — строкой.</summary>
        public int TrackCount;

        /// <summary>Прослушивания плейлиста.</summary>
        public long PlayCount;

        public bool IsAlbum;

        /// <summary>Год альбома. 0 — не альбом или год неизвестен.</summary>
        public int Year;

        /// <summary>Жанровые теги: ключи для /+/music/tag/{keyword}/.</summary>
        public List<string> Tags = new List<string>();

        /// <summary>Плейлист по умолчанию у пользователя («Моя музыка»).</summary>
        public bool IsDefault;

        /// <summary>Ссылка на страницу на mail.ru — для «открыть в браузере».</summary>
        public string PageUrl
        {
            get
            {
                if (Id.Length == 0) return "https://my.mail.ru/music";

                string slug = UrlId.Length == 0 ? Id : UrlId;
                string kind = IsAlbum ? "albums" : "playlists";
                return "https://my.mail.ru/music/" + kind + "/" + Uri.EscapeDataString(slug);
            }
        }

        public bool IsValid
        {
            get { return Id != null && Id.Length > 0; }
        }
    }

    /// <summary>Исполнитель.</summary>
    public sealed class Artist
    {
        public long Id;

        public string Name = "";

        /// <summary>Имя для URL /music/artists/{page}. Может отличаться от Name.</summary>
        public string Page = "";

        public string AvatarUrl = "";

        public string AvatarUrlBig = "";

        public long PlayCount;

        public List<string> Tags = new List<string>();

        /// <summary>
        /// Параметр для наших запросов: mail.ru надёжнее ищет по имени,
        /// чем по числовому id (см. §3.8 разбора API).
        /// </summary>
        public string QueryKey
        {
            get { return Page.Length > 0 ? Page : Name; }
        }

        public string DisplayName
        {
            get { return Name.Length == 0 ? "Неизвестный исполнитель" : Name; }
        }
    }

    /// <summary>
    /// Страница результатов с пагинацией. offset — тот, что просили следующим,
    /// а не текущий: так листание не зависит от арифметики на клиенте.
    /// </summary>
    public sealed class Page<T>
    {
        public List<T> Items = new List<T>();

        /// <summary>Всего элементов. -1 — источник не сообщает (artists, artist tracks).</summary>
        public int Total = -1;

        /// <summary>Следующий offset. -1 — дальше нет.</summary>
        public int NextOffset = -1;

        /// <summary>Ключевое слово жанра, если страница пришла из tag-эндпоинта.</summary>
        public string TagKeyword = "";

        public bool HasMore
        {
            get { return NextOffset >= 0 && (Total < 0 || NextOffset < Total); }
        }

        public int Count
        {
            get { return Items == null ? 0 : Items.Count; }
        }
    }
}
