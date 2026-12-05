using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Net;
using Android.OS;
using Android.Views;
using MMMM.Core.Abstractions;
using MMMM.Core.Ipc;
using MMMM.Core.Storage;
using Log = MMMM.Core.Storage.Log;

namespace MMMM.Droid
{
    /// <summary>
    /// Платформенные действия Android.
    ///
    /// Проверка сети здесь честная, через ConnectivityManager: на телефоне
    /// это дешевле и точнее, чем пробный HTTP-запрос (который ещё и жрёт
    /// батарею и трафик).
    /// </summary>
    public sealed class AndroidHost : IPlatformHost
    {
        private const string Tag = "MMMM";

        private readonly Activity _activity;

        public AndroidHost(Activity activity)
        {
            _activity = activity;
        }

        public string Platform
        {
            get { return "android"; }
        }

        public Task OpenUrlAsync(string url, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(url))
                throw new ArgumentException("Пустой URL", nameof(url));

            if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                && !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Разрешены только ссылки http/https");
            }

            var intent = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(url));
            intent.AddFlags(ActivityFlags.NewTask);
            _activity.StartActivity(intent);

            return Task.CompletedTask;
        }

        /// <summary>
        /// На Android «выбрать любой каталог» требует SAF с постоянным
        /// разрешением и отдельным диалогом — это отдельная задача.
        ///
        /// Но молчать нельзя: раньше метод возвращал пустую строку, UI на неё
        /// никак не реагировал, и кнопка выглядела сломанной. Теперь бросаем
        /// понятную ошибку — UI покажет её текстом по коду.
        /// </summary>
        public Task<string> PickFolderAsync(CancellationToken ct)
        {
            throw new MusicApiException(
                BridgeContract.ErrorCodes.Unavailable,
                "На Android скачанное хранится во внутренней памяти приложения; выбор папки появится позже");
        }

        public Task RevealFolderAsync(string path, CancellationToken ct)
        {
            // Показать можно только внутренний каталог приложения, а его
            // системный файловый менеджер не открывает (нужен FileProvider).
            // Честнее сказать об этом, чем открыть корень памяти, где
            // скачанного нет.
            throw new MusicApiException(
                BridgeContract.ErrorCodes.Unavailable,
                "Скачанное лежит во внутренней памяти приложения и не открывается файловым менеджером");
        }

        /// <summary>
        /// Переключить цвет иконок в строке статуса и навигации.
        ///
        /// Зачем: WebView рисуется под строкой статуса (edge-to-edge), поэтому
        /// в светлой теме фон под иконками белый. Иконки по умолчанию светлые —
        /// время и батарея исчезают. Тема живёт в CSS, платформа про неё не
        /// знает, поэтому UI сообщает её командой app.theme.
        /// </summary>
        public Task SetThemeAsync(string theme, CancellationToken ct)
        {
            bool light = string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase);

            try
            {
                _activity.RunOnUiThread(() =>
                {
                    try
                    {
                        var window = _activity.Window;
                        if (window == null) return;

                        if (Build.VERSION.SdkInt >= BuildVersionCodes.R)
                        {
                            // API 30+: современный контроллер. Аргумент true =
                            // «тёмные иконки на светлом фоне».
                            var controller = window.InsetsController;
                            if (controller != null)
                            {
                                controller.SetSystemBarsAppearance(
                                    light ? (int)WindowInsetsControllerAppearance.LightStatusBars : 0,
                                    (int)WindowInsetsControllerAppearance.LightStatusBars);
                            }
                        }
                        else
                        {
                            // API 24..29: старый путь через SystemUiVisibility.
                            // SystemUiFlags — типизированный вариант того же
                            // свойства; не даёт предупреждения об устаревшем enum.
                            var decor = window.DecorView;
                            if (decor == null) return;

                            SystemUiFlags flags = decor.SystemUiFlags;

                            if (light)
                            {
                                flags |= SystemUiFlags.LightStatusBar;
                                if (Build.VERSION.SdkInt >= BuildVersionCodes.O) flags |= SystemUiFlags.LightNavigationBar;
                            }
                            else
                            {
                                flags &= ~SystemUiFlags.LightStatusBar;
                                flags &= ~SystemUiFlags.LightNavigationBar;
                            }

                            decor.SystemUiFlags = flags;
                        }

                        // Цвет фона под полосами — тот же, что у страницы, иначе
                        // на стыке видна полоска чужого оттенка.
                        window.SetStatusBarColor(global::Android.Graphics.Color.ParseColor(
                            light ? "#F6F7FB" : "#0E1116"));
                        window.SetNavigationBarColor(global::Android.Graphics.Color.ParseColor(
                            light ? "#F6F7FB" : "#0E1116"));
                    }
                    catch (Exception ex)
                    {
                        Log.Warn(Tag, "тема строки статуса: " + ex.Message);
                    }
                });
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, "тема строки статуса: " + ex.Message);
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// Запустить, остановить или обновить медиа-уведомление.
        ///
        /// Три случая:
        ///   * играет и сервис не запущен — поднять;
        ///   * играет и уже запущен — обновить заголовок и кнопки;
        ///   * пауза — сервис НЕ останавливаем сразу: иначе шторка исчезнет
        ///     и вернуть трек из неё будет нельзя. Он живёт, пока играет
        ///     хоть что-то; остановка — отдельным решением ниже.
        /// </summary>
        public Task SetPlayingAsync(PlaybackInfo info, CancellationToken ct)
        {
            try
            {
                if (info == null) info = new PlaybackInfo();

                PlaybackService.Update(info);

                var intent = new Intent(_activity, typeof(PlaybackService));

                if (info.Playing)
                {
                    if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
                        _activity.StartForegroundService(intent);
                    else
                        _activity.StartService(intent);
                }
                else if (info.HasTrack)
                {
                    // Пауза: оставляем уведомление с кнопкой «играть».
                    // Сервис уже foreground, повторный start только обновит
                    // его состояние — это дешевле, чем останавливать и
                    // поднимать заново (и не мигает шторкой).
                    if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
                        _activity.StartForegroundService(intent);
                    else
                        _activity.StartService(intent);
                }
                else
                {
                    // Трека нет вовсе (плеер остановлен) — убираем шторку.
                    _activity.StopService(intent);
                }
            }
            catch (Exception ex)
            {
                // На API 34 без разрешения FOREGROUND_SERVICE_MEDIA_PLAYBACK
                // старт бросит SecurityException. Музыка при этом играет,
                // пока приложение на экране, — это лучше, чем падение.
                Log.Warn(Tag, "playback service: " + ex.Message);
            }

            return Task.CompletedTask;
        }

        public bool IsOnline()
        {
            try
            {
                var manager = (ConnectivityManager)_activity.GetSystemService(Context.ConnectivityService);
                if (manager == null) return true;

                Network network = manager.ActiveNetwork;
                if (network == null) return false;

                NetworkCapabilities caps = manager.GetNetworkCapabilities(network);
                if (caps == null) return false;

                return caps.HasCapability(NetCapability.Internet);
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, "online: " + ex.Message);

                // Не смогли определить — считаем, что сеть есть: лучше
                // попробовать и показать ошибку сети, чем врать «офлайн».
                return true;
            }
        }
    }
}