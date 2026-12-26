using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MMMM.Core.Abstractions;
using MMMM.Core.Ipc;
using MMMM.Core.Storage;

namespace MMMM.Core.Api
{
    /// <summary>
    /// Тело ответа вместе с фактическим адресом документа.
    /// Адрес нужен, чтобы отличить выдачу поиска от страницы артиста,
    /// на которую mail.ru уводит редиректом.
    /// </summary>
    public sealed class HttpText
    {
        public readonly string Body;
        public readonly string FinalUrl;

        public HttpText(string body, string finalUrl)
        {
            Body = body ?? "";
            FinalUrl = finalUrl ?? "";
        }

        /// <summary>Редирект был: адрес отличается от запрошенного.</summary>
        public bool WasRedirected(string requestedUrl)
        {
            return !string.IsNullOrEmpty(requestedUrl)
                && !string.Equals(requestedUrl, FinalUrl, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Тонкая обёртка над HttpClient для JSON-эндпоинтов каталога.
    ///
    /// HttpClient — один на процесс: он держит пул соединений, а создание
    /// нового на каждый запрос исчерпывает порты (классическая грабля .NET).
    ///
    /// Здесь же живёт троттлинг: mail.ru начинает отдавать 5xx, если долбить
    /// каталог без паузы (docs/research/mailru-music-api.md §9). Поэтому старт
    /// любого запроса отделён от предыдущего минимум 150 мс. Пауза между
    /// стартами, а не между завершениями: сама передача идёт параллельно.
    /// </summary>
    public sealed class HttpJson
    {
        private const string UserAgent = "MMMM/0.1";
        private const int MinGapMs = 150;

        private static readonly HttpClient Client = CreateClient();

        // Один семафор на процесс, а не на экземпляр: экземпляров может быть
        // несколько (тесты, разные экраны), а сервер у всех один.
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);
        private static DateTime _lastRequestUtc = DateTime.MinValue;

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            // HTML-поиск mail.ru отдаёт числа строками («durationInSeconds»:
            // «155»), и один и тот же парсер используется для обоих источников.
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip
        };

        private static HttpClient CreateClient()
        {
            var client = new HttpClient(new HttpClientHandler { UseCookies = false });
            // Таймаут ограничен, чтобы «зависший» сокет не держал кнопку в
            // состоянии «…» минутами. Истечение таймаута приходит как
            // TaskCanceledException с неотменённым токеном — ниже это "timeout".
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            return client;
        }

        /// <summary>GET и разбор тела как JSON. Ошибки — <see cref="MusicApiException"/>.</summary>
        public async Task<T> GetJsonAsync<T>(string url, CancellationToken ct)
        {
            string body = await GetStringAsync(url, ct).ConfigureAwait(false);
            try
            {
                T value = JsonSerializer.Deserialize<T>(body, JsonOptions);
                if (value is null)
                    throw new MusicApiException(BridgeContract.ErrorCodes.Parse,
                        "empty json from " + url);

                return value;
            }
            catch (JsonException ex)
            {
                Log.Error("API", "Не разобрал JSON с " + url + ": " + ex.Message);
                throw new MusicApiException(BridgeContract.ErrorCodes.Parse,
                    "bad json from " + url + ": " + ex.Message, ex);
            }
            catch (NotSupportedException ex)
            {
                throw new MusicApiException(BridgeContract.ErrorCodes.Parse,
                    "unsupported json shape from " + url + ": " + ex.Message, ex);
            }
        }

        /// <summary>GET сырого тела. Кэш каталога хранит именно строку ответа.</summary>
        public async Task<string> GetStringAsync(string url, CancellationToken ct)
        {
            HttpText result = await GetTextAsync(url, ct).ConfigureAwait(false);
            return result.Body;
        }

        /// <summary>
        /// GET с информацией о конечном адресе.
        ///
        /// Нужно поиску: mail.ru отвечает 301 и уводит на страницу артиста,
        /// если запрос похож на имя исполнителя. HttpClient следует за
        /// редиректом сам, но без конечного URL мы не отличим «нашли 200
        /// треков в выдаче» от «попали на страницу артиста и собрали там
        /// всё, что было». Для UI это разные сообщения.
        /// </summary>
        public async Task<HttpText> GetTextAsync(string url, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(url))
                throw new MusicApiException(BridgeContract.ErrorCodes.BadRequest, "empty url");

            await ThrottleAsync(ct).ConfigureAwait(false);

            try
            {
                using (var response = await Client
                    .GetAsync(url, HttpCompletionOption.ResponseContentRead, ct)
                    .ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        string errorBody = "";
                        try
                        {
                            errorBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                        }
                        catch (Exception)
                        {
                            // Тело ошибки — диагностика, не более. Молча теряем.
                        }

                        throw FromStatus(response.StatusCode, url, errorBody);
                    }

                    string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

                    // RequestMessage.RequestUri после авторедиректа — это
                    // фактический адрес документа, а не запрошенный.
                    string finalUrl = response.RequestMessage?.RequestUri?.ToString() ?? url;

                    return new HttpText(body, finalUrl);
                }
            }
            catch (MusicApiException)
            {
                throw;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Отмена вызывающим — это не ошибка сети, пусть разбирается он сам.
                throw;
            }
            catch (OperationCanceledException ex)
            {
                Log.Warn("API", "Таймаут запроса " + url);
                throw new MusicApiException(BridgeContract.ErrorCodes.Timeout,
                    "timeout: " + url, ex);
            }
            catch (HttpRequestException ex)
            {
                // Сюда же попадают DNS-ошибки и обрыв TLS.
                Log.Warn("API", "Сеть недоступна для " + url + ": " + ex.Message);
                throw new MusicApiException(BridgeContract.ErrorCodes.Network,
                    "network error: " + url + " (" + ex.Message + ")", ex);
            }
        }

        private static MusicApiException FromStatus(HttpStatusCode status, string url, string body)
        {
            int code = (int)status;
            string errorCode;

            if (status == HttpStatusCode.NotFound)
            {
                // Пустой 404 у mail.ru = нет маршрута: чаще всего забыт
                // trailing slash (см. §2 разбора API).
                errorCode = BridgeContract.ErrorCodes.NotFound;
            }
            else if (status == HttpStatusCode.Unauthorized || status == HttpStatusCode.Forbidden)
            {
                // Эндпоинт существует, но анониму не положен.
                errorCode = BridgeContract.ErrorCodes.Unavailable;
            }
            else if (code >= 500)
            {
                errorCode = BridgeContract.ErrorCodes.Network;
            }
            else if (code >= 400)
            {
                errorCode = BridgeContract.ErrorCodes.BadRequest;
            }
            else
            {
                errorCode = BridgeContract.ErrorCodes.Unknown;
            }

            string message = "GET " + url + " -> " + code.ToString(CultureInfo.InvariantCulture);
            if (!string.IsNullOrEmpty(body))
                message += ": " + Truncate(body, 200);

            return new MusicApiException(errorCode, message);
        }

        private static string Truncate(string value, int max)
        {
            if (value == null) return "";
            string flat = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return flat.Length <= max ? flat : flat.Substring(0, max) + "…";
        }

        /// <summary>Гарантирует паузу между стартами запросов.</summary>
        private static async Task ThrottleAsync(CancellationToken ct)
        {
            await Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                double sinceLast = (DateTime.UtcNow - _lastRequestUtc).TotalMilliseconds;
                int wait = MinGapMs - (int)sinceLast;
                if (wait > 0)
                {
                    await Task.Delay(wait, ct).ConfigureAwait(false);
                }

                _lastRequestUtc = DateTime.UtcNow;
            }
            finally
            {
                Gate.Release();
            }
        }
    }
}
