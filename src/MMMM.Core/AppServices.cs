using System;
using System.Threading;
using System.Threading.Tasks;
using MMMM.Core.Abstractions;
using MMMM.Core.Api;
using MMMM.Core.Cache;
using MMMM.Core.Download;
using MMMM.Core.Ipc;
using MMMM.Core.Search;
using MMMM.Core.Server;
using MMMM.Core.Storage;

namespace MMMM.Core
{
    /// <summary>
    /// Сборка приложения из сервисов. Одна на весь процесс.
    ///
    /// Зачем отдельный класс, а не DI-контейнер: зависимостей восемь, все
    /// известны на этапе компиляции, и любая попытка «сделать красиво» через
    /// абстракции добавила бы слой, в котором нечего настраивать. Зато здесь
    /// видно весь граф в одном месте и порядок запуска — тоже в одном.
    ///
    /// Порядок важен: настройки нужны качалке, качалка — кэшу, сервер —
    /// кэшу и каталогу, диспетчер — всем.
    /// </summary>
    public sealed class AppServices
    {
        private readonly HttpJson _http;
        private readonly MailRuClient _catalog;
        private readonly LibraryStore _library;
        private readonly MediaCache _cache;
        private readonly DownloadManager _downloads;
        private readonly MediaServer _server;
        private readonly SettingsStore _settings;
        private readonly SearchService _search;

        public BridgeDispatcher Dispatcher { get; }

        /// <summary>
        /// Платформенный хост. Нужен окну, чтобы подписаться на «что играет»
        /// для подсказки в трее.
        /// </summary>
        public IPlatformHost Host { get; }

        /// <summary>
        /// Настройки. Окну нужны, чтобы диалог выбора папки открывался на
        /// текущем каталоге скачивания, а не на захардкоженном.
        /// </summary>
        public ISettingsStore Settings { get; }

        public AppServices(IPlatformHost host)
        {
            Host = host;
            AppPaths.EnsureCreated();

            _settings = new SettingsStore();
            Settings = _settings;
            // Синхронно: настройки нужны до первого запроса UI, а async
            // загрузка в конструкторе — источник гонок при старте.
            _settings.LoadAsync(CancellationToken.None).GetAwaiter().GetResult();

            var cache = new CatalogCache();
            var genres = new GenreCatalog();

            _http = new HttpJson();
            _catalog = new MailRuClient(_http, cache, genres);

            _library = new LibraryStore();
            _cache = new MediaCache(AppPaths.CacheDir);

            _downloads = new DownloadManager(
                _cache,
                AppPaths.DownloadsDir,
                () => _settings.Current, host as IExportProvider);

            // Кэш чистится по лимиту из настроек, но сохранённые треки
            // не удаляются: библиотека важнее свободного места.
            _downloads.KeepProvider = _library.SavedFileIdsSnapshot;

            _server = new MediaServer(_cache, _catalog);
            _search = new SearchService(_catalog, _library, _http);

            Dispatcher = new BridgeDispatcher(
                _catalog, _search, _library, _cache, _downloads, _server, _settings, host);

            Dispatcher.AttachEvents();
        }

        /// <summary>Запустить локальный сервер. Вызывать до показа окна.</summary>
        public async Task StartAsync(CancellationToken ct)
        {
            await _server.StartAsync(ct).ConfigureAwait(false);
            Log.Info("APP", "сервер медиа на 127.0.0.1:" + _server.Port);
        }

        public async Task StopAsync(CancellationToken ct)
        {
            _downloads.Stop();
            try
            {
                await _server.StopAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn("APP", "остановка сервера: " + ex.Message);
            }
        }
    }

    /// <summary>Признаки отладочной сборки. Влияет только на devtools.</summary>
    public static class BuildInfo
    {
#if DEBUG
        public const bool IsDebug = true;
#else
        public const bool IsDebug = false;
#endif
    }
}
