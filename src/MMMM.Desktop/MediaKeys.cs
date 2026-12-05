using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MMMM.Desktop
{
    /// <summary>
    /// Глобальные медиа-клавиши Windows: Play/Pause, Next, Previous.
    ///
    /// Зачем: на Android кнопки есть в шторке, а на Windows без этого
    /// приходилось переключать трек, открывая окно. Клавиши на клавиатуре и
    /// на наушниках должны работать, как в любом другом плеере.
    ///
    /// Почему RegisterHotKey, а не System Media Transport Controls (SMTC):
    /// SMTC требует WinRT-проекции и работы с Windows.Media.Control, а это
    /// отдельная зависимость и отдельный класс ошибок. RegisterHotKey входит
    /// в user32, работает на Windows 7+ и покрывает то, что нужно: три
    /// клавиши. Плата — клавиша занимается глобально, пока приложение
    /// запущено, но именно этого от плеера и ждут.
    /// </summary>
    internal sealed class MediaKeys : IDisposable
    {
        private const int WmHotkey = 0x0312;

        private const int ModNoRepeat = 0x4000;

        private const int VkMediaNext = 0xB0;
        private const int VkMediaPrev = 0xB1;
        private const int VkMediaPlayPause = 0xB3;

        private const int IdPlayPause = 0x4D01;
        private const int IdNext = 0x4D02;
        private const int IdPrev = 0x4D03;

        private readonly IntPtr _window;
        private readonly Action<string> _command;

        private bool _playPause;
        private bool _next;
        private bool _prev;

        public MediaKeys(IntPtr window, Action<string> command)
        {
            _window = window;
            _command = command;
        }

        /// <summary>
        /// Зарегистрировать клавиши. Возвращает число занятых.
        ///
        /// Клавиша может быть уже занята другим плеером — это не ошибка:
        /// просто не наша. Поэтому каждая регистрируется отдельно, а провал
        /// пишется в журнал и не мешает остальным.
        /// </summary>
        public int Register()
        {
            _playPause = RegisterHotKey(_window, IdPlayPause, ModNoRepeat, VkMediaPlayPause);
            _next = RegisterHotKey(_window, IdNext, ModNoRepeat, VkMediaNext);
            _prev = RegisterHotKey(_window, IdPrev, ModNoRepeat, VkMediaPrev);

            int count = (_playPause ? 1 : 0) + (_next ? 1 : 0) + (_prev ? 1 : 0);

            if (count == 0)
            {
                // Не беда: всё то же самое есть в окне и в трее.
                Core.Storage.Log.Info("KEYS", "медиа-клавиши заняты другой программой");
            }
            else if (count < 3)
            {
                Core.Storage.Log.Warn("KEYS", "медиа-клавиши: занято " + (3 - count) + " из 3");
            }
            else
            {
                Core.Storage.Log.Info("KEYS", "медиа-клавиши перехвачены");
            }

            return count;
        }

        /// <summary>
        /// Обработать сообщение окна. Возвращает true, если это была наша
        /// клавиша — тогда WndProc не должен идти дальше.
        /// </summary>
        public bool HandleMessage(ref Message m)
        {
            if (m.Msg != WmHotkey) return false;

            string action = null;

            switch (m.WParam.ToInt32())
            {
                case IdPlayPause: action = "toggle"; break;
                case IdNext: action = "next"; break;
                case IdPrev: action = "prev"; break;
            }

            if (action == null) return false;

            Core.Storage.Log.Debug("KEYS", "нажата клавиша: " + action);

            try
            {
                _command(action);
            }
            catch (Exception ex)
            {
                Core.Storage.Log.Warn("KEYS", "команда " + action + ": " + ex.Message);
            }

            return true;
        }

        public void Dispose()
        {
            if (_playPause) UnregisterHotKey(_window, IdPlayPause);
            if (_next) UnregisterHotKey(_window, IdNext);
            if (_prev) UnregisterHotKey(_window, IdPrev);

            _playPause = _next = _prev = false;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, int fsModifiers, int vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    }
}