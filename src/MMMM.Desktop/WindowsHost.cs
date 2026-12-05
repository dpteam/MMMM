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
            //
            // using: Process держит хэндл и реализует IDisposable. Без него
            // каждое «открыть ссылку» оставляло хэндл до финализации.
            using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            }))
            {
                // Объект нужен только для запуска.
            }

            return Task.CompletedTask;
        }

        public Task<string> PickFolderAsync(CancellationToken ct)
        {
            // FolderBrowserDialog обязан создаваться в STA-потоке, а вызов
            // приходит из потока моста (Task.Run). Поэтому — через Invoke
            // на UI-поток главного окна.
            //
            // Раньше здесь брался Form.ActiveForm, и это ломалось: если окно
            // не в фокусе (а после клика по кнопке в WebView оно вполне
            // может быть неактивно), ActiveForm == null, действие выполнялось
            // прямо в фоновом потоке, и диалог либо не показывался, либо
            // вёл себя непредсказуемо. Теперь ссылка на окно хранится.
            string result = "";

            Action show = () =>
            {
                using (var dialog = new FolderBrowserDialog())
                {
                    dialog.Description = "Куда складывать скачанную музыку";
                    dialog.UseDescriptionForTitle = true;
                    dialog.ShowNewFolderButton = true;
                    dialog.SelectedPath = CurrentDownloadDir();

                    if (dialog.ShowDialog(_owner) == DialogResult.OK)
                        result = dialog.SelectedPath ?? "";
                }
            };

            RunOnUi(show);

            if (result.Length == 0) return Task.FromResult("");

            // Проверяем, что туда действительно можно писать. Иначе человек
            // выберет папку, увидит «сохранено», а файлы молча уедут в
            // каталог по умолчанию.
            EnsureWritable(result);

            return Task.FromResult(result);
        }

        /// <summary>
        /// Окно, которому принадлежат диалоги. Ставится из Program после
        /// создания формы: до этого момента UI-потока ещё нет.
        /// </summary>
        public void AttachOwner(Form owner)
        {
            _owner = owner;
        }

        private Form _owner;

        /// <summary>
        /// Откуда взять текущий каталог скачивания. Ставится окном.
        ///
        /// Раньше путь собирался здесь вручную (%LOCALAPPDATA%\MMMM\downloads)
        /// и не учитывал ни выбор пользователя, ни portable-режим: диалог
        /// каждый раз открывался в каталоге, куда ничего не качается.
        /// </summary>
        public Func<string> CurrentDownloadDirProvider { get; set; }

        private string CurrentDownloadDir()
        {
            try
            {
                Func<string> provider = CurrentDownloadDirProvider;
                if (provider != null)
                {
                    string value = provider();
                    if (!string.IsNullOrEmpty(value)) return value;
                }

                return AppPaths.DownloadsDir;
            }
            catch (Exception)
            {
                return "";
            }
        }

        /// <summary>
        /// Проверить, что в каталог можно писать. Создаём и сразу удаляем
        /// пустой файл: права, отключённый диск и «только чтение» ловятся
        /// здесь, а не в момент, когда пользователь ждёт скачанный трек.
        /// </summary>
        private static void EnsureWritable(string path)
        {
            try
            {
                Directory.CreateDirectory(path);

                string probe = Path.Combine(path, ".mmmm-write-test");
                using (var fs = File.Create(probe, 1, FileOptions.DeleteOnClose))
                {
                    fs.WriteByte(0);
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "В выбранную папку нельзя записать: " + ex.Message, ex);
            }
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

            using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "\"" + path + "\"",
                UseShellExecute = true
            }))
            {
                // explorer.exe живёт сам, объект нужен только для запуска.
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// На Windows ничего не нужно для foreground-сервиса: окно не
        /// выгружается, звук идёт из WebView2 и живёт, пока жив процесс.
        ///
        /// Но информацию о треке забирает трей — чтобы в подсказке было
        /// видно, что играет, не открывая окно.
        /// </summary>
        public Task SetPlayingAsync(PlaybackInfo info, CancellationToken ct)
        {
            Action<PlaybackInfo> sink = NowPlayingSink;

            if (sink != null && info != null)
            {
                try
                {
                    sink(info);
                }
                catch (Exception ex)
                {
                    Log.Warn("HOST", "now playing: " + ex.Message);
                }
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// Куда сообщать, что играет. Ставится окном после создания трея.
        /// </summary>
        public Action<PlaybackInfo> NowPlayingSink { get; set; }

        /// <summary>
        /// Тема интерфейса. На Windows ничего делать не нужно: строку
        /// заголовка рисует система, а содержимое окна — наш WebView.
        /// </summary>
        public Task SetThemeAsync(string theme, CancellationToken ct)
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

        private void RunOnUi(Action action)
        {
            Form target = _owner;

            if (target == null || target.IsDisposed)
                throw new InvalidOperationException("Окно приложения недоступно");

            // Хэндл нужен для Invoke. К моменту вызова он уже создан —
            // человек нажал кнопку в интерфейсе, — но проверяем явно,
            // чтобы не получить InvalidOperationException из Invoke.
            if (!target.IsHandleCreated)
                target.CreateControl();

            if (target.InvokeRequired)
                target.Invoke(action);
            else
                action();
        }
    }
}