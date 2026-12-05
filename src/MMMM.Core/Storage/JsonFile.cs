using System;
using System.IO;
using System.Text.Json;
using System.Text.Encodings.Web;

namespace MMMM.Core.Storage
{
    /// <summary>
    /// Чтение и запись JSON-файлов приложения. Одна настройка сериализатора на
    /// всё: индентация, чтобы файл можно было открыть блокнотом, и
    /// UnsafeRelaxedJsonEscaping, чтобы «ДДТ» остался «ДДТ», а не \u0414\u0414\u0422.
    ///
    /// Имена полей пишутся как в C# (PascalCase) намеренно: это файлы
    /// пользователя, их читают глазами, а не JS.
    /// </summary>
    public static class JsonFile
    {
        private static readonly JsonSerializerOptions Options = CreateOptions();

        private static JsonSerializerOptions CreateOptions()
        {
            JsonSerializerOptions options = new JsonSerializerOptions();
            options.WriteIndented = true;
            options.Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
            // DTO в проекте — классы с публичными ПОЛЯМИ, а System.Text.Json по
            // умолчанию поля игнорирует. Без этого файл сохранился бы как "{}".
            options.IncludeFields = true;
            // Файлы правят руками и иногда в camelCase — читаем без учёта
            // регистра, но пишем всегда одинаково (PascalCase).
            options.PropertyNameCaseInsensitive = true;
            // null не пишем: файл библиотеки иначе распухает от пустых полей.
            options.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
            return options;
        }

        /// <summary>
        /// Прочитать файл. Нет файла — fallback() без шума в журнале: первый
        /// запуск это норма, а не ошибка. Битый файл — переименовать в
        /// .corrupt-&lt;timestamp&gt;, чтобы не затереть данные пользователя молча.
        /// </summary>
        public static T Load<T>(string path, Func<T> fallback)
        {
            if (fallback == null) throw new ArgumentNullException("fallback");

            try
            {
                if (path == null || !File.Exists(path)) return fallback();

                string text = AtomicFile.ReadAllTextOrNull(path);
                if (string.IsNullOrEmpty(text)) return fallback();

                T value;
                try
                {
                    value = JsonSerializer.Deserialize<T>(text, Options);
                }
                catch (JsonException ex)
                {
                    QuarantineCorrupt(path, ex.Message);
                    return fallback();
                }

                if (value == null)
                {
                    // JSON "null" — формально валиден, но для нас это тот же мусор.
                    QuarantineCorrupt(path, "файл содержит null");
                    return fallback();
                }

                return value;
            }
            catch (Exception ex)
            {
                // Ошибка ввода-вывода — это НЕ «данных нет».
                //
                // Раньше здесь возвращались дефолты, и вызывающий считал, что
                // файл пуст. Дальше первое же сохранение писало поверх:
                // библиотека из 200 треков заменялась одним. Поэтому I/O
                // пробрасываем наверх — пусть вызывающий решает (LibraryStore
                // помечает «не загрузилось» и не пишет вовсе).
                Log.Error("STORE", "не удалось прочитать " + path + ": " + Describe(ex));

                if (ex is System.IO.IOException || ex is UnauthorizedAccessException)
                    throw;

                return fallback();
            }
        }

        /// <summary>Записать значение атомарно.</summary>
        public static void Save<T>(string path, T value)
        {
            if (path == null) throw new ArgumentNullException("path");

            string text = JsonSerializer.Serialize(value, Options);
            AtomicFile.WriteAllText(path, text);
        }

        private static void QuarantineCorrupt(string path, string reason)
        {
            string target = path + ".corrupt-" + DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            try
            {
                File.Move(path, target, true);
                Log.Warn("STORE", "битый JSON " + path + " (" + reason + "), сохранён как " + target);
            }
            catch (Exception ex)
            {
                Log.Warn("STORE", "битый JSON " + path + " (" + reason + "), переименовать не удалось: " + Describe(ex));
            }
        }

        private static string Describe(Exception ex)
        {
            if (ex == null) return "?";
            return ex.GetType().Name + ": " + ex.Message;
        }
    }
}