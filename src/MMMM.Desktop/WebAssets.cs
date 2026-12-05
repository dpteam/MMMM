using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace MMMM.Desktop
{
    /// <summary>
    /// Доступ к UI, вшитому в exe.
    ///
    /// Почему ресурсы, а не папка рядом: приложение должно работать из
    /// одного файла и не терять вёрстку, если кто-то скопировал только exe.
    /// При этом отдаём их не через NavigateToString, а через виртуальный
    /// хост https://mmmm.local/ — иначе ломаются относительные пути,
    /// fetch() и загрузка JSON-переводов, и UI остаётся без данных.
    /// </summary>
    public static class WebAssets
    {
        /// <summary>
        /// Виртуальный origin. Не http://localhost: и не file:// — у file://
        /// в WebView2 нет нормальных правил для fetch и module-скриптов.
        /// </summary>
        public const string Host = "mmmm.local";

        public const string RootUrl = "https://mmmm.local/index.html";

        private static readonly Dictionary<string, string> Map =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "/", "MMMM.Web.index.html" },
                { "/index.html", "MMMM.Web.index.html" },
                { "/css/app.css", "MMMM.Web.css.app.css" },
                { "/css/theme.css", "MMMM.Web.css.theme.css" },
                { "/js/bridge.js", "MMMM.Web.js.bridge.js" },
                { "/js/api.js", "MMMM.Web.js.api.js" },
                { "/js/state.js", "MMMM.Web.js.state.js" },
                { "/js/player.js", "MMMM.Web.js.player.js" },
                { "/js/equalizer.js", "MMMM.Web.js.equalizer.js" },
                { "/js/ui.js", "MMMM.Web.js.ui.js" },
                { "/js/app.js", "MMMM.Web.js.app.js" },
                { "/i18n/ru.json", "MMMM.Web.i18n.ru.json" },
                { "/i18n/en.json", "MMMM.Web.i18n.en.json" }
            };

        /// <summary>
        /// Прочитать ресурс по пути запроса. null — такого файла нет.
        /// </summary>
        public static Tuple<byte[], string> Read(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;

            // Отрезаем query и hash: WebView2 присылает полный URI.
            // Два отдельных IndexOf, а не IndexOfAny: анализатор требует
            // для массива-аргумента статическое поле или SearchValues, а
            // ради двух символов заводить их — лишний код.
            int cut = path.IndexOf('?');
            int hash = path.IndexOf('#');

            if (cut < 0 || (hash >= 0 && hash < cut)) cut = hash;
            if (cut >= 0) path = path.Substring(0, cut);

            string resourceName;
            if (!Map.TryGetValue(path, out resourceName)) return null;

            Assembly asm = typeof(WebAssets).Assembly;

            using (Stream stream = asm.GetManifestResourceStream(resourceName))
            {
                if (stream == null)
                {
                    // Имя в csproj и имя здесь обязаны совпадать. Если не
                    // совпали — увидим это сразу, а не «пустое окно».
                    throw new InvalidOperationException("Ресурс не найден: " + resourceName);
                }

                using (var ms = new MemoryStream())
                {
                    stream.CopyTo(ms);
                    return Tuple.Create(ms.ToArray(), ContentType(path));
                }
            }
        }

        private static string ContentType(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();

            switch (ext)
            {
                case ".html": return "text/html; charset=utf-8";
                case ".css": return "text/css; charset=utf-8";
                case ".js": return "text/javascript; charset=utf-8";
                case ".json": return "application/json; charset=utf-8";
                case ".svg": return "image/svg+xml";
                case ".png": return "image/png";
                case ".ico": return "image/x-icon";
                default: return "application/octet-stream";
            }
        }
    }
}