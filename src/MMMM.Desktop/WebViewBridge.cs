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

        public WebViewBridge(WebView2 view, Core.Ipc.BridgeDispatcher dispatcher)
        {
            _view = view;
            _dispatcher = dispatcher;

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
            string json;

            try
            {
                json = e.WebMessageAsJson;
            }
            catch (Exception ex)
            {
                Core.Storage.Log.Warn("BRG", "не удалось прочитать сообщение: " + ex.Message);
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

        /// <summary>Отправить строку в UI. Можно из любого потока.</summary>
        public void Post(string json)
        {
            if (string.IsNullOrEmpty(json)) return;

            try
            {
                if (_view.IsDisposed || _view.CoreWebView2 == null) return;

                if (_view.InvokeRequired)
                    _view.BeginInvoke(new Action<string>(Post), json);
                else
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