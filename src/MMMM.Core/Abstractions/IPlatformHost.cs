using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MMMM.Core.Abstractions
{
    /// <summary>
    /// Что показывать в системном плеере: шторка уведомлений, экран
    /// блокировки, наушники.
    ///
    /// Зачем отдельный тип, а не три строки в параметрах: набор полей будет
    /// расти (обложка, позиция, длительность), и передавать их списком
    /// аргументов — верный способ перепутать местами title и artist.
    /// </summary>
    public sealed class PlaybackInfo
    {
        /// <summary>Играет или на паузе. От этого зависит иконка и поведение кнопки.</summary>
        public bool Playing;

        public string Title = "";
        public string Artist = "";
        public string CoverUrl = "";

        /// <summary>Длительность и позиция — для полосы прогресса в системном плеере.</summary>
        public long DurationMs;
        public long PositionMs;

        /// <summary>Поля не пришли — показывать нечего, но состояние всё равно надо передать.</summary>
        public bool HasTrack
        {
            get { return !string.IsNullOrEmpty(Title); }
        }
    }

    /// <summary>
    /// То, что умеет только платформа, а не Core.
    ///
    /// Ядро принципиально не знает ни про WinForms, ни про Android: иначе один
    /// из двух проектов потянет за собой второй. Всё платформенное приходит
    /// сюда одним интерфейсом, и Desktop/Android реализуют его по-своему.
    /// </summary>
    public interface IPlatformHost
    {
        /// <summary>Имя платформы для app.info: "windows" или "android".</summary>
        string Platform { get; }

        /// <summary>
        /// Открыть ссылку в системном браузере. Обязательно проверять схему:
        /// сюда приходит текст из UI, а он может быть подменён содержимым
        /// чужой страницы. Разрешаем только http/https.
        /// </summary>
        Task OpenUrlAsync(string url, CancellationToken ct);

        /// <summary>
        /// Диалог выбора каталога. Возвращает путь или пустую строку, если
        /// пользователь отменил. Для системного провайдера путь может быть URI.
        /// </summary>
        Task<string> PickFolderAsync(CancellationToken ct);

        /// <summary>Показать каталог в проводнике / файловом менеджере.</summary>
        Task RevealFolderAsync(string path, CancellationToken ct);

        /// <summary>
        /// Музыка начала или перестала играть, и вот что именно играет.
        ///
        /// Нужно только Android: там это foreground-сервис с медиа-уведомлением,
        /// из которого можно ставить паузу и переключать треки, не открывая
        /// приложение. На Windows метод ничего не делает — окно и так живо.
        /// </summary>
        Task SetPlayingAsync(PlaybackInfo info, CancellationToken ct);

        /// <summary>
        /// Есть ли сеть. Нужно, чтобы UI не показывал «нет сети» из-за одной
        /// таймаутной попытки: у mail.ru бывают медленные ответы.
        /// </summary>
        bool IsOnline();

        /// <summary>
        /// Сообщить платформе, какая тема сейчас в интерфейсе: "dark" | "light".
        ///
        /// Зачем: на Android содержимое WebView рисуется ПОД строкой статуса
        /// (edge-to-edge). В светлой теме фон под иконками белый, а иконки
        /// остаются белыми — время и батарея исчезают. Платформа обязана
        /// переключить их на тёмные, а сама она об этом не узнает.
        ///
        /// На Windows метод ничего не делает: там строка заголовка системная.
        /// </summary>
        Task SetThemeAsync(string theme, CancellationToken ct);
    }

    /// <summary>Запись готового файла через системный провайдер вместо файловой системы.</summary>
    public interface IExportProvider
    {
        string DefaultFolder { get; }
        Task<string> ExportAsync(string folder, string[] directories, string name,
            System.IO.Stream source, CancellationToken ct);
    }
}
