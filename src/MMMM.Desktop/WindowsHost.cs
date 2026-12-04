using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MMMM.Core.Abstractions;
using MMMM.Core.Models;
using MMMM.Core.Storage;

namespace MMMM.Desktop
{
    /// <summary>
    /// Реализация платформенных действий для Windows.
    ///
    /// Ядро просит «открой ссылку» — здесь это Process.Start с проверкой
    /// схемы. Проверка двойная (в ядре и тут): открытие URL — это то место,
    /// где ошибка в проверке превращается в запуск произвольной программы.
    /// </summary>
    public sealed class WindowsHost : IPlatformHost, IDisposable
    {
        private readonly HttpClient _probe =
            new HttpClient { Timeout = TimeSpan.FromSeconds(4) };

        private bool _disposed;

        public string Platform
        {
            get { return "windows"; }
        }

        /// <summary>
        /// Освободить HttpClient. Живёт весь сеанс приложения, поэтому
        /// вызывается один раз при выходе — но CA1001 требует, чтобы тип,
        /// владеющий IDisposable-полем, сам был IDisposable.
        /// </summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _probe.Dispose();
        }

        public Task OpenUrlAsync(string url, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(url))
                throw new ArgumentException("Пустой URL", nameof(url));

            if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                && !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Разрешены только ссылки http/https");
            }

            // UseShellExecute обязателен: иначе Process.Start попытается
            // выполнить строку как файл и упадёт с Win32Exception.
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });

            return Task.CompletedTask;
        }

        public Task<string> PickFolderAsync(CancellationToken ct)
        {
            // FolderBrowserDialog обязан создаваться в STA-потоке, а вызов
            // приходит из потока моста. Поэтому — через Invoke на UI-поток.
            string result = "";

            Action show = () =>
            {
                using (var dialog = new FolderBrowserDialog())
                {
                    dialog.Description = "Куда складывать скачанную музыку";
                    dialog.UseDescriptionForTitle = true;
                    dialog.ShowNewFolderButton = true;

                    if (dialog.ShowDialog() == DialogResult.OK)
                        result = dialog.SelectedPath ?? "";
                }
            };

            RunOnUi(show);

            return Task.FromResult(result);
        }

        public Task RevealFolderAsync(string path, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(path)) return Task.CompletedTask;

            // Каталога может не быть — это нормально при первом запуске.
            // Создаём, иначе explorer откроет «Мои документы» и человек
            // решит, что кнопка не работает.
            try
            {
                Directory.CreateDirectory(path);
            }
            catch (Exception ex)
            {
                Log.Warn("HOST", "не удалось создать каталог " + path + ": " + ex.Message);
                return Task.CompletedTask;
            }

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "\"" + path + "\"",
                UseShellExecute = true
            });

            return Task.CompletedTask;
        }

        /// <summary>
        /// На Windows ничего не нужно: окно не выгружается, звук идёт из
        /// WebView2 и живёт, пока жив процесс. Системный плеер тут не нужен —
        /// управление есть в самом окне.
        /// </summary>
        public Task SetPlayingAsync(PlaybackInfo info, CancellationToken ct)
        {
            return Task.CompletedTask;
        }

        /// <summary>
        /// Проверка сети дешёвым запросом к самому mail.ru.
        ///
        /// Почему не NetworkInterface.GetIsNetworkAvailable: он отвечает
        /// «да» и при подключённом Wi-Fi без интернета, и при пленённом
        /// портале. А нам важно знать, дойдём ли мы до конкретного хоста.
        /// </summary>
        public bool IsOnline()
        {
            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
                {
                    using (var req = new HttpRequestMessage(HttpMethod.Get, "https://my.mail.ru/music"))
                    {
                        using (HttpResponseMessage resp = _probe.SendAsync(req, cts.Token).GetAwaiter().GetResult())
                        {
                            return resp.IsSuccessStatusCode || (int)resp.StatusCode < 500;
                        }
                    }
                }
            }
            catch
            {
                return false;
            }
        }

        private static void RunOnUi(Action action)
        {
            Form target = Form.ActiveForm;

            if (target != null && target.InvokeRequired)
                target.Invoke(action);
            else
                action();
        }
    }
}