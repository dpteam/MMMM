using System;
using System.IO;
using Android.Content;
using Android.Webkit;
using Log = MMMM.Core.Storage.Log;

namespace MMMM.Droid
{
    /// <summary>
    /// Отдаёт UI из Assets по адресу https://mmmm.local/...
    ///
    /// Почему перехват, а не file:///android_asset: у file:// в WebView нет
    /// нормальных правил для fetch и для модулей, а UI грузит переводы и
    /// ходит в API через fetch. На file:// это либо молча не работает, либо
    /// работает по-разному на разных версиях Android.
    ///
    /// Перехват даёт ровно тот же origin, что у Windows, поэтому вёрстка
    /// одна и та же.
    /// </summary>
    public sealed class AssetWebViewClient : WebViewClient
    {
        private const string Tag = "MMMM";
        private readonly MainActivity _activity;

        public AssetWebViewClient(MainActivity activity)
        {
            _activity = activity;
        }

        /// <summary>
        /// Страница догрузилась — повторить отступы системных панелей.
        ///
        /// Слушатель WindowInsets срабатывает один раз, при создании окна,
        /// то есть ДО того, как в WebView появится документ. Записанные тогда
        /// CSS-переменные пропадают вместе с первой страницей. Здесь мы
        /// повторяем их уже на живой странице — иначе шапка остаётся под
        /// статус-баром (проверено на Samsung).
        /// </summary>
        public override void OnPageFinished(WebView view, string url)
        {
            base.OnPageFinished(view, url);

            try
            {
                _activity.ReapplyInsets();
#if MMMM_DEVICE_TEST
                if (_activity.PackageName == "xyz.dartpower.mmmm.qa") DeviceProbe.Start(view);
#endif
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, "page finished: " + ex.Message);
            }
        }

        // JavascriptInterface доступен документам WebView. Внешние ссылки открывает
        // браузер через app.openUrl, внутри WebView разрешаем только свой документ.
        public override bool ShouldOverrideUrlLoading(WebView view, IWebResourceRequest request)
        {
            return !string.Equals(request?.Url?.ToString(), MainActivity.VirtualHost + "/index.html", StringComparison.Ordinal);
        }

        public override WebResourceResponse ShouldInterceptRequest(WebView view, IWebResourceRequest request)
        {
            try
            {
                string url = request?.Url?.ToString() ?? "";

                if (!url.StartsWith(MainActivity.VirtualHost + "/", StringComparison.OrdinalIgnoreCase))
                {
                    // Не наш адрес — отдаём платформе. Сюда попадают запросы
                    // к локальному серверу музыки (127.0.0.1) и к mail.ru.
                    return null;
                }

                string path = request.Url.Path ?? "/";

                // Запросы к локальному серверу музыки не перехватываем: они
                // идут на 127.0.0.1 и должны дойти до HttpListener.
                if (path.StartsWith("/media/", StringComparison.OrdinalIgnoreCase))
                    return null;

                string assetPath = "web" + (path == "/" ? "/index.html" : path);

                // Защита от выхода за пределы Assets: путь приходит из
                // WebView, но проверять всё равно обязательно.
                if (assetPath.Contains(".."))
                {
                    Log.Warn(Tag, "asset: отказ по пути " + assetPath);
                    return NotFound();
                }

                Stream stream;

                try
                {
                    stream = _activity.Assets.Open(assetPath);
                }
                catch (Exception ex)
                {
                    // Самая частая причина чёрного экрана: файла нет в APK
                    // под этим именем. Без этой строки в логе — тишина.
                    Log.Error(Tag, "asset не найден: " + assetPath + " (" + ex.Message + ")");
                    return NotFound();
                }

                string mime = Mime(path);

                Log.Debug(Tag, "asset: " + assetPath + " -> " + mime);

                return new WebResourceResponse(
                    mime,
                    "utf-8",
                    200,
                    "OK",
                    new System.Collections.Generic.Dictionary<string, string>
                    {
                        { "Cache-Control", "no-store" },
                        { "Content-Security-Policy", "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: https:; media-src http://127.0.0.1:*; frame-src 'none'; object-src 'none'; base-uri 'none'" }
                    },
                    stream);
            }
            catch (Exception ex)
            {
                Log.Error(Tag, "intercept: " + ex.Message);
                return NotFound();
            }
        }

        private static WebResourceResponse NotFound()
        {
            return new WebResourceResponse("text/plain", "utf-8", 404, "Not Found",
                new System.Collections.Generic.Dictionary<string, string>(), null);
        }

        private static string Mime(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();

            switch (ext)
            {
                case ".html": return "text/html";
                case ".css": return "text/css";
                case ".js": return "text/javascript";
                case ".json": return "application/json";
                case ".svg": return "image/svg+xml";
                case ".png": return "image/png";
                default: return "application/octet-stream";
            }
        }
    }
}
