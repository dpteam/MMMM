using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using MMMM.Core.Ipc;
using MMMM.Core.Storage;

namespace MMMM.Core.Api
{
    /// <summary>
    /// Список жанров из embedded resource <c>MMMM.Core.genres.json</c>.
    ///
    /// Отдельного JSON-эндпоинта у mail.ru нет: жанры лежат в HTML главной
    /// страницы (500 КБ), которую тянуть на старте ради 33 строк — расточительство.
    /// Поэтому список зашит в сборку и генерируется скриптом из той же страницы
    /// (docs/research/mailru-music-api.md §3.12).
    ///
    /// Ошибка чтения ресурса не бросает наружу: приложение обязано запуститься
    /// даже с пустым списком жанров — без каталога ещё можно слушать библиотеку.
    /// </summary>
    public sealed class GenreCatalog
    {
        private const string ResourceName = "MMMM.Core.genres.json";

        // Пустой список разделяется всеми, кому не повезло: ReadOnlyCollection
        // нельзя изменить даже приведением, так что отдавать один и тот же
        // экземпляр безопасно.
        private static readonly IReadOnlyList<GenreDto> Empty =
            new List<GenreDto>().AsReadOnly();

        private readonly object _sync = new object();
        private IReadOnlyList<GenreDto> _all;
        private bool _loaded;

        /// <summary>Все жанры. Первое обращение читает ресурс, дальше — из поля.</summary>
        public IReadOnlyList<GenreDto> All
        {
            get
            {
                lock (_sync)
                {
                    if (!_loaded)
                    {
                        try
                        {
                            _all = Load();
                        }
                        catch (Exception ex)
                        {
                            // Ловить Exception, а не только JsonException: битый
                            // ресурс или отсутствие манифеста дают что угодно.
                            Log.Error("API", "Список жанров не прочитан: " + ex.Message);
                            _all = Empty;
                        }

                        _loaded = true;
                    }

                    return _all;
                }
            }
        }

        /// <summary>Жанр по ключу («rock»). null, если такого нет.</summary>
        public GenreDto Find(string keyword)
        {
            if (string.IsNullOrEmpty(keyword)) return null;

            IReadOnlyList<GenreDto> all = All;
            for (int i = 0; i < all.Count; i++)
            {
                // Регистр жанров в asset'е латинский нижний, но keyword приходит
                // и из URL, и из тегов плейлиста — сравниваем без учёта регистра.
                if (string.Equals(all[i].Keyword, keyword, StringComparison.OrdinalIgnoreCase))
                    return all[i];
            }

            return null;
        }

        private static IReadOnlyList<GenreDto> Load()
        {
            Assembly asm = typeof(GenreCatalog).Assembly;
            using (Stream stream = asm.GetManifestResourceStream(ResourceName))
            {
                if (stream == null)
                {
                    Log.Error("API", "Ресурс " + ResourceName + " не найден в сборке");
                    return Empty;
                }

                using (var reader = new StreamReader(stream, System.Text.Encoding.UTF8, true))
                {
                    string text = reader.ReadToEnd();
                    return Parse(text);
                }
            }
        }

        private static IReadOnlyList<GenreDto> Parse(string text)
        {
            var list = new List<GenreDto>();

            using (JsonDocument doc = JsonDocument.Parse(text))
            {
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return list;

                // Структура файла: { $comment, source, checkedAt, genres: [...] }.
                // Без ключа genres список считается пустым, а не падением.
                JsonElement genres;
                if (root.TryGetProperty("genres", out genres))
                {
                    if (genres.ValueKind != JsonValueKind.Array) return list;
                }
                else
                {
                    return list;
                }

                foreach (JsonElement item in genres.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;

                    var dto = new GenreDto();
                    dto.Keyword = MailRuMapper.Str(item, "keyword");
                    dto.Title = MailRuMapper.Str(item, "title");
                    dto.Id = MailRuMapper.Int(item, "id");

                    // Без keyword жанр бесполезен: именно он идёт в URL.
                    if (dto.Keyword.Length == 0) continue;
                    if (dto.Title.Length == 0) dto.Title = dto.Keyword;

                    list.Add(dto);
                }
            }

            return list.AsReadOnly();
        }
    }
}