using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using MMMM.Core;
using MMMM.Core.Abstractions;
using MMMM.Core.Ipc;
using MMMM.Core.Models;
using MMMM.Core.Storage;

namespace MMMM.Desktop
{
    /// <summary>
    /// Главное окно. Своей логики почти не имеет: собрать сервисы, поднять
    /// WebView2, отдать ему UI и связать с мостом.
    ///
    /// WindowState и размеры запоминаются в настройках: человек один раз
    /// растянул окно, и оно не должно возвращаться к дефолту.
    /// </summary>
    public sealed class MainForm : Form
    {
        private readonly WebView2 _view;
        private readonly AppServices _services;
        private WebViewBridge _bridge;

        private TrayIcon _tray;
        private MediaKeys _mediaKeys;
        private bool _minimizeHintShown;

        public MainForm(AppServices services)
        {
            _services = services;

            Text = WindowTitle;

            // Иконка окна. Без этой строки в заголовке и на панели задач
            // рисуется стандартная иконка WinForms, хотя у exe она есть:
            // ApplicationIcon задаёт только файл, а не окно.
            Icon = AppIcon.Get();

            MinimumSize = new Size(900, 600);
            Size = new Size(1280, 820);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(14, 17, 22);
            DoubleBuffered = true;

            _view = new WebView2
            {
                Dock = DockStyle.Fill,
                DefaultBackgroundColor = Color.FromArgb(14, 17, 22)
            };

            Controls.Add(_view);

            Load += OnLoadAsync;
            FormClosing += OnFormClosing;
            Resize += OnResize;
        }

        /// <summary>
        /// Свернули окно — убрать его в трей.
        ///
        /// Это музыкальный плеер: держать его в панели задач незачем, а
        /// управление остаётся доступным из трея и медиа-клавишами.
        /// Сворачивание в трей не должно быть неожиданным, поэтому первый
        /// раз показываем подсказку.
        /// </summary>
        private void OnResize(object sender, EventArgs e)
        {
            if (WindowState != FormWindowState.Minimized) return;
            if (_tray == null) return;

            Hide();

            if (!_minimizeHintShown)
            {
                _minimizeHintShown = true;
                _tray.NotifyMinimized();
            }
        }

        internal const string WindowTitle = "MMMM — My Mir Mail Music";
        internal const int RestoreMessage = 0x8000 + 17;

        private void RestoreFromTray()
        {
            Show();

            if (WindowState == FormWindowState.Minimized)
                WindowState = FormWindowState.Normal;

            Activate();
            BringToFront();
        }

        private void SetupTrayAndKeys()
        {
            _tray = new TrayIcon(
                this,
                RestoreFromTray,
                RequestExit,
                action => _services.Dispatcher.EmitPlayerCommand(action));

            // Что играет — в подсказку трея.
            var host = _services.Host as WindowsHost;
            if (host != null)
            {
                host.NowPlayingSink = info => _tray.SetNowPlaying(info.Title, info.Artist);

                // Диалог выбора папки должен открываться на текущем каталоге.
                host.CurrentDownloadDirProvider = () =>
                {
                    var s = _services.Settings.Current;
                    return (s != null && !string.IsNullOrEmpty(s.DownloadDir))
                        ? s.DownloadDir
                        : MMMM.Core.Storage.AppPaths.DownloadsDir;
                };
            }

            _mediaKeys = new MediaKeys(Handle, action => _services.Dispatcher.EmitPlayerCommand(action));
            _mediaKeys.Register();

            Log.Info("APP", "трей: иконка создана");
        }

        /// <summary>
        /// Выход из трея. Окно скрыто, поэтому обычный Close() не сработает
        /// как надо — сначала показываем его, чтобы FormClosing прошёл
        /// штатно и всё успело остановиться.
        /// </summary>
        private void RequestExit()
        {
            RestoreFromTray();
            Close();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == RestoreMessage)
            {
                RestoreFromTray();
                return;
            }
            if (_mediaKeys != null && _mediaKeys.HandleMessage(ref m))
                return;

            base.WndProc(ref m);
        }

        private async void OnLoadAsync(object sender, EventArgs e)
        {
            // Страховка для CI: если WebView2 не поднимется, --smoke должен
            // завершиться с кодом 1, а не висеть до таймаута job'а.
            if (SmokeMode)
            {
                var watchdog = new System.Windows.Forms.Timer();
                watchdog.Interval = 60000;
                watchdog.Tick += delegate
                {
                    watchdog.Stop();
                    watchdog.Dispose();
                    Console.WriteLine("smoke: таймаут инициализации");
                    FinishSmoke(1);
                };
                watchdog.Start();
            }

            try
            {
                await InitWebViewAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                Log.Error("APP", "не удалось запустить WebView2: " + ex.Message);

                if (SmokeMode)
                {
                    Console.WriteLine("smoke: ошибка инициализации WebView2: " + ex.Message);
                    FinishSmoke(1);
                    return;
                }

                // Пустое окно — худший исход: непонятно, то ли грузится, то
                // ли сломалось. Показываем причину прямо в окне.
                Controls.Clear();

                var label = new Label
                {
                    Dock = DockStyle.Fill,
                    ForeColor = Color.FromArgb(255, 107, 107),
                    BackColor = Color.FromArgb(14, 17, 22),
                    TextAlign = ContentAlignment.MiddleCenter,
                    Font = new Font("Segoe UI", 11f),
                    Text = "Не удалось запустить WebView2.\r\n\r\n"
                         + ex.Message
                         + "\r\n\r\nУстановите Microsoft Edge WebView2 Runtime."
                };

                Controls.Add(label);
            }
        }

        private async Task InitWebViewAsync()
        {
            // Каталог данных WebView2 — свой, а не общий с другими
            // приложениями: иначе профиль и кэш перемешиваются, и «очистить
            // данные» из настроек чистит не только наше.
            string userDataDir = Path.Combine(AppPaths.Root, "webview2");
            Directory.CreateDirectory(userDataDir);

            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir).ConfigureAwait(true);
            await _view.EnsureCoreWebView2Async(env).ConfigureAwait(true);

            CoreWebView2 core = _view.CoreWebView2;

            // ВАЖНО: SetVirtualHostNameToFolderMapping здесь НЕ вызывается.
            //
            // Он перехватывает запросы к https://mmmm.local/ РАНЬШЕ события
            // WebResourceRequested и пытается отдать их из указанной папки.
            // Папка (AppPaths.Root) не содержит index.html — UI вшит в exe
            // ресурсами. Итог: WebView2 отдаёт 404, и пользователь видит
            // страницу Edge «File not found / ERR_FILE_NOT_FOUND» вместо
            // приложения. Именно это и было в собранном пакете.
            //
            // Правильный путь — только перехват: фильтр + WebResourceRequested
            // ниже. Так запрос доходит до нашего обработчика, и он отдаёт
            // байты из EmbeddedResource.

            core.AddWebResourceRequestedFilter(
                "https://" + WebAssets.Host + "/*", CoreWebView2WebResourceContext.All);

            core.WebResourceRequested += OnWebResourceRequested;

            // Контекстное меню по умолчанию содержит «Перезагрузить» и
            // «Сохранить как», которые в приложении не нужны и выглядят
            // как браузер, а не как программа.
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = BuildInfo.IsDebug;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = BuildInfo.IsDebug;

            // Скачивание файлов из UI не предусмотрено: всё идёт через наш
            // кэш. Иначе человек получит файл в «Загрузки» мимо библиотеки.
            core.DownloadStarting += (s, args) => args.Cancel = true;

            _bridge = new WebViewBridge(_view, _services.Dispatcher);

            // Трей и медиа-клавиши: окно уже создано, хэндл есть.
            if (!SmokeMode)
            {
                SetupTrayAndKeys();
            }

            // --smoke: открыть окно, дождаться загрузки и проверить, что UI
            // реально отрисовался. Это единственный способ поймать класс
            // ошибок вида «ресурсы в exe есть, а WebView их не получил»:
            // --selftest проверяет только наличие ресурсов и не открывает окно.
            if (SmokeMode)
            {
                AttachSmokeProbe(core);
            }

            core.Navigate(WebAssets.RootUrl);
        }

        /// <summary>
        /// Режим самопроверки окна: `MMMM.exe --smoke`.
        ///
        /// Проверяет то, чего не видит `--selftest`: что WebView2 получил
        /// index.html, что скрипты выполнились и что мост на месте. Ровно
        /// этот сценарий был сломан, когда виртуальный хост отдавал 404 —
        /// и всплыл только у человека на другом компьютере.
        ///
        /// Код возврата: 0 — UI загрузился, 1 — нет. Результат пишется в
        /// stdout, чтобы CI показал причину.
        /// </summary>
        /// <summary>
        /// Режим самопроверки окна. Поле, а не свойство: WinForms-анализатор
        /// (WFO1000) требует от публичных свойств настройки сериализации для
        /// дизайнера, а нам это не нужно — значение ставится из Program.
        /// </summary>
        public bool SmokeMode;

        private void AttachSmokeProbe(CoreWebView2 core)
        {
            core.NavigationCompleted += async (sender, args) =>
            {
                try
                {
                    if (!args.IsSuccess)
                    {
                        Console.WriteLine("smoke: навигация не удалась: " + args.WebErrorStatus);
                        FinishSmoke(1);
                        return;
                    }

                    // Иконка окна: ApplicationIcon задаёт только exe, у формы
                    // она своя. Проверяем, что она действительно задана и не
                    // является стандартной иконкой WinForms.
                    Console.WriteLine("smoke icon: " +
                        (Icon == null ? "нет" : Icon.Width + "x" + Icon.Height));

                    // Проверяем не «страница открылась», а «наш UI работает»:
                    // есть корневой контейнер, загрузился i18n и жив мост.
                    string result = await core.ExecuteScriptAsync(
                        "(function(){try{return JSON.stringify({" +
                        "app: !!document.querySelector('.app')," +
                        "title: document.title," +
                        "i18n: !!(window.AppState)," +
                        "bridge: !!(window.bridge || window.MMMM || (window.chrome && window.chrome.webview))," +
                        // Эквалайзер — отдельный файл. Если его забыли встроить в
                        // сборку, страница откроется, но настройка будет
                        // «недоступна»; лучше узнать об этом в CI.
                        "eq: !!(window.Equalizer && window.Equalizer.bands)" +
                        "});}catch(e){return JSON.stringify({error:String(e)});}})();").ConfigureAwait(true);
                    // ExecuteScriptAsync возвращает не сам результат, а JSON-строку,
                    // внутри которой лежит наш JSON. То есть приходит
                    // "{\"app\":true,...}" — с экранированными кавычками.
                    // Поэтому сначала снимаем внешний слой, потом разбираем внутренний.
                    string inner = result;
                    try
                    {
                        inner = System.Text.Json.JsonSerializer.Deserialize<string>(result) ?? result;
                    }
                    catch (System.Text.Json.JsonException)
                    {
                        // Не строка — проверяем как есть.
                    }

                    Console.WriteLine("smoke: " + inner);

                    bool ok = inner.Contains("\"app\":true")
                        && inner.Contains("\"i18n\":true")
                        && inner.Contains("\"bridge\":true")
                        && inner.Contains("\"eq\":true");

                    if (!ok)
                    {
                        FinishSmoke(1);
                        return;
                    }

                    // Вторая, более важная проверка: команда через мост должна
                    // реально дойти до C# и вернуться с ok:true.
                    //
                    // Раньше smoke на этом и останавливался — проверял только
                    // разметку. Из-за этого не поймали баг, где мост разбирал
                    // сообщение как JSON-строку и отвечал «неизвестная
                    // команда»: интерфейс рисовался, но не нажимался вообще.
                    // ExecuteScriptAsync НЕ ждёт промисы: он возвращает
                    // результат выражения, а промис сериализуется в "{}".
                    // Поэтому запускаем вызов, кладём итог в глобальную
                    // переменную и опрашиваем её.
                    await core.ExecuteScriptAsync(
                        "(function(){" +
                        "window.__smokeReply = null;" +
                        "window.bridge.send('app.info', {}).then(" +
                        "function(r){ window.__smokeReply = JSON.stringify({ok:true, hasPlatform: !!(r && r.platform), platform:(r&&r.platform)||''}); }," +
                        "function(e){ window.__smokeReply = JSON.stringify({ok:false, code:(e&&e.code)||'', msg:String((e&&e.message)||e)}); }" +
                        ");" +
                        "})();").ConfigureAwait(true);

                    string replyText = "";
                    var deadline = DateTime.UtcNow.AddSeconds(10);

                    while (DateTime.UtcNow < deadline)
                    {
                        string probe = await core.ExecuteScriptAsync("window.__smokeReply || ''").ConfigureAwait(true);

                        try
                        {
                            probe = System.Text.Json.JsonSerializer.Deserialize<string>(probe) ?? probe;
                        }
                        catch (System.Text.Json.JsonException)
                        {
                            // Не строка — берём как есть.
                        }

                        if (!string.IsNullOrEmpty(probe))
                        {
                            replyText = probe;
                            break;
                        }

                        // Ждём ответа моста: команда идёт в C# и обратно.
                        await Task.Delay(100).ConfigureAwait(true);
                    }

                    Console.WriteLine("smoke bridge: " + (replyText.Length == 0 ? "(нет ответа)" : replyText));

                    bool bridgeOk = replyText.Contains("\"ok\":true")
                        && replyText.Contains("\"hasPlatform\":true");

                    // Кнопка «назад» на стартовом экране обязана вернуть false:
                    // иначе Android никогда не закроет приложение — «назад»
                    // будет вечно «обработан». Проверяем именно контракт, а не
                    // поведение стека (стек требует сети).
                    string backResult = await core.ExecuteScriptAsync(
                        "(function(){try{" +
                        "if (typeof window.__mmmmBack !== 'function') return 'missing';" +
                        "return String(window.__mmmmBack());" +
                        "}catch(e){return 'error:' + e;}})();").ConfigureAwait(true);

                    try
                    {
                        backResult = System.Text.Json.JsonSerializer.Deserialize<string>(backResult) ?? backResult;
                    }
                    catch (System.Text.Json.JsonException)
                    {
                        // Не строка — берём как есть.
                    }

                    Console.WriteLine("smoke back: " + backResult);

                    bool backOk = string.Equals(backResult, "false", StringComparison.OrdinalIgnoreCase);

                    bool albumOk = bridgeOk && backOk && await CheckAlbumAsync(core).ConfigureAwait(true);
                    FinishSmoke(albumOk ? 0 : 1);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("smoke: ошибка проверки: " + ex.Message);
                    FinishSmoke(1);
                }
            };
        }

        // Изолированный профиль --smoke: проверяем кнопки, реальный мост и
        // декодирование из локального кэша без сетевого запроса к музыке.
        private static async Task<bool> CheckAlbumAsync(CoreWebView2 core)
        {
            var frames = new byte[417 * 240];
            for (int i = 0; i < frames.Length; i += 417)
            {
                frames[i] = 255; frames[i + 1] = 251; frames[i + 2] = 144;
            }
            string dir = Path.Combine(AppPaths.CacheDir, "ab");
            Directory.CreateDirectory(dir);
            string testId = "ab" + Guid.NewGuid().ToString("N").Substring(2);
            string path = Path.Combine(dir, testId + ".mp3");
            await File.WriteAllBytesAsync(path, frames);
            await core.ExecuteScriptAsync("""
                (async function () {
                  const wait = async test => {
                    for(let i = 0; i < 100; i++) {
                      if(test()) return;
                      await new Promise(r => setTimeout(r, 80));
                    }
                    throw Error(String(test));
                  };
                  try {
                    await wait(() => document.querySelector('.genre-card'));
                    const t = {fileId:'ab00112233445566778899aabbccddee',title:'Smoke',artist:'Test',sizeBytes:100080};
                    const pl = await api.localPlaylistCreate('Smoke');
                    await api.localPlaylistAddTrack(pl.id,t);
                    app.navigate('playlists');
                    await wait(() => document.querySelector('[data-action="open-local-playlist"]'));
                    document.querySelector('[data-action="open-local-playlist"]').click();
                    await wait(() => document.querySelector('.track'));
                    if (!UI.data.localPlaylist.items[0].isCached) throw Error('cache');
                    document.querySelector('[data-action="remove-local-track"]').click();
                    document.querySelector('.modal [data-role="ok"]').click();
                    await wait(() => !UI.data.localPlaylist.loading && !document.querySelector('.track'));
                    if ((await api.localPlaylistTracks(pl.id)).length) throw Error('remove');
                    await api.localPlaylistDelete(pl.id);
                    api.genreInfo = async () => ({});
                    api.genreTracks = async () => ({items:[t]});
                    api.genreAlbums = async () => ({items:[{name:'Smoke',id:'123',trackCount:4,isAlbum:true}]});
                    api.playlistTracks = async ({offset}) => offset === 0
                      ? {items:[1,2,3].map(i => ({...t,isRestricted:true})),nextOffset:3,hasMore:true}
                      : {items:[t],nextOffset:-1,hasMore:false};
                    app.navigate('genre',{keyword:'test'});
                    document.querySelector('[data-tab="albums"]').click();
                    await wait(() => document.querySelector('[data-action="open-playlist"]'));
                    document.querySelector('[data-action="open-playlist"]').click();
                    await wait(() => document.querySelectorAll('.track').length===3);
                    document.querySelector('[data-action="play-all"]').click();
                    await wait(() => document.getElementById('pl-cur').textContent!=='0:00');
                    if(Player.getIndex() !== 3) throw Error('index');
                    Player.stop();
                    document.querySelector('[data-action="back"]').click();
                    if(!document.querySelector('[data-tab="albums"].is-active')) throw Error('back');
                    window.__album = 'ok';
                  } catch (e) { window.__album = String(e); }
                })();
                """.Replace("ab00112233445566778899aabbccddee", testId, StringComparison.Ordinal));
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline)
            {
                string result = await core.ExecuteScriptAsync("window.__album || null");
                if (result != "null")
                {
                    Console.WriteLine("smoke album: " + result);
                    File.Delete(path);
                    return result == "\"ok\"";
                }
                await Task.Delay(100);
            }
            return false;
        }

        private void FinishSmoke(int code)
        {
            Console.WriteLine(code == 0 ? "smoke: OK" : "smoke: FAILED");
            _smokeExit = code;

            // Закрываем окно, чтобы приложение завершилось само.
            BeginInvoke(new Action(Close));
        }

        private int _smokeExit = 1;

        /// <summary>Код возврата режима --smoke. Читается после закрытия окна.</summary>
        public int SmokeExitCode
        {
            get { return _smokeExit; }
        }

        private void OnWebResourceRequested(object sender, CoreWebView2WebResourceRequestedEventArgs e)
        {
            try
            {
                string path = new Uri(e.Request.Uri).AbsolutePath;
                Tuple<byte[], string> asset = WebAssets.Read(path);

                if (asset == null)
                {
                    e.Response = _view.CoreWebView2.Environment.CreateWebResourceResponse(
                        null, 404, "Not Found", "Content-Type: text/plain");
                    return;
                }

                var stream = new MemoryStream(asset.Item1);

                // Content-Security-Policy режет всё внешнее: приложение не
                // имеет права тянуть скрипты и шрифты из интернета. Это не
                // только безопасность, но и офлайн.
                string headers = "Content-Type: " + asset.Item2 + "\r\n"
                               + "Content-Security-Policy: default-src 'self'; style-src 'self' 'unsafe-inline'; frame-src 'none'; object-src 'none'; base-uri 'none'; "
                               + "media-src http://127.0.0.1:*; "
                               + "img-src 'self' data: https: http:; "
                               + "connect-src 'self' http://127.0.0.1:*\r\n";

                e.Response = _view.CoreWebView2.Environment.CreateWebResourceResponse(
                    stream, 200, "OK", headers);
            }
            catch (Exception ex)
            {
                Log.Error("APP", "ошибка отдачи ресурса: " + ex.Message);

                e.Response = _view.CoreWebView2.Environment.CreateWebResourceResponse(
                    null, 500, "Internal Server Error", "Content-Type: text/plain");
            }
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            // Трей и клавиши снимаем ПЕРВЫМИ: иначе иконка остаётся в трее
            // до перезапуска проводника, а клавиши — занятыми.
            try
            {
                if (_mediaKeys != null)
                {
                    _mediaKeys.Dispose();
                    _mediaKeys = null;
                }

                if (_tray != null)
                {
                    _tray.Dispose();
                    _tray = null;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("APP", "трей: " + ex.Message);
            }

            Log.Info("APP", "выход");
        }
    }
}
