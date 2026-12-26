using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MMMM.Core.Abstractions;
using MMMM.Core.Storage;

namespace MMMM.Core.Server
{
    /// <summary>
    /// Локальный HTTP-сервер раздачи аудио: <c>http://127.0.0.1:{port}/media/{fileId}.mp3</c>.
    ///
    /// Зачем свой сервер, если у mail.ru есть прямая ссылка на mp3:
    ///   * кэш — сыгранное с диска отдаётся мгновенно и работает без сети;
    ///   * офлайн — удалённый с moosic файл всё равно играет из кэша;
    ///   * перемотка — Range к локальному файлу не зависит от чужого сервера;
    ///   * один источник для UI: тег audio всегда видит 127.0.0.1 и не знает,
    ///     лежит файл на диске или тянется из сети.
    ///
    /// Сервер намеренно НЕ качает в кэш. Кэшированием занимается
    /// DownloadManager: у него очередь, прогресс, отмена и лимит размера.
    /// Если бы сервер тоже писал в кэш, получилась бы вторая качалка без
    /// учёта лимитов — классический способ заполнить диск дважды.
    ///
    /// Слушает только 127.0.0.1: снаружи порт недоступен, авторизации нет
    /// и не нужно.
    /// </summary>
    public sealed class MediaServer : IMediaServer
    {
        private const string MediaPrefix = "/media/";
        private const string MediaSuffix = ".mp3";
        private const string UpstreamBase = "https://moosic.my.mail.ru/file/";

        // HttpListener не умеет «порт 0 = выбери сам», как сокет, поэтому
        // перебираем случайные порты из приватного диапазона. 45000..55000
        // не пересекается с типовыми сервисами и редко занят.
        private const int PortMin = 45000;
        private const int PortMax = 55000;
        private const int PortAttempts = 20;

        /// <summary>Заголовки от moosic ждём ограниченно; сама передача — без таймаута.</summary>
        private static readonly TimeSpan UpstreamHeadersTimeout = TimeSpan.FromSeconds(20);

        private const int BufferSize = 64 * 1024;

        private readonly IMediaCache _cache;

        /// <summary>
        /// Один HttpClient на процесс: пул соединений, TLS-сессия, меньше
        /// мусора. Timeout выключен — иначе длинный трек на медленном канале
        /// оборвался бы на середине; ограничение живёт только на заголовки.
        /// </summary>
        private static readonly HttpClient Http = CreateHttpClient();

        private static readonly Random Rng = new Random();

        private readonly object _sync = new object();

        private HttpListener _listener;
        private Task _acceptTask;
        private CancellationTokenSource _cts;
        private int _port;

        public MediaServer(IMediaCache cache, ICatalogApi catalog)
        {
            if (cache == null) throw new ArgumentNullException(nameof(cache));
            _cache = cache;

            // catalog в сервере намеренно не используется: сервер отдаёт байты
            // и не знает о метаданных. Параметр оставлен в контракте, чтобы
            // позже можно было отличить «трек удалён» от «сети нет», не меняя
            // сигнатуру конструктора у платформ.
        }

        /// <summary>Фактический порт. 0 — сервер не запущен.</summary>
        public int Port
        {
            get { return Volatile.Read(ref _port); }
        }

        /// <summary>
        /// Запустить приём запросов. Повторный вызов безопасен: второй раз
        /// ничего не делает. <paramref name="ct"/> — только проверка на
        /// отмену до старта: сервер живёт дольше одной команды моста, и
        /// привязывать его к токену запроса нельзя (иначе первый же
        /// завершённый app.info выключил бы воспроизведение).
        /// </summary>
        public Task StartAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            int startedPort = 0;

            lock (_sync)
            {
                if (_listener != null) return Task.CompletedTask;

                int port;
                HttpListener listener = StartListener(out port);

                var cts = new CancellationTokenSource();
                _listener = listener;
                _cts = cts;
                _port = port;

                // CancellationToken.None явно: этот цикл живёт до StopAsync,
                // а не до конца одного запроса моста. Передать сюда ct от
                // StartAsync значило бы выключить сервер, как только
                // завершится команда app.info, — музыка оборвалась бы на
                // первом же ответе UI.
                _acceptTask = Task.Run(() => AcceptLoopAsync(listener, cts.Token), CancellationToken.None);

                startedPort = port;
            }

            Log.Info("SRV", "локальный сервер слушает 127.0.0.1:"
                + startedPort.ToString(CultureInfo.InvariantCulture));
            return Task.CompletedTask;
        }

        /// <summary>
        /// Остановить сервер. Повторный вызов — no-op, исключений не бросает:
        /// Stop зовётся и из обработчика app.shutdown, и из finally на выходе.
        /// </summary>
        public async Task StopAsync()
        {
            HttpListener listener;
            CancellationTokenSource cts;
            Task acceptTask;

            lock (_sync)
            {
                listener = _listener;
                cts = _cts;
                acceptTask = _acceptTask;

                _listener = null;
                _cts = null;
                _acceptTask = null;
                _port = 0;
            }

            if (listener == null) return;

            try { cts.Cancel(); } catch (Exception) { }
            try { listener.Stop(); } catch (Exception) { }
            try { listener.Close(); } catch (Exception) { }

            if (acceptTask != null)
            {
                try { await acceptTask.ConfigureAwait(false); } catch (Exception) { }
            }

            try { cts.Dispose(); } catch (Exception) { }

            Log.Info("SRV", "локальный сервер остановлен");
        }

        /// <summary>
        /// URL для тега audio. Если сервер не запущен — громкая ошибка:
        /// UI обязан сначала вызвать app.info, иначе ссылка ведёт в никуда
        /// и трек молча не играет.
        /// </summary>
        public string GetMediaUrl(string fileId)
        {
            if (!IsValidFileId(fileId))
                throw new ArgumentException("fileId должен быть 32 hex-символа", nameof(fileId));

            int port = Volatile.Read(ref _port);
            if (port == 0)
                throw new InvalidOperationException("Локальный сервер не запущен: сначала app.info");

            return "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture)
                + MediaPrefix + fileId + MediaSuffix;
        }

        // ------------------------------------------------------------------
        //  Запуск и приём запросов
        // ------------------------------------------------------------------

        /// <summary>
        /// Найти свободный порт и стартовать listener. Порт занят — берём
        /// следующий случайный, до 20 попыток. Пробуем именно реальный
        /// listener, а не «свободен ли порт» отдельной проверкой: между
        /// проверкой и bind порт может занять кто-то другой.
        /// </summary>
        private static HttpListener StartListener(out int port)
        {
            Exception last = null;

            for (int attempt = 0; attempt < PortAttempts; attempt++)
            {
                int candidate;
                lock (Rng) { candidate = Rng.Next(PortMin, PortMax + 1); }

                var listener = new HttpListener();
                listener.Prefixes.Add("http://127.0.0.1:"
                    + candidate.ToString(CultureInfo.InvariantCulture) + "/");

                try
                {
                    listener.Start();
                    port = candidate;
                    return listener;
                }
                catch (Exception ex)
                {
                    last = ex;
                    try { listener.Close(); } catch (Exception) { }
                }
            }

            port = 0;
            throw new InvalidOperationException(
                "Не удалось занять порт " + PortMin + ".." + PortMax
                + " для локального сервера. На Windows это бывает при запрете"
                + " http.sys: нужен netsh http add urlacl для 127.0.0.1.", last);
        }

        private async Task AcceptLoopAsync(HttpListener listener, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (HttpListenerException)
                {
                    // Stop/Close — штатный выход из цикла, а не сбой.
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (InvalidOperationException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) break;

                    // Один сбой приёма не должен убивать сервер молча.
                    Log.Warn("SRV", "приём запроса прервался: " + ex.Message);
                    break;
                }

                // Каждый запрос — отдельная задача. Браузер открывает на один
                // трек несколько range-соединений; последовательная обработка
                // даёт паузу на перемотке и заикание.
                //
                // CancellationToken.None: у запроса нет своего токена, а
                // токен сервера здесь не годится — иначе уже начатая отдача
                // файла обрывалась бы на середине при остановке сервера,
                // вместо того чтобы аккуратно дойти до конца.
                _ = Task.Run(() => HandleAsync(context), CancellationToken.None);
            }
        }

        // ------------------------------------------------------------------
        //  Обработка одного запроса
        // ------------------------------------------------------------------

        private async Task HandleAsync(HttpListenerContext context)
        {
            try
            {
                await DispatchAsync(context).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (IsClientGone(ex))
                {
                    // Пользователь перемотал/закрыл — это норма, не ошибка.
                    Log.Debug("SRV", "клиент отключился: " + ex.GetType().Name);
                }
                else
                {
                    Log.Warn("SRV", "ошибка запроса: " + ex.Message);
                    TryFail(context, 500);
                }
            }
            finally
            {
                // Закрытие обязательно: без него соединение висит до таймаута
                // и плеер ждёт ответ, которого уже не будет.
                try { context.Response.Close(); } catch (Exception) { }
            }
        }

        private async Task DispatchAsync(HttpListenerContext context)
        {
            HttpListenerRequest request = context.Request;

            // CORS на всех ответах, включая 206 и ошибки.
            //
            // Зачем: страница живёт на https://mmmm.local, а звук отдаётся с
            // http://127.0.0.1:<порт> — это разные origin. Обычному <audio>
            // всё равно, но Web Audio (эквалайзер) с cross-origin источником
            // без CORS молча даёт ТИШИНУ: не ошибку, а отсутствие звука.
            ApplyCors(context.Response);

            if (string.Equals(request.HttpMethod, "OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                // Preflight. Range входит в safelisted-заголовки, но браузеры
                // всё равно иногда спрашивают — отвечаем, чтобы не ждать таймаут.
                context.Response.StatusCode = 204;
                context.Response.ContentLength64 = 0;
                return;
            }

            if (!string.Equals(request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
            {
                // HEAD к mp3 на moosic отдаёт 405, и нам он тоже не нужен:
                // размер берётся из JSON каталога или из Content-Range.
                context.Response.StatusCode = 405;
                context.Response.Headers["Allow"] = "GET";
                context.Response.ContentLength64 = 0;
                return;
            }

            string fileId;
            if (!TryParseMediaPath(request.Url == null ? "" : request.Url.AbsolutePath, out fileId))
            {
                context.Response.StatusCode = 404;
                context.Response.ContentLength64 = 0;
                return;
            }

            bool cached = false;
            string cachePath = "";

            try
            {
                // expectedSize = 0: размер нам здесь не важен, важно, что файл
                // целиком готов (DownloadManager коммитит только полный файл).
                cached = _cache.Contains(fileId, 0);
                if (cached) cachePath = _cache.GetPath(fileId);
            }
            catch (Exception ex)
            {
                // Кэш — вспомогательный слой. Его сбой не должен превращать
                // воспроизведение в 500: играем напрямую из сети.
                Log.Warn("SRV", "кэш не ответил для " + fileId + ": " + ex.Message);
                cached = false;
            }

            string range = request.Headers["Range"] ?? "";
            Log.Debug("SRV", fileId + (cached ? " disk" : " upstream")
                + (range.Length > 0 ? " Range: " + range : ""));

            if (cached && cachePath.Length > 0)
            {
                await ServeFileAsync(context, cachePath, fileId).ConfigureAwait(false);
                return;
            }

            await ProxyAsync(context, fileId).ConfigureAwait(false);
        }

        // ------------------------------------------------------------------
        //  Отдача с диска
        // ------------------------------------------------------------------

        private async Task ServeFileAsync(HttpListenerContext context, string path, string fileId)
        {
            FileStream stream;
            try
            {
                // FileShare.Delete: кэш может удалить файл прямо во время
                // проигрывания, и Windows обязан дать это сделать, не ломая
                // уже открытый поток.
                stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read | FileShare.Delete,
                    BufferSize,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
            }
            catch (FileNotFoundException)
            {
                await ProxyAsync(context, fileId).ConfigureAwait(false);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                await ProxyAsync(context, fileId).ConfigureAwait(false);
                return;
            }

            using (stream)
            {
                long length = stream.Length;
                if (length <= 0)
                {
                    // Пустой файл в кэше — битый. Отдаём из сети, а не 200 с
                    // нулём байт: аудио-элемент на таком ответе просто молчит.
                    Log.Warn("SRV", "пустой файл в кэше: " + fileId);
                    await ProxyAsync(context, fileId).ConfigureAwait(false);
                    return;
                }

                long start = 0;
                long end = length - 1;
                int status = 200;

                string rangeHeader = context.Request.Headers["Range"] ?? "";
                if (rangeHeader.Length > 0)
                {
                    long rangeStart;
                    long rangeEnd;
                    if (RangeParser.TryParse(rangeHeader, length, out rangeStart, out rangeEnd))
                    {
                        start = rangeStart;
                        end = rangeEnd;
                        status = 206;
                    }
                    else
                    {
                        // Невалидный Range по RFC можно проигнорировать —
                        // отдаём файл целиком. Это безопаснее 416: плеер
                        // просто начнёт с начала, а не покажет ошибку.
                        Log.Debug("SRV", "Range не разобран (" + rangeHeader + "), отдаю целиком: " + fileId);
                    }
                }

                HttpListenerResponse response = context.Response;
                response.StatusCode = status;
                response.ContentType = "audio/mpeg";
                response.Headers["Accept-Ranges"] = "bytes";
                // no-store: WebView иначе закэширует ответ и после удаления
                // файла из кэша продолжит отдавать старые байты.
                response.Headers["Cache-Control"] = "no-store";
                if (status == 206)
                {
                    response.Headers["Content-Range"] = RangeParser.FormatContentRange(start, end, length);
                }
                response.ContentLength64 = end - start + 1;

                if (start > 0) stream.Seek(start, SeekOrigin.Begin);

                await CopyAsync(stream, response.OutputStream, end - start + 1).ConfigureAwait(false);
            }
        }

        // ------------------------------------------------------------------
        //  Проксирование с moosic
        // ------------------------------------------------------------------

        /// <summary>
        /// Отдать файл напрямую из сети. Range пробрасывается как есть:
        /// без этого перемотка нескачанного трека не работала бы — сервер
        /// получил бы весь файл с начала.
        /// </summary>
        private async Task ProxyAsync(HttpListenerContext context, string fileId)
        {
            string url = UpstreamBase + fileId + MediaSuffix;

            using (var request = new HttpRequestMessage(HttpMethod.Get, url))
            {
                string range = context.Request.Headers["Range"] ?? "";
                if (range.Length > 0)
                {
                    // TryAddWithoutValidation: не даём .NET выбросить «кривой»
                    // диапазон — решение принимает moosic, а не мы.
                    request.Headers.TryAddWithoutValidation("Range", range);
                }

                HttpResponseMessage upstream;
                using (var headersTimeout = new CancellationTokenSource())
                {
                    headersTimeout.CancelAfter(UpstreamHeadersTimeout);
                    try
                    {
                        upstream = await Http
                            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headersTimeout.Token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException ex)
                    {
                        Log.Warn("SRV", "moosic не ответил за "
                            + ((int)UpstreamHeadersTimeout.TotalSeconds).ToString(CultureInfo.InvariantCulture)
                            + " с: " + fileId + " (" + ex.Message + ")");
                        TryFail(context, 504);
                        return;
                    }
                    catch (HttpRequestException ex)
                    {
                        Log.Warn("SRV", "сеть недоступна для " + fileId + ": " + ex.Message);
                        TryFail(context, 502);
                        return;
                    }

                    // Заголовки пришли — дальше не спешим: трек может быть
                    // большим, а канал медленным. CTS живёт до конца передачи:
                    // токен ещё привязан к потоку ответа, и Dispose раньше
                    // времени может оборвать чтение.
                    headersTimeout.CancelAfter(Timeout.InfiniteTimeSpan);

                    using (upstream)
                    {
                        if (upstream.StatusCode == HttpStatusCode.NotFound
                            || upstream.StatusCode == HttpStatusCode.Gone)
                        {
                            // Файл удалён или подпись/трек недоступны — честный 404.
                            context.Response.StatusCode = 404;
                            context.Response.ContentType = "text/plain; charset=utf-8";
                            context.Response.ContentLength64 = 0;
                            return;
                        }

                        int status = (int)upstream.StatusCode;
                        if (status != 200 && status != 206)
                        {
                            Log.Warn("SRV", "moosic ответил " + status.ToString(CultureInfo.InvariantCulture)
                                + " для " + fileId);
                            TryFail(context, 502);
                            return;
                        }

                        HttpListenerResponse response = context.Response;
                        response.StatusCode = status;
                        response.ContentType = "audio/mpeg";
                        response.Headers["Accept-Ranges"] = "bytes";
                        response.Headers["Cache-Control"] = "no-store";

                        if (status == 206)
                        {
                            var contentRange = upstream.Content.Headers.ContentRange;
                            if (contentRange != null)
                                response.Headers["Content-Range"] = contentRange.ToString();
                        }

                        long? length = upstream.Content.Headers.ContentLength;
                        if (length.HasValue)
                        {
                            response.ContentLength64 = length.Value;
                        }
                        else
                        {
                            // moosic всегда отдаёт Content-Length, но если
                            // однажды ответит chunked — не оставляем ответ
                            // без длины, иначе HttpListener закроет соединение.
                            response.SendChunked = true;
                        }

                        using (Stream body = await upstream.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        {
                            await CopyAsync(body, response.OutputStream, -1).ConfigureAwait(false);
                        }
                    }
                }
            }
        }

        // ------------------------------------------------------------------
        //  Мелочи
        // ------------------------------------------------------------------

        /// <summary>
        /// Разрешить запрос с другого origin (страница на https://mmmm.local,
        /// звук на http://127.0.0.1). Без этого Web Audio не может читать
        /// поток: элемент помечается «грязным», и граф звука выдаёт тишину.
        /// </summary>
        private static void ApplyCors(HttpListenerResponse response)
        {
            try
            {
                response.Headers["Access-Control-Allow-Origin"] = "https://mmmm.local";
                response.Headers["Access-Control-Allow-Methods"] = "GET, OPTIONS";
                response.Headers["Access-Control-Allow-Headers"] = "Range";
                // Без Expose-Headers JS не увидит общую длину и не построит
                // полосу перемотки для нескачанного трека.
                response.Headers["Access-Control-Expose-Headers"] =
                    "Content-Range, Content-Length, Accept-Ranges";
            }
            catch (Exception)
            {
                // Заголовки уже отправлены — ответ всё равно уйдёт.
            }
        }

        private static async Task CopyAsync(Stream source, Stream target, long count)
        {
            byte[] buffer = new byte[BufferSize];
            long remaining = count;

            while (count < 0 || remaining > 0)
            {
                int want = count < 0 ? buffer.Length : (int)Math.Min(buffer.Length, remaining);
                int read = await source.ReadAsync(buffer, 0, want).ConfigureAwait(false);
                if (read <= 0) break;

                await target.WriteAsync(buffer, 0, read).ConfigureAwait(false);

                if (count >= 0) remaining -= read;
            }

            await target.FlushAsync().ConfigureAwait(false);
        }

        private static bool TryParseMediaPath(string path, out string fileId)
        {
            fileId = "";

            if (string.IsNullOrEmpty(path)) return false;
            if (!path.StartsWith(MediaPrefix, StringComparison.Ordinal)) return false;

            string name = path.Substring(MediaPrefix.Length);
            if (!name.EndsWith(MediaSuffix, StringComparison.OrdinalIgnoreCase)) return false;

            string id = name.Substring(0, name.Length - MediaSuffix.Length);
            if (!IsValidFileId(id)) return false;

            fileId = id;
            return true;
        }

        /// <summary>32 hex — ровно столько в fileId. Всё остальное в путь не пускаем.</summary>
        private static bool IsValidFileId(string value)
        {
            if (value == null || value.Length != 32) return false;

            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool hex = (c >= '0' && c <= '9')
                    || (c >= 'a' && c <= 'f')
                    || (c >= 'A' && c <= 'F');
                if (!hex) return false;
            }

            return true;
        }

        /// <summary>Обрыв соединения клиентом — штатное событие, не 500.</summary>
        private static bool IsClientGone(Exception ex)
        {
            return ex is IOException
                || ex is HttpListenerException
                || ex is ObjectDisposedException
                || ex is OperationCanceledException;
        }

        /// <summary>Попытаться отдать код ошибки. Если ответ уже начат — молчим.</summary>
        private static void TryFail(HttpListenerContext context, int status)
        {
            try
            {
                context.Response.StatusCode = status;
                context.Response.ContentType = "text/plain; charset=utf-8";
                context.Response.ContentLength64 = 0;
            }
            catch (Exception)
            {
                // Заголовки уже ушли — изменить ответ нельзя.
            }
        }

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true, UseCookies = false });
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MMMM/0.1");
            return client;
        }
    }
}
