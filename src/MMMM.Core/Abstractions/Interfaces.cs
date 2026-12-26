using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MMMM.Core.Ipc;
using MMMM.Core.Models;

namespace MMMM.Core.Abstractions
{
    /// <summary>
    /// Чтение каталога mail.ru. Реализация — <c>Api.MailRuClient</c>.
    ///
    /// Все методы бросают <see cref="MusicApiException"/> с кодом из
    /// BridgeContract.ErrorCodes: вызывающий код не разбирает текст ошибки,
    /// он смотрит код и решает, показать «нет сети» или «не найдено».
    ///
    /// Кэш каталога — внутри реализации, прозрачно: списки живут 10–15 минут,
    /// метаданные трека 24 часа. Снаружи это не видно.
    /// </summary>
    public interface ICatalogApi
    {
        /// <summary>Треки жанра. keyword — латинский ключ («rock», «russian rock»).</summary>
        Task<Page<Track>> GetGenreTracksAsync(string keyword, int limit, int offset, CancellationToken ct);

        /// <summary>Альбомы жанра.</summary>
        Task<Page<Playlist>> GetGenreAlbumsAsync(string keyword, int limit, int offset, CancellationToken ct);

        /// <summary>Исполнители жанра. Источник не сообщает Total — Page.Total будет -1.</summary>
        Task<Page<Artist>> GetGenreArtistsAsync(string keyword, int limit, int offset, CancellationToken ct);

        /// <summary>Плейлисты жанра.</summary>
        Task<Page<Playlist>> GetGenrePlaylistsAsync(string keyword, int limit, int offset, CancellationToken ct);

        /// <summary>Метаданные плейлиста.</summary>
        Task<Playlist> GetPlaylistAsync(string playlistId, CancellationToken ct);

        /// <summary>
        /// Треки плейлиста. data в ответе — объект с items, реализация это
        /// разворачивает; снаружи обычная страница треков.
        /// </summary>
        Task<Page<Track>> GetPlaylistTracksAsync(string playlistId, int limit, int offset, CancellationToken ct);

        /// <summary>Один трек по fileId (32 hex).</summary>
        Task<Track> GetTrackAsync(string fileId, CancellationToken ct);

        /// <summary>Исполнитель по id или по имени (Page/Name).</summary>
        Task<Artist> GetArtistAsync(string idOrName, CancellationToken ct);

        /// <summary>
        /// Треки исполнителя. Источник не сообщает Total: конец страницы —
        /// <c>Items.Count &lt; limit</c>, реализация выставляет NextOffset = -1.
        /// </summary>
        Task<Page<Track>> GetArtistTracksAsync(string idOrName, int limit, int offset, CancellationToken ct);

        /// <summary>Рекомендации. Треки с IsRestricted отфильтрованы на нашей стороне.</summary>
        Task<List<Track>> GetRecommendationsAsync(int page, CancellationToken ct);

        /// <summary>Жанры из встроенного assets/genres.json. Без сети.</summary>
        IReadOnlyList<GenreDto> GetGenres();

        /// <summary>Описание жанра и похожие жанры. Похожие — из поля similars.</summary>
        Task<GenreInfo> GetGenreInfoAsync(string keyword, CancellationToken ct);
    }

    /// <summary>Описание жанра. Отдельная модель: у жанра нет треков и длительности.</summary>
    public sealed class GenreInfo
    {
        public string Keyword = "";
        public string Name = "";
        public int Id;
        public string DescriptionShort = "";
        public string DescriptionFull = "";
        public string CoverUrl = "";
        /// <summary>Похожие жанры: только keyword и title, для чипов в UI.</summary>
        public List<GenreDto> Similars = new List<GenreDto>();
    }

    /// <summary>
    /// Поиск. Локальный — по своей библиотеке и кэшу, без сети.
    /// Сетевой — HTML-страница mail.ru (см. §7 разбора API).
    /// </summary>
    public interface ISearchService
    {
        /// <summary>Мгновенный поиск по локальным данным. Пустой запрос — пустой результат.</summary>
        Task<List<Track>> SearchLocalAsync(string query, int limit, CancellationToken ct);

        /// <summary>
        /// Поиск на mail.ru.
        ///
        /// Возвращает не просто список, а результат с признаками: сколько
        /// всего нашлось и что именно произошло. Раньше здесь был out-параметр,
        /// но out в async-методе невозможен без синхронного ожидания внутри,
        /// а синхронное ожидание в мосте — это заблокированный UI-поток.
        /// </summary>
        Task<SearchResult> SearchWebAsync(string query, CancellationToken ct);
    }

    /// <summary>
    /// Результат сетевого поиска.
    ///
    /// Зачем отдельный тип, а не List&lt;Track&gt;: сайт отдаёт разное количество
    /// в разных случаях (18 для обычного запроса, ~100 при широкой выдаче,
    /// 200+ когда запрос — имя артиста и mail.ru редиректит на его страницу),
    /// и UI должен знать, что показал именно сайт, а не мы обрезали.
    /// </summary>
    public sealed class SearchResult
    {
        public List<Track> Tracks = new List<Track>();

        /// <summary>Что искали — как ввёл пользователь, без нормализации.</summary>
        public string Query = "";

        /// <summary>
        /// Куда в итоге привёл запрос. Пусто — обычная выдача поиска;
        /// иначе имя артиста, на страницу которого mail.ru перенаправил.
        /// Это не ошибка, а полезный факт: «вы искали артиста — вот он».
        /// </summary>
        public string RedirectedToArtist = "";

        /// <summary>
        /// Похоже, что выдача неполная. Сайт не даёт пагинацию, поэтому
        /// честнее сказать «это всё, что отдал сайт», чем делать вид,
        /// что найдено ровно столько, сколько есть на самом деле.
        /// </summary>
        public bool Truncated;

        /// <summary>Сколько уникальных треков реально пришло.</summary>
        public int Count
        {
            get { return Tracks == null ? 0 : Tracks.Count; }
        }
    }

    /// <summary>
    /// Локальная библиотека: сохранённые треки и локальные плейлисты.
    /// Хранилище — файл в каталоге данных приложения (не SQLite: зависимость
    /// ради двух таблиц не нужна, а формат должен читаться глазами).
    /// </summary>
    public interface ILibraryStore
    {
        Task<List<Track>> ListTracksAsync(string filter, string sort, CancellationToken ct);
        Task AddTrackAsync(Track track, CancellationToken ct);
        Task RemoveTrackAsync(string fileId, CancellationToken ct);
        Task<bool> HasTrackAsync(string fileId, CancellationToken ct);
        /// <summary>Отметить, что файл трека лежит в кэше (для флага «скачано»).</summary>
        Task SetCachedAsync(string fileId, bool cached, CancellationToken ct);

        /// <summary>
        /// Пересчитать флаг «скачан» у всех треков библиотеки по живому кэшу.
        /// Возвращает число изменённых записей.
        ///
        /// Зачем: флаг Cached хранится в library.json, но файл может исчезнуть
        /// мимо приложения — «Очистить кэш», вытеснение по лимиту, удаление
        /// руками. Тогда фильтр «Скачанные» показывал бы треки, которых на
        /// диске нет. Пересчёт делает хранимый флаг честным.
        /// </summary>
        Task<int> RefreshCachedFlagsAsync(Func<string, bool> isCached, CancellationToken ct);

        Task<List<LocalPlaylistDto>> ListPlaylistsAsync(CancellationToken ct);
        Task<LocalPlaylistDto> CreatePlaylistAsync(string name, CancellationToken ct);
        Task RenamePlaylistAsync(string playlistId, string name, CancellationToken ct);
        Task DeletePlaylistAsync(string playlistId, CancellationToken ct);
        Task AddToPlaylistAsync(string playlistId, Track track, CancellationToken ct);
        Task RemoveFromPlaylistAsync(string playlistId, string fileId, CancellationToken ct);
        Task<List<Track>> GetPlaylistTracksAsync(string playlistId, CancellationToken ct);
    }

    /// <summary>
    /// Кэш медиафайлов: путь по fileId, размер, проверка целостности.
    /// Не качает — только хранит. Скачиванием занимается <see cref="IDownloadManager"/>.
    /// </summary>
    public interface IMediaCache
    {
        /// <summary>Полный путь к файлу в кэше. Не гарантирует существование.</summary>
        string GetPath(string fileId);

        /// <summary>Файл есть и его размер совпадает с ожидаемым (если ожидаемый известен).</summary>
        bool Contains(string fileId, long expectedSize);

        long GetSize(string fileId);

        /// <summary>Открыть на запись частичный файл (".part"), чтобы не отдавать полуфайл как готовый.</summary>
        System.IO.Stream OpenPartialWrite(string fileId);

        /// <summary>Атомарно превратить ".part" в готовый файл. Вызывать после успешной докачки.</summary>
        void Commit(string fileId, long expectedSize);

        void Delete(string fileId);

        /// <summary>Суммарный размер и число файлов. Для экрана настроек.</summary>
        CacheStatsDto GetStats();

        /// <summary>
        /// Удалить самое старое, пока размер не влезет в лимит.
        /// Возвращает число удалённых файлов.
        /// </summary>
        int TrimToLimit(long limitBytes, ICollection<string> keepFileIds);
        int Clear(ICollection<string> keepFileIds);
    }

    /// <summary>
    /// Скачивание с прогрессом. Одна очередь на приложение, N параллельных.
    /// События — на вызывающем потоке через <see cref="ProgressChanged"/>.
    /// </summary>
    public interface IDownloadManager
    {
        Task<int> EnqueueAsync(IEnumerable<Track> tracks, CancellationToken ct);
        Track PreviousTrack(string fileId);
        void Cancel(string fileId);
        List<DownloadStateDto> Snapshot();

        /// <summary>Прогресс. Приходит часто, поэтому UI обязан батчить обновления.</summary>
        event Action<DownloadStateDto> ProgressChanged;

        /// <summary>Файл экспортирован. Второй аргумент — путь или URI созданного файла.</summary>
        event Action<Track, string> Completed;

        event Action<DownloadStateDto> Failed;
    }

    /// <summary>
    /// Локальный HTTP-сервер раздачи. Слушает 127.0.0.1 на случайном порту,
    /// отдаёт /media/{fileId}.mp3 с поддержкой Range.
    ///
    /// Зачем свой сервер, а не прямая ссылка на moosic: без него нет кэша
    /// (нельзя отдать то, что уже скачано), нет офлайна и нельзя перемотать
    /// скачанное без сети. См. §6 разбора API.
    /// </summary>
    public interface IMediaServer
    {
        /// <summary>Порт после старта. 0 до старта.</summary>
        int Port { get; }

        Task StartAsync(CancellationToken ct);
        Task StopAsync();

        /// <summary>URL для тега audio. Всегда 127.0.0.1 — снаружи не доступен.</summary>
        string GetMediaUrl(string fileId);
    }

    /// <summary>Настройки. Хранятся рядом с библиотекой, атомарной записью.</summary>
    public interface ISettingsStore
    {
        SettingsDto Current { get; }
        Task LoadAsync(CancellationToken ct);
        Task SaveAsync(SettingsDto settings, CancellationToken ct);
    }

    /// <summary>
    /// Ошибка сети/разбора с машинным кодом. UI переводит код в текст через
    /// assets/i18n, поэтому сообщение — для журнала, а не для человека.
    /// </summary>
    public sealed class MusicApiException : Exception
    {
        public string Code { get; }

        public MusicApiException(string code, string message) : base(message)
        {
            Code = code ?? "unknown";
        }

        public MusicApiException(string code, string message, Exception inner) : base(message, inner)
        {
            Code = code ?? "unknown";
        }
    }
}
