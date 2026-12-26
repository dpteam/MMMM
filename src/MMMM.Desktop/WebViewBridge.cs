using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MMMM.Desktop
{
    /// <summary>
    /// Мост Windows ↔ UI.
    ///
    /// Отличие от Android: здесь есть нормальный асинхронный postMessage,
    /// поэтому запросы не блокируют UI-поток. Каждый запрос уходит в
    /// Task.Run и возвращается отдельным сообщением — иначе долгий ответ
    /// каталога замораживает окно, и это выглядит как «программа зависла».
    /// </summary>
    public sealed class WebViewBridge
    {
        private readonly WebView2 _view;
        private readonly Core.Ipc.BridgeDispatcher _dispatcher;
        private int _pending;

        /// <summary>
        /// ID потока, на котором создан WebView2. Запоминается в конструкторе,
        /// потому что он всегда вызывается с UI-потока.
        ///
        /// Почему не Control.InvokeRequired: он возвращает false, когда
        /// обращение идёт с «неправильного» потока, но у контрола ещё нет
        /// хэндла — и тогда вызов уходит напрямую, минуя маршалинг. Именно
        /// так ответы моста уходили в CoreWebView2 из фонового потока, и
        /// WebView2 их отвергал:
        ///   "CoreWebView2 can only be accessed from the UI thread".
        /// Снаружи это выглядело так, будто в Windows-версии не нажимается
        /// вообще ничего: запрос уходил, ответ не приходил.
        /// Сравнение с сохранённым ID потока от этой неоднозначности не
        /// зависит.
        /// </summary>
        private readonly int _uiThreadId;

        public WebViewBridge(WebView2 view, Core.Ipc.BridgeDispatcher dispatcher)
        {
            _view = view;
            _dispatcher = dispatcher;
            _uiThreadId = Environment.CurrentManagedThreadId;

            _dispatcher.Outgoing += Post;

            _view.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
        }

        /// <summary>Сколько запросов сейчас в работе. Для индикатора в журнале.</summary>
        public int Pending
        {
            get { return Volatile.Read(ref _pending); }
        }

        private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (!string.Equals(e.Source, WebAssets.RootUrl, StringComparison.OrdinalIgnoreCase)) return;
            string json;

            try
            {
                json = ReadMessage(e);
            }
            catch (Exception ex)
            {
                Core.Storage.Log.Warn("BRG", "не удалось прочитать сообщение: " + ex.Message);
                return;
            }

            if (string.IsNullOrEmpty(json))
            {
                Core.Storage.Log.Warn("BRG", "пустое сообщение от UI");
                return;
            }

            Interlocked.Increment(ref _pending);

            // Task.Run обязателен: обработчик вызывается на UI-потоке, а
            // любой await сетевого запроса прямо здесь заблокировал бы окно.
            Task.Run(async () =>
            {
                string response;

                try
                {
                    using (var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2)))
                    {
                        response = await _dispatcher.HandleAsync(json, cts.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    // HandleAsync сам ловит всё, но если упало здесь — UI
                    // всё равно должен получить ответ, иначе кнопка повиснет.
                    Core.Storage.Log.Error("BRG", "сбой обработки: " + ex.Message);
                    response = "{\"id\":\"\",\"ok\":false,\"error\":{\"code\":\"unknown\",\"message\":\"Внутренняя ошибка\"}}";
                }
                finally
                {
                    Interlocked.Decrement(ref _pending);
                }

                Post(response);
            });
        }

        /// <summary>
        /// Достать текст сообщения из события WebView2.
        ///
        /// Тонкость, на которой всё ломалось: bridge.js отправляет СТРОКУ
        /// (JSON.stringify результата), а не объект. Для строки
        /// <c>WebMessageAsJson</c> возвращает не наш JSON, а JSON-строку в
        /// кавычках с экранированием:
        ///
        ///     "{\"cmd\":\"app.info\",\"id\":\"1\"}"
        ///
        /// Диспетчер разбирал это как документ, получал корень-строку, не
        /// находил в нём полей и отвечал «неизвестная команда». Снаружи это
        /// выглядело так, будто в Windows-версии не нажимается вообще
        /// ничего: запросы уходили, ответы были ошибкой.
        ///
        /// На Android мост передаёт строку напрямую через
        /// JavascriptInterface, поэтому там та же ошибка не проявлялась.
        /// </summary>
        private static string ReadMessage(CoreWebView2WebMessageReceivedEventArgs e)
        {
            // Штатный путь: сообщение было строкой. Метод без аргументов
            // бросает исключение, если пришёл объект.
            try
            {
                string asString = e.TryGetWebMessageAsString();
                if (!string.IsNullOrEmpty(asString)) return asString;
            }
            catch (Exception)
            {
                // Сообщение было объектом — ниже возьмём WebMessageAsJson.
            }

            string raw = e.WebMessageAsJson;
            if (string.IsNullOrEmpty(raw)) return "";

            // Страховка: если пришла JSON-строка в кавычках — снимаем слой.
            if (raw.Length > 1 && raw[0] == '"')
            {
                try
                {
                    string unwrapped = System.Text.Json.JsonSerializer.Deserialize<string>(raw);
                    if (unwrapped != null) return unwrapped;
                }
                catch (System.Text.Json.JsonException)
                {
                    // Не строка — вернём как есть.
                }
            }

            return raw;
        }

        /// <summary>Отправить строку в UI. Можно из любого потока.</summary>
        public void Post(string json)
        {
            if (string.IsNullOrEmpty(json)) return;

            // Проверка потока — по сохранённому ID, а не через InvokeRequired:
            // см. комментарий у поля _uiThreadId. Без этого ответы моста
            // уходили в CoreWebView2 из фонового потока и отвергались.
            if (Environment.CurrentManagedThreadId != _uiThreadId)
            {
                try
                {
                    if (_view.IsDisposed || !_view.IsHandleCreated) return;

                    _view.BeginInvoke(new Action<string>(Post), json);
                }
                catch (Exception ex)
                {
                    // Окно закрывается — нормальный конец работы.
                    Core.Storage.Log.Warn("BRG", "не удалось поставить в очередь: " + ex.Message);
                }

                return;
            }

            try
            {
                if (_view.IsDisposed || _view.CoreWebView2 == null) return;

                _view.CoreWebView2.PostWebMessageAsJson(json);
            }
            catch (Exception ex)
            {
                // Окно закрывается — это нормальный конец работы, а не ошибка.
                Core.Storage.Log.Warn("BRG", "не удалось отправить сообщение: " + ex.Message);
            }
        }
    }
}
