using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace MMMM.Desktop
{
    /// <summary>
    /// Иконка в системном трее: открыть окно, пауза/играть, выход.
    ///
    /// Зачем: это музыкальный плеер, его держат свёрнутым. Без трея
    /// свернуть окно — значит потерять управление: чтобы поставить паузу,
    /// надо найти окно в панели задач.
    ///
    /// Иконка берётся из exe, а если её там нет — рисуется запасная:
    /// приложение должно запускаться даже без сгенерированных иконок.
    /// </summary>
    internal sealed class TrayIcon : IDisposable
    {
        private readonly NotifyIcon _icon;
        private readonly Control _owner;
        private readonly Action _show;
        private readonly Action _exit;
        private readonly Action<string> _command;
        private readonly ContextMenuStrip _menu;
        private readonly Font _boldFont;

        private bool _disposed;

        public TrayIcon(Control owner, Action show, Action exit, Action<string> command)
        {
            _owner = owner;
            _show = show;
            _exit = exit;
            _command = command;

            _menu = new ContextMenuStrip();

            var open = new ToolStripMenuItem("Открыть MMMM");

            // Шрифт создаётся один раз и освобождается в Dispose: иначе
            // каждый запуск оставлял GDI-объект до финализации.
            _boldFont = new Font(open.Font, FontStyle.Bold);
            open.Font = _boldFont;

            open.Click += delegate { _show(); };

            var playPause = new ToolStripMenuItem("Пауза / Играть");
            playPause.Click += delegate { _command("toggle"); };

            var next = new ToolStripMenuItem("Следующий трек");
            next.Click += delegate { _command("next"); };

            var prev = new ToolStripMenuItem("Предыдущий трек");
            prev.Click += delegate { _command("prev"); };

            var quit = new ToolStripMenuItem("Выход");
            quit.Click += delegate { _exit(); };

            _menu.Items.Add(open);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(playPause);
            _menu.Items.Add(next);
            _menu.Items.Add(prev);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(quit);

            _icon = new NotifyIcon
            {
                Icon = AppIcon.Get(),
                Text = "MMMM — My Mir Mail Music",
                Visible = true,
                ContextMenuStrip = _menu
            };

            // Двойной клик — показать окно. Привычнее, чем искать пункт меню.
            _icon.DoubleClick += delegate { _show(); };
        }

        /// <summary>
        /// Обновить подсказку: в трее видно, что играет, не открывая окно.
        /// Обрезаем до 63 символов — это предел Windows для Text.
        /// </summary>
        public void SetNowPlaying(string title, string artist)
        {
            if (_disposed) return;

            // Маршалим на UI-поток.
            //
            // NotifyIcon — не Control: сам не маршалит и InvokeRequired не
            // имеет. Сюда приходят с потока моста (player.setPlaying), и
            // Shell_NotifyIcon вызывался с чужого потока — подсказка могла не
            // обновиться или вернуть ошибку, которую никто не видел.
            if (_owner != null && _owner.IsHandleCreated && _owner.InvokeRequired)
            {
                try
                {
                    _owner.BeginInvoke(new Action<string, string>(SetNowPlaying), title, artist);
                }
                catch (Exception)
                {
                    // Окно закрывается.
                }

                return;
            }

            string text = "MMMM";

            if (!string.IsNullOrEmpty(title))
            {
                text = string.IsNullOrEmpty(artist)
                    ? title
                    : artist + " — " + title;
            }

            if (text.Length > 63) text = text.Substring(0, 60) + "…";

            try
            {
                _icon.Text = text;
            }
            catch (Exception)
            {
                // Слишком длинная строка или иконка уже освобождена — не беда.
            }
        }

        /// <summary>
        /// Показать уведомление при сворачивании в трей — один раз за сеанс,
        /// чтобы человек понял, куда делось окно.
        /// </summary>
        public void NotifyMinimized()
        {
            if (_disposed || _icon == null) return;

            try
            {
                _icon.BalloonTipTitle = "MMMM свёрнут";
                _icon.BalloonTipText = "Приложение работает в трее. Двойной клик — открыть.";
                _icon.ShowBalloonTip(3000);
            }
            catch (Exception)
            {
                // Уведомления могут быть выключены в системе.
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try
            {
                // Visible = false обязателен: иначе иконка остаётся в трее
                // до перезапуска проводника.
                _icon.Visible = false;
                _icon.Dispose();
            }
            catch (Exception)
            {
                // Выходим — не до жиру.
            }

            // NotifyIcon.Dispose не освобождает меню и шрифт, которые мы
            // создали: это GDI-объекты, и без явного Dispose они копятся при
            // каждом запуске-выходе.
            try { _menu.Dispose(); } catch (Exception) { }
            try { _boldFont.Dispose(); } catch (Exception) { }

            // Иконку НЕ освобождаем: она общая на процесс (AppIcon кэширует).
        }
    }
}