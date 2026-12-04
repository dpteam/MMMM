using System;
using System.Globalization;

namespace MMMM.Core.Server
{
    /// <summary>
    /// Разбор заголовка <c>Range</c> для отдачи mp3 с диска.
    ///
    /// Поддерживается ровно один диапазон и три формы, которых достаточно
    /// любому аудио-плееру:
    ///   * <c>bytes=0-</c>     — с начала и до конца;
    ///   * <c>bytes=100-200</c> — явный отрезок;
    ///   * <c>bytes=-500</c>    — последние 500 байт (суффикс).
    ///
    /// Множественные диапазоны (<c>bytes=0-99,200-299</c>) намеренно
    /// считаются непонятными: ответ <c>multipart/byteranges</c> ради
    /// перемотки одного трека — лишний код и лишний источник ошибок.
    /// Сервер в этом случае просто отдаст файл целиком (200), что по RFC
    /// допустимо и для плеера безвредно.
    /// </summary>
    public static class RangeParser
    {
        private const string Prefix = "bytes=";

        /// <summary>
        /// Разобрать заголовок. false — заголовок невалиден, непонятен или
        /// начинается за пределами файла (<paramref name="start"/> &gt;= длины).
        /// </summary>
        public static bool TryParse(string header, long fileLength, out long start, out long end)
        {
            start = 0;
            end = 0;

            if (string.IsNullOrEmpty(header) || fileLength <= 0) return false;

            string value = header.Trim();
            if (!value.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return false;

            string spec = value.Substring(Prefix.Length).Trim();
            if (spec.Length == 0) return false;

            // Составной диапазон не поддерживаем — см. комментарий у класса.
            if (spec.IndexOf(',') >= 0) return false;

            int dash = spec.IndexOf('-');
            if (dash < 0) return false;

            string startText = spec.Substring(0, dash).Trim();
            string endText = spec.Substring(dash + 1).Trim();

            if (startText.Length == 0)
            {
                // bytes=-500: последние 500 байт. Ноль и мусор — невалидно.
                long suffix;
                if (!TryParseLong(endText, out suffix) || suffix <= 0) return false;

                // Суффикс длиннее файла — по RFC это весь файл, а не ошибка.
                if (suffix > fileLength) suffix = fileLength;
                start = fileLength - suffix;
                end = fileLength - 1;
                return true;
            }

            long first;
            if (!TryParseLong(startText, out first)) return false;
            if (first >= fileLength) return false;

            long last;
            if (endText.Length == 0)
            {
                last = fileLength - 1;
            }
            else
            {
                if (!TryParseLong(endText, out last) || last < first) return false;
                // Конец за файлом — не ошибка, обрезаем: браузеры иногда
                // просят «до конца» числом из старого ответа.
                if (last >= fileLength) last = fileLength - 1;
            }

            start = first;
            end = last;
            return true;
        }

        /// <summary>«bytes 100-199/2000» для ответа 206.</summary>
        public static string FormatContentRange(long start, long end, long fileLength)
        {
            return "bytes "
                + start.ToString(CultureInfo.InvariantCulture) + "-"
                + end.ToString(CultureInfo.InvariantCulture) + "/"
                + fileLength.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>«bytes */2000» для ответа 416.</summary>
        public static string FormatUnsatisfied(long fileLength)
        {
            return "bytes */" + fileLength.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Только цифры без знака: минус и пробелы уже отрезаны, а
        /// NumberStyles.None не даёт принять «+10» или «1e3» за смещение.
        /// </summary>
        private static bool TryParseLong(string text, out long value)
        {
            value = 0;
            if (string.IsNullOrEmpty(text)) return false;

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c < '0' || c > '9') return false;
            }

            return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }
    }
}
