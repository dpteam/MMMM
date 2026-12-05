using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace MMMM.Desktop
{
    /// <summary>
    /// Иконка приложения в одном месте: окно, трей, заголовок.
    ///
    /// Почему это отдельный класс: &lt;ApplicationIcon&gt; в csproj задаёт иконку
    /// только у exe — в проводнике и на панели задач. У окна WinForms своя
    /// иконка (Form.Icon), и пока её не задать, в заголовке и на панели
    /// задач рисуется стандартная «формочка». Именно так и было: у файла
    /// иконка есть, у окна нет.
    ///
    /// Порядок поиска: файл рядом с exe → ресурс из exe → системная. Первый
    /// вариант нужен, потому что publish.cmd кладёт mmmm.ico рядом: у него
    /// есть все размеры, и на 125 %/150 % DPI он не мылится.
    /// </summary>
    internal static class AppIcon
    {
        private static readonly object Sync = new object();
        private static Icon _cached;
        private static bool _failed;

        /// <summary>
        /// Иконка приложения. Одна на процесс: Icon — GDI-объект, и создавать
        /// его на каждый вызов (окно, трей, уведомление) значит копить хэндлы.
        /// </summary>
        public static Icon Get()
        {
            Icon cached = _cached;
            if (cached != null) return cached;
            if (_failed) return SystemIcons.Application;

            lock (Sync)
            {
                if (_cached != null) return _cached;
                if (_failed) return SystemIcons.Application;

                try
                {
                    _cached = Load();
                    return _cached;
                }
                catch (Exception ex)
                {
                    _failed = true;
                    Core.Storage.Log.Warn("APP", "иконка не загружена: " + ex.Message);
                    return SystemIcons.Application;
                }
            }
        }

        private static Icon Load()
        {
            string beside = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "mmmm.ico");

            if (File.Exists(beside))
                return new Icon(beside);

            Icon fromExe = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (fromExe != null) return fromExe;

            return SystemIcons.Application;
        }
    }
}