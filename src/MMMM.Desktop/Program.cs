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
        private const string MutexName = @"Global\MMMM-Desktop-SingleInstance";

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

            using (var mutex = new Mutex(true, MutexName, out bool isFirst))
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

                bool smoke = args != null && Array.IndexOf(args, "--smoke") >= 0;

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

                Application.Run(form);

                Log.Info("APP", "остановлен");

                return smoke ? form.SmokeExitCode : 0;
            }
        }

        /// <summary>
        /// Поднять окно уже запущенного экземпляра.
        ///
        /// Показывает первое окно процесса с нашим exe. Без этого второй
        /// запуск выглядит как «программа не открылась».
        /// </summary>
        private static void ActivateExisting()
        {
            try
            {
                Process current = Process.GetCurrentProcess();

                foreach (Process p in Process.GetProcessesByName(current.ProcessName))
                {
                    if (p.Id == current.Id) continue;

                    IntPtr handle = p.MainWindowHandle;
                    if (handle == IntPtr.Zero) continue;

                    ShowWindow(handle, SwRestore);
                    SetForegroundWindow(handle);
                    return;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("APP", "не удалось активировать окно: " + ex.Message);
            }
        }

        private const int SwRestore = 9;

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);
    }
}