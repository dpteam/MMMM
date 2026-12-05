using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using MMMM.Core.Abstractions;
using MMMM.Core.Cache;
using MMMM.Core.Ipc;
using MMMM.Core.Models;
using MMMM.Core.Storage;

namespace MMMM.Core.Download
{
    /// <summary>
    /// Менеджер скачивания: очередь, N параллельных загрузок, докачка после
    /// обрыва, прогресс и экспорт в выбранный каталог.
    ///
    /// Почему докачка, а не «скачать заново»: mp3 весит десятки мегабайт, а
    /// мобильный интернет рвётся на каждом втором треке. <c>Range: bytes=N-</c>
    /// у moosic поддержан (206, Content-Range) — см. §6 разбора API, и это
    /// единственный способ не тратить трафик дважды.
    ///
    /// Почему <c>HEAD</c> не используется: сервер отвечает на него 405
    /// Method Not Allowed. Размер берём из JSON (<c>size</c>) или из
    /// Content-Range/Content-Length обычного GET.
    ///
    /// Очередь — <see cref="Channel{T}"/> без ограничения: она в BCL, не
    /// требует NuGet и не блокирует постановщика, даже если качается 8 файлов.
    /// </summary>
    public sealed class DownloadManager : IDownloadManager
    {
        /// <summary>База файлов. Без ?k2=: подпись необязательна и истекает (проверено, 206).</summary>
        private const string FileBase = "https://moosic.my.mail.ru/file/";

        /// <summary>Блок чтения. 64 КБ — компромисс: меньше блоков, чем у 8 КБ, и влезает в L2.</summary>
        private const int BufferSize = 64 * 1024;

        /// <summary>Не чаще 4 событий прогресса в секунду на файл: UI захлёбывается и начинает пропускать кадры.</summary>
        private const int ProgressIntervalMs = 250;

        /// <summary>Окно скользящего среднего для скорости.</summary>
        private const int SpeedWindowMs = 2000;

        /// <summary>Потолок параллельности: больше 8 соединений к чужому серверу — уже невежливо.</summary>
        private const int MaxWorkers = 8;

        // Один HttpClient на всё приложение. Новый на каждый файл — это новый
        // пул сокетов, исчерпание портов и TLS-хендшейк на ровном месте.
        private static readonly HttpClient Http = CreateHttpClient();

        private readonly MediaCache _cache;
        private readonly string _fallbackDir;
        private readonly Func<SettingsDto> _settings;

        /// <summary>
        /// Кого нельзя удалять при чистке кэша по лимиту — сохранённые треки.
        ///
        /// Ставится извне, потому что качалка не знает про библиотеку, и
        /// тащить её сюда значило бы связать два независимых сервиса.
        /// </summary>
        public Func<IReadOnlyCollection<string>> KeepProvider { get; set; }

        private readonly ConcurrentDictionary<string, Entry> _entries =
            new ConcurrentDictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        private readonly Channel<string> _queue = Channel.CreateUnbounded<string>(
            new UnboundedChannelOptions
            {
                SingleReader = false,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });

        /// <summary>
        /// Защищает пару «счётчик воркеров + запись в очередь»: иначе последний
        /// воркер, решивший умереть, и постановщик, только что положивший задачу,
        /// разойдутся — и задача повиснет в пустой очереди навсегда.
        /// </summary>
        private readonly object _gate = new object();

        private int _workers;

        public DownloadManager(MediaCache cache, string downloadDir, Func<SettingsDto> settings)
        {
            if (cache == null) throw new ArgumentNullException("cache");

            _cache = cache;
            _settings = settings;
            // downloadDir здесь — только запасной вариант. Настоящий путь
            // берётся из настроек в момент экспорта: иначе выбранная
            // пользователем папка не применялась бы до перезапуска
            // приложения. Именно так и было: настройка сохранялась, UI её
            // показывал, а файлы продолжали падать в каталог по умолчанию.
            _fallbackDir = string.IsNullOrWhiteSpace(downloadDir)
                ? AppPaths.DownloadsDir
                : downloadDir;

            try
            {
                Directory.CreateDirectory(_fallbackDir);
            }
            catch (Exception)
            {
                // Каталог может быть недоступен — тогда экспорт просто не
                // сработает, а кэш (главное) продолжит работать.
            }
        }

        public event Action<DownloadStateDto> ProgressChanged;
        public event Action<Track> Completed;
        public event Action<DownloadStateDto> Failed;

        // ------------------------------------------------------------------
        //  Постановка в очередь
        // ------------------------------------------------------------------

        public Task EnqueueAsync(IEnumerable<Track> tracks, CancellationToken ct)
        {
            if (tracks == null) return Task.CompletedTask;

            ct.ThrowIfCancellationRequested();

            int desired = DesiredParallelism();
            List<Track> accepted = new List<Track>();
            List<Track> alreadyCached = new List<Track>();

            foreach (Track track in tracks)
            {
                if (track == null) continue;

                // Треки без валидного fileId качать некуда, а restricted не
                // отдаются сервером вообще — ставить их в очередь значит
                // гарантированно получить ошибку через полсекунды.
                if (!track.IsValid || track.IsRestricted) continue;
                if (!IsHexId(track.FileId)) continue;

                string id = track.FileId.ToLowerInvariant();

                if (_cache.Contains(id, track.SizeBytes))
                {
                    alreadyCached.Add(track);
                    continue;
                }

                Entry existing;
                bool skip = false;

                // Проверка и вставка — под одной блокировкой.
                //
                // Раньше это был check-then-act: два параллельных enqueue
                // (двойной клик по «Скачать всё») оба проходили проверку,
                // второй перезаписывал запись первого, и в очередь попадали
                // два одинаковых id. Два воркера лезли в один .part, второй
                // получал IOException, а в худшем случае удалял файл, который
                // первый только что докачал.
                lock (_gate)
                {
                    if (_entries.TryGetValue(id, out existing))
                    {
                        string st;
                        lock (existing) { st = existing.State.State; }

                        if (st == "queued" || st == "running") skip = true;
                    }

                    if (!skip)
                    {
                        Entry entry = new Entry();
                        entry.Track = track;
                        entry.State.FileId = id;
                        entry.State.Title = track.DisplayName;
                        entry.State.State = "queued";
                        entry.State.TotalBytes = track.SizeBytes > 0 ? track.SizeBytes : 0;

                        _entries[id] = entry;
                        accepted.Add(track);
                    }
                }

                if (skip) continue;
            }

            if (accepted.Count > 0)
            {
                lock (_gate)
                {
                    for (int i = 0; i < accepted.Count; i++)
                    {
                        _queue.Writer.TryWrite(accepted[i].FileId.ToLowerInvariant());
                    }

                    while (_workers < desired)
                    {
                        _workers++;

                        // CancellationToken.None явно: воркер живёт, пока
                        // есть очередь, а не пока живёт один вызов
                        // EnqueueAsync. Иначе скачивание обрывалось бы,
                        // как только мост ответил «принято».
                        _ = Task.Run(WorkerLoopAsync, CancellationToken.None);
                    }
                }
            }

            // События — после отпускания всех блокировок: подписчик может
            // дёрнуть Snapshot() обратно в менеджер, и это не должно встать в deadlock.
            for (int i = 0; i < alreadyCached.Count; i++)
            {
                Track track = alreadyCached[i];
                string id = track.FileId.ToLowerInvariant();

                Entry entry;
                bool existed = _entries.TryGetValue(id, out entry);
                if (!existed)
                {
                    entry = new Entry();
                    entry.Track = track;
                    entry.State.FileId = id;
                    entry.State.Title = track.DisplayName;
                    _entries[id] = entry;
                }
                else
                {
                    // Дубль в одном запросе или повторная постановка уже готового
                    // трека: второй раз событие Completed только путает UI.
                    lock (entry) { if (entry.State.State == "done") continue; }
                }

                long size = track.SizeBytes;
                if (size <= 0) size = _cache.GetSize(id);

                lock (entry)
                {
                    entry.State.State = "done";
                    entry.State.ReceivedBytes = size;
                    entry.State.TotalBytes = size;
                }

                RaiseCompleted(track);
            }

            return Task.CompletedTask;
        }

        public void Cancel(string fileId)
        {
            if (string.IsNullOrEmpty(fileId)) return;

            Entry entry;
            if (!_entries.TryGetValue(fileId, out entry)) return;

            string state;
            lock (entry) { state = entry.State.State; }
            if (state != "queued" && state != "running") return;

            // Сообщаем сразу, не дожидаясь, пока воркер заметит отмену: иначе
            // кнопка «отменить» визуально ничего не делает полсекунды.
            ReportFailure(entry, BridgeContract.ErrorCodes.Cancelled, "Скачивание отменено пользователем");

            try
            {
                entry.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Воркер уже закончил и закрыл CTS — отменять нечего.
            }
        }

        public List<DownloadStateDto> Snapshot()
        {
            List<DownloadStateDto> result = new List<DownloadStateDto>(_entries.Count);

            foreach (Entry entry in _entries.Values)
            {
                lock (entry)
                {
                    result.Add(Copy(entry.State));
                }
            }

            return result;
        }

        // ------------------------------------------------------------------
        //  Воркеры
        // ------------------------------------------------------------------

        private async Task WorkerLoopAsync()
        {
            while (true)
            {
                string fileId;

                if (!_queue.Reader.TryRead(out fileId))
                {
                    // Решение «умирать» принимаем только под _gate: постановщик
                    // тоже держит _gate, когда пишет в очередь и считает воркеров.
                    // Так между «очередь пуста» и «воркеров нет» не остаётся щели.
                    bool exit;
                    lock (_gate)
                    {
                        if (!_queue.Reader.TryRead(out fileId))
                        {
                            _workers--;
                            exit = true;
                        }
                        else
                        {
                            exit = false;
                        }
                    }

                    if (exit) return;
                }

                Entry entry;
                if (!_entries.TryGetValue(fileId, out entry)) continue;

                string state;
                lock (entry) { state = entry.State.State; }

                // Пока задача лежала в очереди, её могли отменить.
                if (state != "queued") continue;

                try
                {
                    await DownloadOneAsync(entry).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Внутренний код обязан сам сообщить об ошибке, но если он
                    // всё же упал — задача воркера не должна умереть молча.
                    ReportFailure(entry, Classify(ex), ex.Message);
                }
            }
        }

        private async Task DownloadOneAsync(Entry entry)
        {
            Track track = entry.Track;
            string fileId = entry.State.FileId;
            CancellationToken ct = entry.Cts.Token;

            lock (entry) { entry.State.State = "running"; }

            try
            {
                // Повторная проверка: тот же трек мог скачаться другим путём
                // (локальный сервер, ручной импорт), пока задача ждала в очереди.
                if (_cache.Contains(fileId, track.SizeBytes))
                {
                    CompleteSucceeded(entry);
                    return;
                }

                int attempt = 0;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    attempt++;

                    long have = _cache.GetPartialSize(fileId);
                    long total = 0;

                    using (HttpRequestMessage request = BuildRequest(fileId, have))
                    using (HttpResponseMessage response = await Http.SendAsync(
                        request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                    {
                        // 416 значит, что .part уже не меньше файла: либо он
                        // полный (тогда Commit его примет), либо длиннее нужного
                        // (тогда он мусор). Разбираться дороже, чем качать заново.
                        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                        {
                            if (attempt > 1)
                            {
                                ReportFailure(entry, BridgeContract.ErrorCodes.Network,
                                    "Сервер не отдаёт файл целиком (416).");
                                return;
                            }

                            _cache.Delete(fileId);
                            continue;
                        }

                        if (response.StatusCode == HttpStatusCode.NotFound)
                        {
                            ReportFailure(entry, BridgeContract.ErrorCodes.NotFound,
                                "Файл не найден на сервере: " + fileId);
                            return;
                        }

                        if (!response.IsSuccessStatusCode)
                        {
                            ReportFailure(entry, BridgeContract.ErrorCodes.Network,
                                "HTTP " + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
                            return;
                        }

                        // Сервер мог проигнорировать Range и отдать 200 с начала.
                        bool append = response.StatusCode == HttpStatusCode.PartialContent && have > 0;

                        long start = 0;

                        System.Net.Http.Headers.ContentRangeHeaderValue range =
                            response.Content.Headers.ContentRange;
                        if (range != null)
                        {
                            if (range.From.HasValue) start = range.From.Value;
                            if (range.Length.HasValue) total = range.Length.Value;
                        }

                        if (total <= 0 && response.Content.Headers.ContentLength.HasValue)
                        {
                            total = start + response.Content.Headers.ContentLength.Value;
                        }

                        if (total <= 0) total = track.SizeBytes;

                        if (!append || start != have)
                        {
                            // Начинаем с нуля: остаток прошлой попытки нельзя
                            // приписывать к новому потоку байт — получится файл
                            // правильного размера, но с мусором внутри.
                            start = 0;
                            _cache.Delete(fileId);
                        }

                        await ReadBodyAsync(entry, response, fileId, start, total, ct).ConfigureAwait(false);
                    }

                    long got = _cache.GetPartialSize(fileId);

                    if (total > 0 && got != total)
                    {
                        // Недокачанный файл оставляем: при следующем запросе
                        // продолжим с места обрыва, а не с нуля.
                        ReportFailure(entry, BridgeContract.ErrorCodes.Network,
                            "Получено " + got + " из " + total + " байт.");
                        return;
                    }

                    long expected = total > 0 ? total : got;

                    try
                    {
                        // Commit сам сверит размер и не выпустит обрезанный файл.
                        _cache.Commit(fileId, expected);
                    }
                    catch (IOException ex)
                    {
                        ReportFailure(entry, BridgeContract.ErrorCodes.Network, ex.Message);
                        return;
                    }

                    CompleteSucceeded(entry);
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                // .part намеренно остаётся на диске: докачаем при следующем запросе.
                if (ct.IsCancellationRequested)
                {
                    ReportFailure(entry, BridgeContract.ErrorCodes.Cancelled, "Скачивание отменено");
                }
                else
                {
                    // HttpClient.Timeout не отменял наш токен — значит, истёк
                    // таймаут запроса, а не пользователь нажал «отменить».
                    ReportFailure(entry, BridgeContract.ErrorCodes.Timeout, "Превышено время ожидания загрузки");
                }
            }
            catch (Exception ex)
            {
                ReportFailure(entry, Classify(ex), ex.Message);
            }
        }

        private async Task ReadBodyAsync(
            Entry entry,
            HttpResponseMessage response,
            string fileId,
            long start,
            long total,
            CancellationToken ct)
        {
            long received = start;

            using (Stream source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            using (Stream target = _cache.OpenPartialWrite(fileId))
            {
                byte[] buffer = new byte[BufferSize];

                // Первое событие — сразу, чтобы UI показал «началось», а не
                // висел в «в очереди» до первого блока.
                UpdateProgress(entry, received, total, 0);

                // Начальная точка для скорости: без неё первые ~2 секунды
                // показывался бы ноль, пока не наберётся два замера.
                RecordSample(entry, received);

                while (true)
                {
                    // Проверка отмены в каждом блоке, а не только до начала:
                    // иначе отмена на 25-мегабайтном файле ждала бы конца загрузки.
                    ct.ThrowIfCancellationRequested();

                    int read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                    if (read <= 0) break;

                    await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);

                    received += read;
                    RecordSample(entry, received);
                    MaybeRaiseProgress(entry, received, total);
                }

                await target.FlushAsync(ct).ConfigureAwait(false);
            }

            // Финальное событие без throttle: последний блок может прийти
            // раньше, чем истечёт окно, и полоса застыла бы на 97%.
            UpdateProgress(entry, received, total, ComputeSpeed(entry));
        }

        // ------------------------------------------------------------------
        //  События
        // ------------------------------------------------------------------

        private void CompleteSucceeded(Entry entry)
        {
            Track track = entry.Track;
            long size;

            lock (entry)
            {
                if (entry.State.State == "done") return;
                entry.State.State = "done";
                entry.State.ErrorCode = "";
                entry.State.ErrorMessage = "";
                size = entry.State.ReceivedBytes;
            }

            if (size <= 0) size = _cache.GetSize(entry.State.FileId);

            DownloadStateDto snapshot;
            lock (entry)
            {
                entry.State.ReceivedBytes = size;
                entry.State.TotalBytes = Math.Max(entry.State.TotalBytes, size);
                entry.State.BytesPerSecond = 0;
                snapshot = Copy(entry.State);
            }

            try
            {
                if (ProgressChanged != null) ProgressChanged(snapshot);
            }
            catch (Exception ex)
            {
                Log.Warn("DL", "Подписчик прогресса упал: " + ex.Message);
            }

            RaiseCompleted(track);
            Log.Info("DL", "Готово: " + track.DisplayName + " (" + size + " Б)");

            // Экспорт — после того как файл уже в кэше: провал копирования не
            // делает скачивание неуспешным, поэтому и в фоне.
            //
            // Копируем ВСЕГДА, а не только при OrganizeByArtist: эта настройка
            // отвечает за подпапки «Исполнитель/Альбом», а не за сам экспорт.
            // Раньше при выключенной сортировке файл не попадал в папку
            // скачивания вообще — оставался только в кэше.
            _ = Task.Run(() => CopyToDownloadDir(track));

            // Лимит кэша применяется сразу после каждой загрузки, а не
            // «когда-нибудь»: иначе настройка «не больше N ГБ» ничего не
            // делает, и кэш растёт, пока не кончится диск.
            _ = Task.Run(() => EnforceCacheLimit());
        }

        /// <summary>
        /// Удалить самое старое из кэша, если он больше лимита из настроек.
        ///
        /// Файлы библиотеки не трогаем: человек их сохранил осознанно, и
        /// молча выкинуть их из кэша — значит показать «скачано» там, где
        /// файла уже нет.
        /// </summary>
        private void EnforceCacheLimit()
        {
            try
            {
                SettingsDto settings = CurrentSettings();
                long limit = settings == null ? 0 : settings.CacheLimitBytes;

                // 0 = без ограничения (так и написано в настройках).
                if (limit <= 0) return;

                if (_cache.GetStats().TotalBytes <= limit) return;

                var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                if (KeepProvider != null)
                {
                    IReadOnlyCollection<string> saved = KeepProvider();
                    if (saved != null)
                    {
                        foreach (string id in saved)
                            if (!string.IsNullOrEmpty(id)) keep.Add(id);
                    }
                }

                int removed = _cache.TrimToLimit(limit, keep);

                if (removed > 0)
                {
                    Log.Info("CACHE", "лимит " + (limit / 1048576) + " МБ: удалено файлов " + removed
                        + ", сохранено " + keep.Count);
                }
            }
            catch (Exception ex)
            {
                // Уборка кэша не должна ломать скачивание.
                Log.Warn("CACHE", "уборка по лимиту: " + ex.Message);
            }
        }

        private void ReportFailure(Entry entry, string code, string message)
        {
            DownloadStateDto snapshot;
            lock (entry)
            {
                string state = entry.State.State;
                if (state == "failed" || state == "done" || state == "cancelled") return;

                entry.State.State = code == BridgeContract.ErrorCodes.Cancelled ? "cancelled" : "failed";
                entry.State.ErrorCode = code;
                entry.State.ErrorMessage = message ?? "";
                entry.State.BytesPerSecond = 0;
                snapshot = Copy(entry.State);
            }

            try
            {
                if (Failed != null) Failed(snapshot);
            }
            catch (Exception ex)
            {
                Log.Warn("DL", "Подписчик ошибок упал: " + ex.Message);
            }

            Log.Warn("DL", "Ошибка " + code + " (" + snapshot.FileId + "): " + message);
        }

        private void RaiseCompleted(Track track)
        {
            try
            {
                if (Completed != null) Completed(track);
            }
            catch (Exception ex)
            {
                Log.Warn("DL", "Подписчик завершения упал: " + ex.Message);
            }
        }

        private void MaybeRaiseProgress(Entry entry, long received, long total)
        {
            long now = Environment.TickCount64;

            lock (entry)
            {
                if (now - entry.LastProgressMs < ProgressIntervalMs) return;
            }

            UpdateProgress(entry, received, total, ComputeSpeed(entry));
        }

        private void UpdateProgress(Entry entry, long received, long total, double speed)
        {
            DownloadStateDto snapshot;
            lock (entry)
            {
                entry.LastProgressMs = Environment.TickCount64;
                entry.State.ReceivedBytes = received;
                if (total > 0) entry.State.TotalBytes = total;
                if (speed > 0) entry.State.BytesPerSecond = speed;
                snapshot = Copy(entry.State);
            }

            try
            {
                if (ProgressChanged != null) ProgressChanged(snapshot);
            }
            catch (Exception ex)
            {
                Log.Warn("DL", "Подписчик прогресса упал: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------
        //  Скорость
        // ------------------------------------------------------------------

        /// <summary>
        /// Скользящее среднее за ~2 секунды. Именно среднее, а не мгновенная
        /// скорость: последний блок 64 КБ даёт скачок в разы, и цифра в UI
        /// начинает дрожать, хотя канал ровный.
        /// </summary>
        private static double ComputeSpeed(Entry entry)
        {
            lock (entry)
            {
                List<Sample> samples = entry.Samples;
                long now = Environment.TickCount64;

                // Держим один сэмпл чуть старше окна: иначе на медленном канале
                // окно схлопывается в точку и деление даёт мусор.
                while (samples.Count > 2 && samples[1].Ms < now - SpeedWindowMs)
                {
                    samples.RemoveAt(0);
                }

                if (samples.Count < 2) return 0;

                Sample first = samples[0];
                Sample last = samples[samples.Count - 1];

                long span = last.Ms - first.Ms;
                if (span <= 0) return 0;

                long bytes = last.Bytes - first.Bytes;
                if (bytes <= 0) return 0;

                return bytes * 1000.0 / span;
            }
        }

        private static void RecordSample(Entry entry, long received)
        {
            lock (entry)
            {
                entry.Samples.Add(new Sample(Environment.TickCount64, received));

                // Жёсткий потолок: при быстром канале сэмплы копятся быстрее,
                // чем их успевает вытеснять окно.
                if (entry.Samples.Count > 512) entry.Samples.RemoveRange(0, 256);
            }
        }

        // ------------------------------------------------------------------
        //  Экспорт в каталог пользователя
        // ------------------------------------------------------------------

        /// <summary>
        /// Куда экспортировать скачанное. Читается из настроек КАЖДЫЙ раз:
        /// пользователь может сменить папку на ходу, и это должно работать
        /// без перезапуска.
        ///
        /// Проверки не паранойя:
        ///   * путь из settings.json можно править руками, поэтому он
        ///     нормализуется через GetFullPath;
        ///   * если папку нельзя создать (нет прав, отключён диск), честно
        ///     откатываемся на каталог по умолчанию и пишем в журнал —
        ///     лучше положить файл не туда, чем не положить вообще;
        ///   * внутрь кэша копировать нельзя: это тот же файл, и копия
        ///     съест место дважды.
        /// </summary>
        private string ResolveDownloadDir(SettingsDto settings)
        {
            string wanted = settings == null ? "" : (settings.DownloadDir ?? "").Trim();

            if (wanted.Length == 0)
                return _fallbackDir;

            string resolved;

            try
            {
                resolved = Path.GetFullPath(wanted);
            }
            catch (Exception ex)
            {
                Log.Warn("DL", "некорректный путь скачивания «" + wanted + "»: " + ex.Message);
                return _fallbackDir;
            }

            // Кэш — служебный каталог, экспорт туда бессмысленен.
            //
            // Сравниваем по границе сегмента, а не по префиксу строки: иначе
            // «...\MMMM\cache_backup» тоже считался бы кэшем, и выбранная
            // пользователем папка молча игнорировалась бы.
            string cacheRoot = Path.GetFullPath(AppPaths.CacheDir)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            string resolvedTrimmed = resolved
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            bool insideCache =
                string.Equals(resolvedTrimmed, cacheRoot, StringComparison.OrdinalIgnoreCase) ||
                resolvedTrimmed.StartsWith(cacheRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

            if (insideCache)
            {
                Log.Warn("DL", "путь скачивания внутри кэша, использую каталог по умолчанию");
                return _fallbackDir;
            }

            try
            {
                Directory.CreateDirectory(resolved);
                return resolved;
            }
            catch (Exception ex)
            {
                Log.Warn("DL", "каталог «" + resolved + "» недоступен: " + ex.Message);
                return _fallbackDir;
            }
        }

        private void CopyToDownloadDir(Track track)
        {
            try
            {
                string source = _cache.GetPath(track.FileId);
                if (!File.Exists(source)) return;

                SettingsDto settings = CurrentSettings();
                bool organize = settings != null && settings.OrganizeByArtist;

                string dir = ResolveDownloadDir(settings);
                if (organize && !string.IsNullOrWhiteSpace(track.Artist))
                {
                    dir = Path.Combine(dir, FileNameSanitizer.Sanitize(track.Artist));

                    if (!string.IsNullOrWhiteSpace(track.Album))
                    {
                        dir = Path.Combine(dir, FileNameSanitizer.Sanitize(track.Album));
                    }
                }

                Directory.CreateDirectory(dir);

                // ForTrack добавляет [fileId] в имя: без него два разных
                // «Intro» одного исполнителя затирают друг друга.
                string name = FileNameSanitizer.ForTrack(track.Artist, track.Title, track.FileId);
                string target = Path.Combine(dir, name);

                // Копируем, а не перемещаем: кэш — источник для плеера и
                // офлайна, вырезать файл оттуда значит сломать воспроизведение.
                File.Copy(source, target, true);

                Log.Info("DL", "Экспорт: " + target);
            }
            catch (Exception ex)
            {
                // Скачивание уже успешно — это главное. Провал копирования
                // (нет прав, диск полон, файл занят) не должен выглядеть ошибкой загрузки.
                Log.Warn("DL", "Не удалось скопировать в каталог загрузок: " + ex.Message);
            }
        }

        private SettingsDto CurrentSettings()
        {
            try
            {
                return _settings == null ? null : _settings();
            }
            catch (Exception ex)
            {
                Log.Warn("DL", "Настройки недоступны: " + ex.Message);
                return null;
            }
        }

        // ------------------------------------------------------------------
        //  Внутренности
        // ------------------------------------------------------------------

        private HttpRequestMessage BuildRequest(string fileId, long have)
        {
            HttpRequestMessage request = new HttpRequestMessage(
                HttpMethod.Get,
                FileBase + fileId + ".mp3");

            if (have > 0)
            {
                // Продолжаем ровно с последнего записанного байта. HEAD не
                // используем: он здесь 405 (см. §6 разбора API).
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);
            }

            return request;
        }

        private static HttpClient CreateHttpClient()
        {
            HttpClient client = new HttpClient();

            // Таймаут на весь запрос, включая чтение тела. 10 минут — это
            // 30 МБ на скорости 50 КБ/с: даже EDGE успевает, а мёртвый сокет
            // не висит вечно.
            client.Timeout = TimeSpan.FromMinutes(10);

            // Честный User-Agent, не притворяемся браузером (см. AGENTS.md).
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "MMMM/0.1");

            return client;
        }

        private int DesiredParallelism()
        {
            int max = 3;

            SettingsDto settings = CurrentSettings();
            if (settings != null && settings.MaxParallelDownloads > 0)
            {
                max = settings.MaxParallelDownloads;
            }

            if (max < 1) max = 1;
            if (max > MaxWorkers) max = MaxWorkers;

            return max;
        }

        /// <summary>
        /// Код ошибки из исключения. Коды — из BridgeContract.ErrorCodes,
        /// UI переводит их в текст, поэтому произвольные строки здесь недопустимы.
        /// </summary>
        private static string Classify(Exception ex)
        {
            if (ex is OperationCanceledException) return BridgeContract.ErrorCodes.Cancelled;

            IOException io = ex as IOException;
            if (io != null)
            {
                int win32 = io.HResult & 0xFFFF;

                // 0x70 ERROR_DISK_FULL, 0x27 ERROR_HANDLE_DISK_FULL —
                // единственный случай, когда пользователю нужно освободить
                // место, а не «проверить сеть».
                if (win32 == 0x70 || win32 == 0x27) return BridgeContract.ErrorCodes.DiskFull;

                return BridgeContract.ErrorCodes.Network;
            }

            if (ex is UnauthorizedAccessException) return BridgeContract.ErrorCodes.Permission;
            if (ex is TimeoutException) return BridgeContract.ErrorCodes.Timeout;
            if (ex is HttpRequestException) return BridgeContract.ErrorCodes.Network;
            if (ex is System.Net.Sockets.SocketException) return BridgeContract.ErrorCodes.Network;

            return BridgeContract.ErrorCodes.Network;
        }

        private static bool IsHexId(string fileId)
        {
            if (fileId == null || fileId.Length != 32) return false;

            for (int i = 0; i < fileId.Length; i++)
            {
                char c = fileId[i];
                bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!hex) return false;
            }

            return true;
        }

        private static DownloadStateDto Copy(DownloadStateDto state)
        {
            DownloadStateDto copy = new DownloadStateDto();
            copy.FileId = state.FileId;
            copy.Title = state.Title;
            copy.State = state.State;
            copy.ReceivedBytes = state.ReceivedBytes;
            copy.TotalBytes = state.TotalBytes;
            copy.BytesPerSecond = state.BytesPerSecond;
            copy.ErrorCode = state.ErrorCode;
            copy.ErrorMessage = state.ErrorMessage;
            return copy;
        }

        private struct Sample
        {
            public long Ms;
            public long Bytes;

            public Sample(long ms, long bytes)
            {
                Ms = ms;
                Bytes = bytes;
            }
        }

        private sealed class Entry
        {
            public Track Track;
            public DownloadStateDto State = new DownloadStateDto();
            public CancellationTokenSource Cts = new CancellationTokenSource();

            /// <summary>Время последнего события прогресса, мс TickCount64.</summary>
            public long LastProgressMs;

            /// <summary>Замеры (время, байты) для скользящего среднего скорости.</summary>
            public List<Sample> Samples = new List<Sample>();
        }
    }
}
