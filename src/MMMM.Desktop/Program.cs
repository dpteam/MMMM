using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MMMM.Core;
using MMMM.Core.Storage;

namespace MMMM.Desktop
{
    /// <summary>
    /// Точка входа Windows-версии.
    ///
    /// Один экземпляр: у приложения одна библиотека и один кэш, и два окна,
    /// пишущих в одни файлы, — это гарантированные потери данных. Второй
    /// запуск не открывает новое окно, а поднимает первое.
    /// </summary>
    internal static class Program
    {
        private const string MutexName = @"Local\MMMM-Desktop-SingleInstance";

        [STAThread]
        private static int Main(string[] args)
        {
            // x64 обязателен: WebView2Loader и часть зависимостей не имеют
            // 32-битного варианта в этом сценарии. Внятный отказ лучше, чем
            // DllNotFoundException на первом же окне.
            if (!Environment.Is64BitProcess)
            {
                MessageBox.Show(
                    "MMMM требует 64-битную версию Windows.",
                    "MMMM", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 2;
            }

            if (args != null && args.Length > 0 && args[0] == "--selftest")
            {
                // Консоль Windows по умолчанию печатает OEM-кодировкой, и
                // кириллица в отчёте превращается в мусор — ровно в тот
                // момент, когда человеку нужен читаемый результат.
                try
                {
                    Console.OutputEncoding = System.Text.Encoding.UTF8;
                }
                catch (Exception)
                {
                    // Перенаправленный вывод без консоли — не повод падать.
                }

                // --selftest          локальные проверки (работает в CI без сети)
                // --selftest --online плюс настоящие запросы к mail.ru
                bool online = Array.IndexOf(args, "--online") >= 0;
                return SelfTest.Run(online);
            }

            bool smoke = args != null && Array.IndexOf(args, "--smoke") >= 0;
            string smokeRoot = smoke ? Directory.CreateTempSubdirectory("mmmm-smoke-").FullName : null;
            if (smoke) Environment.SetEnvironmentVariable("MMMM_DATA_DIR", smokeRoot);

            using (var mutex = new Mutex(true, smoke ? null : MutexName, out bool isFirst))
            {
                if (!isFirst)
                {
                    ActivateExisting();
                    return 0;
                }

                Log.Info("APP", "старт " + Environment.OSVersion.VersionString);

                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                if (smoke)
                {
                    try
                    {
                        Console.OutputEncoding = System.Text.Encoding.UTF8;
                    }
                    catch (Exception)
                    {
                        // Нет консоли — не повод падать.
                    }
                }

                var host = new WindowsHost();
                AppServices services;

                try
                {
                    services = new AppServices(host);
                }
                catch (Exception ex)
                {
                    Log.Error("APP", "инициализация: " + ex.Message);

                    if (smoke)
                    {
                        Console.WriteLine("smoke: инициализация не удалась: " + ex.Message);
                        return 1;
                    }

                    MessageBox.Show(
                        "Не удалось запустить MMMM:\r\n\r\n" + ex.Message,
                        "MMMM", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }

                try
                {
                    services.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    // Сервер не поднялся — музыка не заиграет. Это фатально,
                    // но показать окно всё равно нужно: человек должен
                    // увидеть причину, а не мигающий курсор.
                    Log.Error("APP", "сервер медиа: " + ex.Message);
                }

                var form = new MainForm(services);
                form.SmokeMode = smoke;

                // Окно нужно платформенным диалогам (выбор папки): до этого
                // момента UI-потока ещё нет, и Form.ActiveForm мог оказаться
                // null — диалог уходил в фоновый поток.
                host.AttachOwner(form);

                try { Application.Run(form); }
                finally
                {
                    // Дожидаемся остановки после выхода из цикла сообщений окна.
                    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    try { services.StopAsync(stop.Token).WaitAsync(stop.Token).GetAwaiter().GetResult(); }
                    catch (OperationCanceledException) { Log.Warn("APP", "Таймаут остановки"); }
                }

                Log.Info("APP", "остановлен");
                if (smoke)
                {
                    Log.Close();
                    try { Directory.Delete(smokeRoot, true); }
                    catch (IOException) { /* WebView2 ещё закрывает профиль. */ }
                    catch (UnauthorizedAccessException) { }
                }

                return smoke ? form.SmokeExitCode : 0;
            }
        }

        /// <summary>
        /// Поднять окно уже запущенного экземпляра.
        ///
        /// Показывает первое окно процесса с нашим exe. Без этого второй
        /// запуск выглядит как «программа не открылась».
        ///
        /// Важно: Process.MainWindowHandle возвращает НОЛЬ для скрытых окон.
        /// А мы прячем окно в трей при сворачивании — то есть именно в самом
        /// частом случае второй запуск молча ничего не делал. Поэтому ищем
        /// окно перебором по PID, без проверки видимости.
        /// </summary>
        private static void ActivateExisting()
        {
            try
            {
                using var current = Process.GetCurrentProcess();

                var processes = Process.GetProcessesByName(current.ProcessName);
                try
                {
                    foreach (Process p in processes)
                    {
                        if (p.Id == current.Id || p.SessionId != current.SessionId) continue;
                        IntPtr handle = FindWindowForProcess(p.Id);
                        if (handle == IntPtr.Zero) continue;
                        // Видимость восстанавливает владелец формы, в том числе флаг Visible в WinForms.
                        AllowSetForegroundWindow(p.Id);
                        PostMessage(handle, MainForm.RestoreMessage, IntPtr.Zero, IntPtr.Zero);
                        return;
                    }
                }
                finally
                {
                    foreach (var process in processes) process.Dispose();
                }
            }
            catch (Exception ex)
            {
                Log.Warn("APP", "не удалось активировать окно: " + ex.Message);
            }
        }

        /// <summary>
        /// Найти главное окно процесса, включая скрытое.
        ///
        /// EnumWindows перебирает все окна верхнего уровня; отбираем те, что
        /// принадлежат нужному процессу и являются окнами приложения
        /// (не путать с фоновыми окнами WebView2 и скрытыми служебными).
        /// </summary>
        private static IntPtr FindWindowForProcess(int processId)
        {
            IntPtr found = IntPtr.Zero;

            EnumWindows((hWnd, lParam) =>
            {
                GetWindowThreadProcessId(hWnd, out int pid);
                if (pid != processId) return true;

                // У вспомогательных окон WinForms тоже бывают заголовки.
                var title = new System.Text.StringBuilder(128);
                GetWindowText(hWnd, title, title.Capacity);
                if (title.ToString() != MainForm.WindowTitle) return true;

                found = hWnd;
                return false;
            }, IntPtr.Zero);

            return found;
        }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int processId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int length);

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int processId);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, int message, IntPtr wParam, IntPtr lParam);
    }
}
