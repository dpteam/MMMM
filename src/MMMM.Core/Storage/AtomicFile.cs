using System;
using System.IO;
using System.Text;

namespace MMMM.Core.Storage
{
    /// <summary>
    /// Атомарная запись файла: либо на диске старая версия целиком, либо новая
    /// целиком. Полузаписанного JSON не бывает — а именно он и возникает, когда
    /// приложение убивают посреди Save (на Android это норма жизни).
    ///
    /// Временный файл создаётся В ТОМ ЖЕ каталоге, что и целевой: File.Move с
    /// перезаписью атомарен только внутри одного тома, а %TEMP% на телефоне и
    /// на десктопе часто лежит на другом разделе. Перенос между томами — это
    /// копирование, то есть снова окно неатомарности.
    /// </summary>
    public static class AtomicFile
    {
        /// <summary>UTF-8 без BOM: BOM ломает разбор JSON некоторыми внешними читателями.</summary>
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        public static void WriteAllBytes(string path, byte[] data)
        {
            if (path == null) throw new ArgumentNullException("path");
            if (data == null) throw new ArgumentNullException("data");

            string full = Path.GetFullPath(path);
            string dir = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(dir)) throw new ArgumentException("Путь без каталога: " + path, "path");

            Directory.CreateDirectory(dir);

            string temp = BuildTempPath(dir, Path.GetFileName(full));

            try
            {
                using (FileStream fs = new FileStream(
                    temp,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    4096,
                    FileOptions.WriteThrough))
                {
                    fs.Write(data, 0, data.Length);
                    // WriteThrough + Flush(true): данные на пластине/флеше до
                    // подмены имени. Иначе после внезапного выключения питания
                    // атомарно подменится пустой файл — хуже, чем не записать.
                    fs.Flush(true);
                }

                File.Move(temp, full, true);
            }
            catch
            {
                // Временный файл остаётся мусором только при исключении — убираем,
                // но не даём ошибке удаления скрыть исходную причину.
                TryDelete(temp);
                throw;
            }
        }

        public static void WriteAllText(string path, string text)
        {
            if (text == null) text = "";
            WriteAllBytes(path, Utf8NoBom.GetBytes(text));
        }

        /// <summary>Содержимое файла или null, если файла нет. Ошибки чтения пробрасываются.</summary>
        public static string ReadAllTextOrNull(string path)
        {
            if (path == null) return null;
            if (!File.Exists(path)) return null;

            // detectEncodingFromByteOrderMarks: чужой файл с BOM прочитается
            // корректно, а не начнётся с невидимого \uFEFF.
            using (StreamReader reader = new StreamReader(path, Encoding.UTF8, true))
            {
                return reader.ReadToEnd();
            }
        }

        private static string BuildTempPath(string dir, string fileName)
        {
            // Имя временного файла уникально на процесс: два параллельных Save
            // не должны затереть друг другу temp и подменить чужой результат.
            string suffix = Guid.NewGuid().ToString("N");
            return Path.Combine(dir, "." + fileName + "." + suffix + ".tmp");
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception)
            {
                // Нечего делать: мусор в каталоге данных переживёт эту запись.
            }
        }
    }
}