using System;
using System.Threading;
using System.Threading.Tasks;
using MMMM.Core.Abstractions;
using MMMM.Core.Ipc;

namespace MMMM.Core.Storage
{
    /// <summary>
    /// Настройки приложения. Один файл settings.json рядом с библиотекой.
    ///
    /// Нормализация при сохранении обязательна: файл могут править руками, а
    /// старые версии писали туда что попало. Мусор в Theme/Language ломает
    /// не сохранение, а UI — на следующем запуске &lt;select&gt; окажется с
    /// пустым value, и пользователь увидит «неизвестную тему» без объяснений.
    /// </summary>
    public sealed class SettingsStore : ISettingsStore
    {
        private const long DefaultCacheLimitBytes = 4L * 1024 * 1024 * 1024; // 4 GB
        private const int DefaultMaxParallelDownloads = 3;
        private const double DefaultVolume = 0.8;

        private const int MinParallelDownloads = 1;
        private const int MaxParallelDownloads = 8;

        private readonly object _sync = new object();

        /// <summary>Отдельный lock на диск: чтение/запись файла не должны пересекаться,
        /// а держать _sync на время I/O нельзя — Current читают часто.</summary>
        private readonly object _ioLock = new object();

        private readonly string _path;

        private SettingsDto _current = CreateDefaults();

        public SettingsStore()
            : this(AppPaths.SettingsFile)
        {
        }

        public SettingsStore(string path)
        {
            _path = path;
        }

        public SettingsDto Current
        {
            get
            {
                lock (_sync)
                {
                    return _current;
                }
            }
        }

        public Task LoadAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            SettingsDto loaded;

            lock (_ioLock)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    loaded = JsonFile.Load<SettingsDto>(_path, CreateDefaults);
                }
                catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException)
                {
                    // Настройки — не пользовательские данные: потерять их
                    // неприятно, но пережить можно, а не запуститься — нельзя.
                    // Работаем на дефолтах и разрешаем запись: иначе смена
                    // темы/громкости в этой сессии не сохранится вообще.
                    Log.Error("STORE", "настройки не прочитаны, взяты по умолчанию: " + ex.Message);
                    loaded = CreateDefaults();
                }
            }

            Normalize(loaded);

            lock (_sync)
            {
                _current = loaded;
            }

            return Task.CompletedTask;
        }

        public Task SaveAsync(SettingsDto settings, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            SettingsDto value = settings == null ? CreateDefaults() : settings;
            Normalize(value);

            // Сохраняем копию, а не сам объект: вызывающий код продолжает держать
            // ссылку на SettingsDto и может менять её без нашего ведома.
            SettingsDto copy = Clone(value);

            lock (_ioLock)
            {
                ct.ThrowIfCancellationRequested();
                JsonFile.Save(_path, copy);

                // _current присваиваем ПОД ТЕМ ЖЕ локом, что и запись.
                //
                // Раньше это было отдельным lock (_sync) после записи: два
                // параллельных сохранения могли лечь на диск в одном порядке,
                // а в память — в обратном. UI показывал A, после перезапуска
                // читалось B, и ошибки в журнале не было ни одной.
                lock (_sync)
                {
                    _current = copy;
                }
            }

            return Task.CompletedTask;
        }

        private static SettingsDto CreateDefaults()
        {
            SettingsDto dto = new SettingsDto();
            dto.CacheLimitBytes = DefaultCacheLimitBytes;
            // Пусто значит «каталог по умолчанию» — конкретный путь знает
            // только AppPaths, и записывать его в файл незачем: при переносе
            // профиля на другой компьютер он станет неверным.
            dto.DownloadDir = "";
            dto.OrganizeByArtist = true;
            dto.MaxParallelDownloads = DefaultMaxParallelDownloads;
            dto.Theme = "dark";
            dto.Language = "ru";
            dto.Volume = DefaultVolume;
            dto.EqualizerEnabled = false;
            dto.EqualizerPreset = "flat";
            dto.EqualizerPreamp = 0;
            dto.EqualizerBands = "";
            return dto;
        }

        private static void Normalize(SettingsDto dto)
        {
            if (dto == null) return;

            if (dto.CacheLimitBytes < 0) dto.CacheLimitBytes = 0;

            dto.DownloadDir = dto.DownloadDir == null ? "" : dto.DownloadDir.Trim();

            if (dto.MaxParallelDownloads < MinParallelDownloads) dto.MaxParallelDownloads = DefaultMaxParallelDownloads;
            if (dto.MaxParallelDownloads > MaxParallelDownloads) dto.MaxParallelDownloads = MaxParallelDownloads;

            dto.Theme = NormalizeChoice(dto.Theme, new string[] { "dark", "light", "auto" }, "dark");
            dto.Language = NormalizeChoice(dto.Language, new string[] { "ru", "en" }, "ru");

            // NaN и Infinity тоже сюда: они не влезают в диапазон и роняют
            // сравнение в JS (NaN != NaN), поэтому приводим к дефолту.
            if (double.IsNaN(dto.Volume) || double.IsInfinity(dto.Volume)) dto.Volume = DefaultVolume;
            if (dto.Volume < 0.0) dto.Volume = 0.0;
            if (dto.Volume > 1.0) dto.Volume = 1.0;

            // Эквалайзер: мусор в настройках не должен давать клиппинг или
            // оглушающий подъём — жёсткие пределы ±12 дБ.
            if (double.IsNaN(dto.EqualizerPreamp) || double.IsInfinity(dto.EqualizerPreamp))
                dto.EqualizerPreamp = 0;
            if (dto.EqualizerPreamp < -12) dto.EqualizerPreamp = -12;
            if (dto.EqualizerPreamp > 12) dto.EqualizerPreamp = 12;

            dto.EqualizerBands = dto.EqualizerBands == null ? "" : dto.EqualizerBands.Trim();
            dto.EqualizerPreset = string.IsNullOrEmpty(dto.EqualizerPreset)
                ? "flat"
                : dto.EqualizerPreset.Trim().ToLowerInvariant();
        }

        private static string NormalizeChoice(string value, string[] allowed, string fallback)
        {
            if (string.IsNullOrEmpty(value)) return fallback;

            string candidate = value.Trim().ToLowerInvariant();
            for (int i = 0; i < allowed.Length; i++)
            {
                if (string.Equals(candidate, allowed[i], StringComparison.Ordinal)) return allowed[i];
            }
            return fallback;
        }

        private static SettingsDto Clone(SettingsDto source)
        {
            SettingsDto copy = new SettingsDto();
            copy.CacheLimitBytes = source.CacheLimitBytes;
            copy.DownloadDir = source.DownloadDir;
            copy.OrganizeByArtist = source.OrganizeByArtist;
            copy.MaxParallelDownloads = source.MaxParallelDownloads;
            copy.Theme = source.Theme;
            copy.Language = source.Language;
            copy.Volume = source.Volume;
            copy.EqualizerEnabled = source.EqualizerEnabled;
            copy.EqualizerPreset = source.EqualizerPreset;
            copy.EqualizerPreamp = source.EqualizerPreamp;
            copy.EqualizerBands = source.EqualizerBands;
            return copy;
        }
    }
}