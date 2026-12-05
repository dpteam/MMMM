using System;
using System.Collections.Generic;
using System.IO;
using MMMM.Core.Abstractions;
using MMMM.Core.Ipc;
using MMMM.Core.Storage;

namespace MMMM.Core.Cache
{
    /// <summary>
    /// Кэш медиафайлов на диске. Только хранение: путь, размер, целостность.
    /// Сеть — не здесь, скачиванием занимается <c>Download.DownloadManager</c>.
    ///
    /// Раскладка: <c>{cacheDir}/ab/{fileId}.mp3</c>, где "ab" — первые два
    /// символа fileId. Это не красота ради красоты: при плоском каталоге на
    /// 30–50 тысяч файлов NTFS начинает тормозить на каждом CreateFile, а
    /// FAT на Android просто умирает — листинг одной папки становится
    /// квадратичным. Два символа hex дают 256 подкаталогов, чего надолго
    /// хватает.
    ///
    /// Незавершённая загрузка лежит рядом, как <c>{fileId}.mp3.part</c>.
    /// В том же каталоге, а не в temp: File.Move внутри одной файловой
    /// системы — это переименование, атомарное и мгновенное. Между разными
    /// томами (temp на C:, кэш на D:) это было бы копирование, и «готовый»
    /// файл появлялся бы постепенно.
    /// </summary>
    public sealed class MediaCache : IMediaCache
    {
        /// <summary>Расширение готового файла.</summary>
        private const string FileExt = ".mp3";
        private const string PartExt = ".part";

        /// <summary>
        /// Суффикс недокачанного файла. Именно суффикс, а не замена расширения:
        /// так .part не попадёт в выдачу «*.mp3» даже при наивном листинге.
        /// </summary>
        private const string PartialExt = ".part";

        /// <summary>Длина fileId на moosic: 32 hex-символа (см. §4 разбора API).</summary>
        private const int FileIdLength = 32;

        /// <summary>Корень кэша, уже нормализованный.</summary>
        private readonly string _root;

        public MediaCache(string cacheDir)
        {
            if (string.IsNullOrWhiteSpace(cacheDir))
            {
                throw new ArgumentException("Каталог кэша не задан.", "cacheDir");
            }

            _root = Path.GetFullPath(cacheDir);

            // Каталог создаём сразу: первый же Contains() не должен падать из-за
            // того, что кто-то забыл вызвать AppPaths.EnsureCreated.
            try
            {
                Directory.CreateDirectory(_root);
            }
            catch (Exception)
            {
                // Каталог может быть недоступен на чтение-запись (чужой профиль).
                // Не роняем старт приложения: ошибка вылезет при первой записи,
                // уже с внятным кодом disk_full / permission.
            }
        }

        /// <summary>Корень кэша. Нужен серверу раздачи и экрану настроек.</summary>
        public string RootDir
        {
            get { return _root; }
        }

        public string GetPath(string fileId)
        {
            return BuildPath(_root, Normalize(fileId));
        }

        /// <summary>
        /// Путь к недокачанному файлу. Публичный, потому что DownloadManager
        /// считает по нему, сколько уже есть, и решает, с какого байта просить Range.
        /// </summary>
        public string GetPartialPath(string fileId)
        {
            return BuildPath(_root, Normalize(fileId)) + PartialExt;
        }

        public bool Contains(string fileId, long expectedSize)
        {
            string id = TryNormalize(fileId);
            if (id == null) return false;

            string path = BuildPath(_root, id);
            long size;
            try
            {
                FileInfo info = new FileInfo(path);
                if (!info.Exists) return false;
                size = info.Length;
            }
            catch (Exception)
            {
                // Файл удалили между Exists и Length, или нет прав. Считаем, что нет.
                return false;
            }

            if (expectedSize <= 0 || size == expectedSize) return true;

            // Размер не совпал — файл битый (оборванная запись, чужое вмешательство).
            // Удаляем сразу: иначе этот мусор занимает место вечно, а трек
            // каждый раз будет «скачан», но не заиграет.
            TryDeleteFile(path);
            return false;
        }

        public long GetSize(string fileId)
        {
            string id = TryNormalize(fileId);
            if (id == null) return 0;

            try
            {
                FileInfo info = new FileInfo(BuildPath(_root, id));
                return info.Exists ? info.Length : 0;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>Размер .part. 0, если докачивать нечего.</summary>
        public long GetPartialSize(string fileId)
        {
            string id = TryNormalize(fileId);
            if (id == null) return 0;

            try
            {
                FileInfo info = new FileInfo(BuildPath(_root, id) + PartialExt);
                return info.Exists ? info.Length : 0;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        public Stream OpenPartialWrite(string fileId)
        {
            string id = Normalize(fileId);
            string path = BuildPath(_root, id) + PartialExt;

            Directory.CreateDirectory(Path.GetDirectoryName(path));

            // Открываем на запись и уходим в конец: докачка начинается ровно
            // там, где оборвалось. FileShare.None — потому что второй писатель
            // в тот же .part гарантированно испортит файл, и лучше явная
            // ошибка, чем «трек битый» через полчаса.
            FileStream fs = new FileStream(
                path,
                FileMode.OpenOrCreate,
                FileAccess.Write,
                FileShare.None,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            fs.Seek(0, SeekOrigin.End);
            return fs;
        }

        public void Commit(string fileId, long expectedSize)
        {
            string id = Normalize(fileId);
            string path = BuildPath(_root, id);
            string partial = path + PartialExt;

            FileInfo info = new FileInfo(partial);
            if (!info.Exists)
            {
                throw new IOException("Недокачанный файл отсутствует: " + id);
            }

            if (expectedSize > 0)
            {
                long actual;
                try
                {
                    actual = info.Length;
                }
                catch (Exception ex)
                {
                    TryDeleteFile(partial);
                    throw new IOException("Не удалось прочитать размер .part: " + id, ex);
                }

                if (actual != expectedSize)
                {
                    // Недокачанный файл, выданный за готовый, ломает воспроизведение
                    // в середине трека и выглядит как «файл битый». Лучше честная
                    // ошибка и повторное скачивание.
                    TryDeleteFile(partial);
                    throw new IOException(
                        "Размер не совпал: ожидалось " + expectedSize + ", получено " + actual + " (" + id + ")");
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path));

            // File.Move с overwrite внутри одной ФС — атомарное переименование.
            File.Move(partial, path, true);
        }

        public void Delete(string fileId)
        {
            string id = TryNormalize(fileId);
            if (id == null) return;

            string path = BuildPath(_root, id);
            TryDeleteFile(path);
            TryDeleteFile(path + PartialExt);
        }

        public CacheStatsDto GetStats()
        {
            CacheStatsDto stats = new CacheStatsDto();

            // Считаем только готовые файлы: .part — это ещё не кэш, и показывать
            // его в «занято» значит обещать пользователю больше, чем есть.
            List<FileInfo> files = CollectCommittedFiles();
            for (int i = 0; i < files.Count; i++)
            {
                try
                {
                    stats.TotalBytes += files[i].Length;
                    stats.FileCount++;
                }
                catch (Exception)
                {
                    // Файл удалили прямо во время обхода — просто не считаем его.
                }
            }

            return stats;
        }

        public int TrimToLimit(long limitBytes, ICollection<string> keepFileIds)
        {
            // 0 и отрицательное — «без лимита». Иначе пустой лимит означал бы
            // «удалить весь кэш» при каждом старте.
            if (limitBytes <= 0) return 0;

            int removedParts = RemoveOrphanedParts();

            List<FileInfo> files = CollectCommittedFiles();

            long total = 0;
            List<FileInfo> alive = new List<FileInfo>(files.Count);
            for (int i = 0; i < files.Count; i++)
            {
                try
                {
                    total += files[i].Length;
                    alive.Add(files[i]);
                }
                catch (Exception)
                {
                    // Уже удалён кем-то другим.
                }
            }

            if (total <= limitBytes) return 0;

            HashSet<string> keep = BuildKeepSet(keepFileIds);

            // Сначала самые старые: кэш — это «что слушал недавно», свежее ценнее.
            alive.Sort((a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));

            int removed = 0;
            for (int i = 0; i < alive.Count && total > limitBytes; i++)
            {
                FileInfo info = alive[i];
                string name = Path.GetFileNameWithoutExtension(info.Name);
                if (keep.Contains(name)) continue;

                long size;
                try
                {
                    size = info.Length;
                }
                catch (Exception)
                {
                    continue;
                }

                if (!TryDeleteFile(info.FullName)) continue;

                total -= size;
                removed++;
            }

            return removed + removedParts;
        }

        /// <summary>
        /// Удалить .part-файлы старше суток. Возвращает число удалённых.
        /// </summary>
        private int RemoveOrphanedParts()
        {
            List<FileInfo> parts = CollectOrphanedParts();
            int removed = 0;

            for (int i = 0; i < parts.Count; i++)
            {
                if (TryDeleteFile(parts[i].FullName)) removed++;
            }

            if (removed > 0)
            {
                Log.Info("CACHE", "удалено брошенных .part: " + removed);
            }

            return removed;
        }

        // ------------------------------------------------------------------
        //  Внутренности
        // ------------------------------------------------------------------

        private static string BuildPath(string root, string id)
        {
            // Первые два символа id — имя подкаталога. id уже проверен на hex,
            // поэтому «..» и разделители сюда попасть не могут физически.
            return Path.Combine(root, id.Substring(0, 2), id + FileExt);
        }

        /// <summary>
        /// Проверка fileId — это защита от path traversal, а не формальность:
        /// fileId приходит из сети, и «../../windows/system32» здесь был бы
        /// записью в произвольное место. Разрешены только 32 hex-символа.
        /// </summary>
        private static string Normalize(string fileId)
        {
            string id = TryNormalize(fileId);
            if (id == null)
            {
                throw new ArgumentException("fileId должен быть 32 hex-символа.", "fileId");
            }
            return id;
        }

        private static string TryNormalize(string fileId)
        {
            if (string.IsNullOrEmpty(fileId)) return null;
            if (fileId.Length != FileIdLength) return null;

            for (int i = 0; i < fileId.Length; i++)
            {
                char c = fileId[i];
                bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!hex) return null;
            }

            // Регистр приводим к нижнему: иначе один и тот же трек с fileId в
            // разном регистре дал бы два файла и двойной расход диска.
            return fileId.ToLowerInvariant();
        }

        private static HashSet<string> BuildKeepSet(ICollection<string> keepFileIds)
        {
            HashSet<string> keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (keepFileIds == null) return keep;

            foreach (string id in keepFileIds)
            {
                string normalized = TryNormalize(id);
                if (normalized != null) keep.Add(normalized);
            }

            return keep;
        }

        /// <summary>
        /// Обойти дерево кэша и вернуть готовые .mp3. Ручной обход, а не
        /// EnumerateFiles("*.mp3"): на Windows шаблон по историческим причинам
        /// цепляет и «.mp3.part», а на Android поведение зависит от ФС.
        /// Сравнение по концу имени одинаково предсказуемо везде.
        /// </summary>
        /// <summary>
        /// Собрать «осиротевшие» .part-файлы — недокачанные куски.
        ///
        /// Зачем отдельно: .part не попадает в CollectCommittedFiles (тот
        /// ищет .mp3), поэтому не считался в GetStats и не удалялся ни
        /// лимитом, ни «Очистить кэш». Пользователь отменял 30 загрузок —
        /// и 300 МБ лежали навсегда, а настройки показывали «0 Б».
        ///
        /// Удаляем только те, что старше суток: свежий .part — это
        /// незавершённая загрузка, которую можно докачать, её трогать нельзя.
        /// </summary>
        private List<FileInfo> CollectOrphanedParts()
        {
            List<FileInfo> result = new List<FileInfo>();
            Stack<string> pending = new Stack<string>();
            pending.Push(_root);

            DateTime threshold = DateTime.UtcNow.AddDays(-1);

            while (pending.Count > 0)
            {
                string dir = pending.Pop();

                string[] subdirs;
                try { subdirs = Directory.GetDirectories(dir); }
                catch (Exception) { subdirs = Array.Empty<string>(); }

                for (int i = 0; i < subdirs.Length; i++) pending.Push(subdirs[i]);

                string[] files;
                try { files = Directory.GetFiles(dir); }
                catch (Exception) { continue; }

                for (int i = 0; i < files.Length; i++)
                {
                    string path = files[i];
                    if (!path.EndsWith(PartExt, StringComparison.OrdinalIgnoreCase)) continue;

                    try
                    {
                        FileInfo info = new FileInfo(path);
                        if (info.Exists && info.LastWriteTimeUtc < threshold) result.Add(info);
                    }
                    catch (Exception)
                    {
                        // Файл исчез между перечислением и проверкой.
                    }
                }
            }

            return result;
        }

        private List<FileInfo> CollectCommittedFiles()
        {
            List<FileInfo> result = new List<FileInfo>();
            Stack<string> pending = new Stack<string>();
            pending.Push(_root);

            while (pending.Count > 0)
            {
                string dir = pending.Pop();

                string[] subdirs;
                try
                {
                    subdirs = Directory.GetDirectories(dir);
                }
                catch (Exception)
                {
                    // Каталог исчез или нет прав — пропускаем, кэш не обязан быть идеальным.
                    subdirs = Array.Empty<string>();
                }

                for (int i = 0; i < subdirs.Length; i++) pending.Push(subdirs[i]);

                string[] files;
                try
                {
                    files = Directory.GetFiles(dir);
                }
                catch (Exception)
                {
                    continue;
                }

                for (int i = 0; i < files.Length; i++)
                {
                    string path = files[i];
                    if (!path.EndsWith(FileExt, StringComparison.OrdinalIgnoreCase)) continue;

                    try
                    {
                        FileInfo info = new FileInfo(path);
                        if (info.Exists) result.Add(info);
                    }
                    catch (Exception)
                    {
                        // Гонка с удалением — не повод падать.
                    }
                }
            }

            return result;
        }

        private static bool TryDeleteFile(string path)
        {
            try
            {
                File.Delete(path);
                return true;
            }
            catch (Exception)
            {
                // Нет файла, нет прав, файл занят плеером — во всех случаях
                // вызывающий код не должен падать.
                return false;
            }
        }
    }
}
