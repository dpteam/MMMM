using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Net;
using Android.OS;
using MMMM.Core.Abstractions;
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
        private readonly HttpClient _probe =
            new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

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
        /// разрешением и отдельным диалогом. Это отдельная задача; пока
        /// возвращаем пустую строку, и UI честно оставляет каталог по
        /// умолчанию вместо того, чтобы делать вид, что выбор сработал.
        /// </summary>
        public Task<string> PickFolderAsync(CancellationToken ct)
        {
            Log.Info(Tag, "выбор каталога на Android не поддерживается, используется каталог приложения");
            return Task.FromResult("");
        }

        public Task RevealFolderAsync(string path, CancellationToken ct)
        {
            // Показать папку можно только через файловый менеджер, а его
            // может не быть. Открываем приложение «Файлы» на нашем каталоге,
            // а если не вышло — молчим: это не критичная операция.
            try
            {
                var intent = new Intent(Intent.ActionView);
                intent.SetDataAndType(global::Android.Net.Uri.Parse("content://com.android.externalstorage.documents/root/primary"), "*/*");
                intent.AddFlags(ActivityFlags.NewTask);
                _activity.StartActivity(intent);
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, "reveal: " + ex.Message);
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