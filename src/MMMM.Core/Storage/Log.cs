using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace MMMM.Core.Storage
{
    /// <summary>
    /// Журнал приложения: файл + событие для панели логов в UI.
    ///
    /// Журнал не имеет права ронять приложение: любое исключение внутри
    /// (нет прав, диск отвалился, файл занят) проглатывается. Иначе запись
    /// одной строки диагностики убивает воспроизведение — и это ровно тот
    /// случай, когда лог нужен больше всего.
    /// </summary>
    public static class Log
    {
        /// <summary>Строка журнала для UI. Может быть без подписчиков — это норма.</summary>
        public static event Action<string> Line;

        private static readonly object Sync = new object();

        /// <summary>Одна кодировка на writer и на подсчёт байтов — без расхождения.</summary>
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        /// <summary>2 МБ: лог за неделю обычной работы, ротация не мешает читать хвост.</summary>
        private const long MaxFileBytes = 2L * 1024 * 1024;

        private static StreamWriter _writer;
        private static long _written;

        public static void Info(string category, string message)
        {
            Write("INF", category, message);
        }

        public static void Close()
        {
            lock (Sync) { CloseWriter(); }
        }

        public static void Warn(string category, string message)
        {
            Write("WRN", category, message);
        }

        public static void Error(string category, string message)
        {
            Write("ERR", category, message);
        }

        public static void Debug(string category, string message)
        {
            Write("DBG", category, message);
        }

        private static void Write(string level, string category, string message)
        {
            string line;
            try
            {
                line = Format(level, category, message);
            }
            catch (Exception)
            {
                return;
            }

            WriteToFile(line);
            Raise(line);
        }

        /// <summary>Формат: 2026-12-04 12:34:56.789 INF API сообщение.</summary>
        private static string Format(string level, string category, string message)
        {
            string cat = NormalizeCategory(category);
            string msg = NormalizeMessage(message);

            // Локальное время: пользователь сопоставляет лог с тем, что видел на часах.
            string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

            return stamp + " " + level + " " + cat + " " + msg;
        }

        private static string NormalizeCategory(string category)
        {
            if (string.IsNullOrEmpty(category)) return "GEN";

            string value = category.Trim();
            if (value.Length > 6) value = value.Substring(0, 6);
            return value.Length == 0 ? "GEN" : value;
        }

        private static string NormalizeMessage(string message)
        {
            if (string.IsNullOrEmpty(message)) return "";

            // Одна запись — одна строка: переносы ломают и tail-чтение, и разбор в UI.
            string value = message.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');
            return value.Trim();
        }

        private static void WriteToFile(string line)
        {
            lock (Sync)
            {
                try
                {
                    StreamWriter writer = EnsureWriter();
                    if (writer == null) return;

                    writer.WriteLine(line);

                    // Считаем БАЙТЫ, а не символы: кириллица в UTF-8 занимает
                    // два байта, и лимит 2 МБ по символам превратился бы в 4 МБ на диске.
                    _written += Utf8NoBom.GetByteCount(line) + Environment.NewLine.Length;
                    if (_written >= MaxFileBytes) Rotate();
                }
                catch (Exception)
                {
                    // Сломался файл — не страшно, событие Line уже уйдёт в UI.
                    CloseWriter();
                }
            }
        }

        private static void Raise(string line)
        {
            Action<string> handler = Line;
            if (handler == null) return;

            try
            {
                handler(line);
            }
            catch (Exception)
            {
                // Подписчик UI бросил исключение — это его проблема, не наша:
                // вызов идёт из фонового потока, и падать здесь нельзя.
            }
        }

        private static StreamWriter EnsureWriter()
        {
            if (_writer != null) return _writer;

            try
            {
                AppPaths.EnsureCreated();
                string path = Path.Combine(AppPaths.LogsDir, "mmmm.log");

                FileInfo info = new FileInfo(path);
                _written = info.Exists ? info.Length : 0;

                if (_written >= MaxFileBytes)
                {
                    RotateFiles(path);
                    _written = 0;
                }

                // AutoFlush: строка должна быть на диске к моменту падения.
                // Скорость не важна — журнал не в горячем пути воспроизведения.
                FileStream stream = new FileStream(
                    path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 4096, FileOptions.None);

                _writer = new StreamWriter(stream, Utf8NoBom);
                _writer.AutoFlush = true;
                return _writer;
            }
            catch (Exception)
            {
                _writer = null;
                return null;
            }
        }

        private static void Rotate()
        {
            string path;
            try
            {
                path = Path.Combine(AppPaths.LogsDir, "mmmm.log");
            }
            catch (Exception)
            {
                _written = 0;
                return;
            }

            CloseWriter();
            try
            {
                RotateFiles(path);
            }
            catch (Exception)
            {
                // Не удалось — начнём заново в том же файле, переполнение не критично.
            }
            _written = 0;
        }

        /// <summary>mmmm.log → mmmm.1.log. Старая копия удаляется: одна архивная версия это осознанный выбор.</summary>
        private static void RotateFiles(string path)
        {
            string dir = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir)) return;

            string backup = Path.Combine(dir, "mmmm.1.log");
            if (File.Exists(path)) File.Move(path, backup, true);
        }

        private static void CloseWriter()
        {
            if (_writer == null) return;
            try
            {
                _writer.Flush();
                _writer.Dispose();
            }
            catch (Exception)
            {
                // Закрытие сломанного writer'а — не событие.
            }
            finally
            {
                _writer = null;
            }
        }
    }
}
