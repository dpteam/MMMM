using System;
using System.IO;

namespace MMMM.Core.Storage
{
    /// <summary>
    /// Все пути приложения в одном месте. Ни один другой файл не собирает
    /// путь сам: иначе кэш окажется в одном каталоге, библиотека в другом, а
    /// на Android — вообще в песочнице другого процесса.
    ///
    /// Переменная MMMM_DATA_DIR переводит приложение в portable-режим: всё
    /// лежит рядом с флешкой, ничего не пишется в профиль пользователя.
    /// </summary>
    public static class AppPaths
    {
        /// <summary>Имя каталога данных. Одно и то же на всех платформах.</summary>
        private const string FolderName = "MMMM";

        private static readonly object Sync = new object();
        private static string _root;

        /// <summary>
        /// Корень данных: %LOCALAPPDATA%\MMMM, а при заданном MMMM_DATA_DIR —
        /// ровно то, что в переменной. Кэшируется: в переменную окружения
        /// посреди работы никто не лезет, а лишние вызовы GetFolderPath дороги.
        /// </summary>
        public static string Root
        {
            get
            {
                string root = _root;
                if (root != null) return root;

                lock (Sync)
                {
                    if (_root == null) _root = ResolveRoot();
                    return _root;
                }
            }
        }

        public static string CacheDir
        {
            get { return Path.Combine(Root, "cache"); }
        }

        public static string DownloadsDir
        {
            get { return Path.Combine(Root, "downloads"); }
        }

        public static string LogsDir
        {
            get { return Path.Combine(Root, "logs"); }
        }

        /// <summary>Библиотека треков и локальные плейлисты: два файла, читаемые глазами.</summary>
        public static string LibraryFile
        {
            get { return Path.Combine(Root, "library.json"); }
        }

        public static string PlaylistsFile
        {
            get { return Path.Combine(Root, "playlists.json"); }
        }

        public static string SettingsFile
        {
            get { return Path.Combine(Root, "settings.json"); }
        }

        /// <summary>Создать рабочие каталоги. Вызывается на старте, до первого I/O.</summary>
        public static void EnsureCreated()
        {
            // Directory.CreateDirectory идемпотентен и не бросает, если каталог
            // уже есть — поэтому безопасно звать при каждом старте.
            Directory.CreateDirectory(Root);
            Directory.CreateDirectory(CacheDir);
            Directory.CreateDirectory(DownloadsDir);
            Directory.CreateDirectory(LogsDir);
        }

        /// <summary>Санитизация имени из сети — через <see cref="FileNameSanitizer"/>.</summary>
        public static string SanitizeFileName(string name)
        {
            return FileNameSanitizer.Sanitize(name);
        }

        private static string ResolveRoot()
        {
            string custom = Environment.GetEnvironmentVariable("MMMM_DATA_DIR");
            if (!string.IsNullOrEmpty(custom))
            {
                try
                {
                    return Path.GetFullPath(custom.Trim());
                }
                catch (Exception)
                {
                    // Кривая переменная не должна ронять запуск: падаем в стандартный путь.
                }
            }

            string baseDir = "";
            try
            {
                // На Windows это %LOCALAPPDATA%, на Android — каталог приложения
                // в /data/user/0/<package>/files. Оба варианта устраивают: писать
                // вне песочницы на телефоне всё равно нельзя.
                baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            }
            catch (Exception)
            {
                baseDir = "";
            }

            if (!string.IsNullOrEmpty(baseDir)) return Path.Combine(baseDir, FolderName);

            // Последний шанс: профиль может быть недоступен (служба, урезанный
            // контейнер). Temp-каталог хуже, но приложение хотя бы стартует.
            return Path.Combine(Path.GetTempPath(), FolderName);
        }
    }
}