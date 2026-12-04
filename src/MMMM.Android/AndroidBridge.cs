using System;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Webkit;
using MMMM.Core.Ipc;
using Log = MMMM.Core.Storage.Log;

namespace MMMM.Droid
{
    /// <summary>
    /// Мост Android ↔ UI.
    ///
    /// Отличие от Windows: JavascriptInterface вызывается на фоновом потоке
    /// WebView и НЕ умеет возвращать Promise. Поэтому запрос уходит в
    /// Task.Run, а ответ возвращается отдельным вызовом window.__mmmmEvent —
    /// ровно так же, как события. UI не различает платформы, потому что
    /// bridge.js ждёт ответ по id в общем обработчике.
    ///
    /// Правило то же, что и на Windows: каждый запрос получает ровно один
    /// ответ, даже если всё упало.
    /// </summary>
    public sealed class AndroidBridge : Java.Lang.Object
    {
        private const string Tag = "MMMM";

        private readonly MainActivity _activity;
        private readonly BridgeDispatcher _dispatcher;
        private readonly WebView _web;

        public AndroidBridge(MainActivity activity, BridgeDispatcher dispatcher, WebView web)
        {
            _activity = activity;
            _dispatcher = dispatcher;
            _web = web;

            // События ядра (прогресс скачивания, библиотека) — в UI.
            _dispatcher.Outgoing += OnOutgoing;
        }

        private void OnOutgoing(string json)
        {
            _activity.PostEvent(json);
        }

        /// <summary>
        /// Вызывается из JS: window.MMMM.postMessage(json).
        ///
        /// [JavascriptInterface] обязателен: без атрибута метод не виден из
        /// JS, и мост молча не работает (ни ошибки, ни исключения).
        /// </summary>
        [JavascriptInterface]
        [Java.Interop.Export("postMessage")]
        public void PostMessage(string json)
        {
            if (string.IsNullOrEmpty(json)) return;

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
                    Log.Error(Tag, "bridge: " + ex.Message);
                    response = "{\"id\":\"\",\"ok\":false,\"error\":{\"code\":\"unknown\",\"message\":\"Внутренняя ошибка\"}}";
                }

                // Ответ уходит тем же путём, что и события: JS сам разберёт,
                // что это — ответ по id или событие.
                _activity.PostEvent(response);
            });
        }
    }
}