using System;
using System.IO;
using System.Text;

namespace MMMM.Core.Storage
{
    /// <summary>
    /// Приведение имён к безопасному виду. Одно правило сразу для Windows и
    /// Android: если чистить по «слабейшему» из двух, файл, созданный на
    /// десктопе, откроется на телефоне, и наоборот.
    ///
    /// Запрещённые символы берём объединением обоих списков: Windows не любит
    /// &lt; &gt; : " / \ | ? *, Android — / и \0. Плюс управляющие 0-31:
    /// они ломают и имя файла, и заголовок HTTP-ответа.
    /// </summary>
    public static class FileNameSanitizer
    {
        /// <summary>Символы, недопустимые в имени файла хотя бы на одной из платформ.</summary>
        private static readonly char[] Forbidden = new char[]
        {
            '<', '>', ':', '"', '/', '\\', '|', '?', '*'
        };

        /// <summary>Предел длины: NTFS держит 255, но длинные имена ломают пути целиком.</summary>
        private const int MaxLength = 120;

        /// <summary>Подставляется, если после чистки не осталось ничего осмысленного.</summary>
        private const string FallbackName = "track";

        /// <summary>
        /// Почистить имя. Возвращает непустую строку всегда: пустое имя
        /// превращается в "track", иначе File.Open бросит уже на этапе записи.
        /// </summary>
        public static string Sanitize(string name)
        {
            if (name == null) return FallbackName;

            StringBuilder sb = new StringBuilder(name.Length);
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];

                // Управляющие символы и запрещённые заменяем на пробел, а не
                // выбрасываем: «AC/DC» иначе превратится в «ACDC» — другое слово.
                if (c < 32 || c == 127 || Array.IndexOf(Forbidden, c) >= 0)
                {
                    sb.Append(' ');
                    continue;
                }

                sb.Append(c);
            }

            string result = CollapseSpaces(sb.ToString());

            // Точки и пробелы в конце Windows молча съедает, из-за чего
            // «track.» и «track» — один файл на диске, но разные в нашей логике.
            result = result.Trim(' ', '.');

            result = Shorten(result, MaxLength, 240);

            if (result.Length == 0) return FallbackName;

            // Служебные имена Windows (CON, NUL, COM1...) приводим к другому виду,
            // иначе создание файла упадёт с невнятной ошибкой.
            if (IsReservedDeviceName(result)) result = "_" + result;

            return result;
        }

        /// <summary>
        /// Безопасное относительное имя из недоверенного источника (сеть,
        /// urlId, имя файла в заголовке). Возвращает только последний сегмент:
        /// "../../etc/passwd" → "passwd", и каталоги наружу уже не выйти.
        /// </summary>
        public static string SafeRelative(string candidate)
        {
            if (candidate == null) return FallbackName;

            string name;
            try
            {
                // GetFileName сам отбрасывает каталоги и не бросает на мусоре,
                // но нормализует по правилам текущей ОС — на Android «\» не
                // разделитель, поэтому обратные слэши режем заранее.
                name = Path.GetFileName(candidate.Replace('\\', '/'));
            }
            catch (ArgumentException)
            {
                return FallbackName;
            }

            if (name == null) return FallbackName;

            name = name.Trim();
            if (name.Length == 0) return FallbackName;
            if (name == "." || name == "..") return FallbackName;

            return Sanitize(name);
        }

        /// <summary>
        /// Имя файла трека: «Исполнитель - Название [fileId].mp3». fileId в
        /// квадратных скобках — единственный стабильный ключ: по нему файл
        /// можно найти, даже если исполнителя переименовали.
        /// </summary>
        public static string ForTrack(string artist, string title, string fileId)
        {
            // Пустой fileId — совсем плохой вход; лучше имя без скобок,
            // чем «track [track].mp3». Поэтому проверяем исходник, а не
            // результат Sanitize.
            bool hasFileId = !string.IsNullOrEmpty(fileId);
            string safeFileId = hasFileId ? Sanitize(fileId) : "";

            string safeArtist = string.IsNullOrEmpty(artist) ? "" : Sanitize(artist);
            string safeTitle = string.IsNullOrEmpty(title) ? "" : Sanitize(title);

            string baseName;
            if (safeArtist.Length == 0 && safeTitle.Length == 0)
            {
                baseName = safeFileId.Length > 0 ? safeFileId : FallbackName;
            }
            else if (safeArtist.Length == 0)
            {
                baseName = safeTitle;
            }
            else if (safeTitle.Length == 0)
            {
                baseName = safeArtist;
            }
            else
            {
                baseName = safeArtist + " - " + safeTitle;
            }

            // Сохраняем идентификатор даже у длинных названий. Android ограничивает байты UTF-8.
            string suffix = hasFileId && baseName != safeFileId ? " [" + Shorten(safeFileId, 32, 96) + "]" : "";
            return Shorten(baseName, MaxLength - suffix.Length, 240 - Encoding.UTF8.GetByteCount(suffix)) + suffix + ".mp3";
        }

        private static string Shorten(string value, int length, int bytes)
        {
            int end = 0;
            foreach (var rune in value.EnumerateRunes())
            {
                if (end + rune.Utf16SequenceLength > length || bytes < rune.Utf8SequenceLength) break;
                end += rune.Utf16SequenceLength;
                bytes -= rune.Utf8SequenceLength;
            }
            return value.Substring(0, end).TrimEnd(' ', '.');
        }

        private static string CollapseSpaces(string value)
        {
            StringBuilder sb = new StringBuilder(value.Length);
            bool prevSpace = false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c == ' ')
                {
                    if (prevSpace) continue;
                    prevSpace = true;
                }
                else
                {
                    prevSpace = false;
                }
                sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        private static bool IsReservedDeviceName(string value)
        {
            // Сравниваем только часть до точки: «CON.txt» тоже запрещён.
            int dot = value.IndexOf('.');
            string stem = dot >= 0 ? value.Substring(0, dot) : value;
            stem = stem.Trim();

            if (stem.Length == 0) return false;

            string[] reserved =
            {
                "CON", "PRN", "AUX", "NUL",
                "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
                "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
            };

            for (int i = 0; i < reserved.Length; i++)
            {
                if (string.Equals(stem, reserved[i], StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }
    }
}
