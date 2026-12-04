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

        public MainForm(AppServices services)
        {
            _services = services;

            Text = "MMMM — My Mir Mail Music";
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
        }

        private async void OnLoadAsync(object sender, EventArgs e)
        {
            try
            {
                await InitWebViewAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                Log.Error("APP", "не удалось запустить WebView2: " + ex.Message);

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

            // Без этого нельзя отдать локальный UI по https://mmmm.local/.
            core.SetVirtualHostNameToFolderMapping(
                WebAssets.Host, AppPaths.Root, CoreWebView2HostResourceAccessKind.Deny);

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

            core.Navigate(WebAssets.RootUrl);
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
                               + "Content-Security-Policy: default-src 'self' 'unsafe-inline' data: blob: http://127.0.0.1:*; "
                               + "media-src http://127.0.0.1:* https://moosic.my.mail.ru; "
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
            // Останавливаем сервер и качалку синхронно, но с ограничением:
            // человек закрыл окно — приложение обязано закрыться, а не
            // ждать, пока догрузится трек.
            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
                {
                    _services.StopAsync(cts.Token).GetAwaiter().GetResult();
                }
            }
            catch (Exception ex)
            {
                Log.Warn("APP", "остановка: " + ex.Message);
            }

            Log.Info("APP", "выход");
        }
    }
}