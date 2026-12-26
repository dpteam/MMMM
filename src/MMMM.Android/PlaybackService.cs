using System;
using System.Threading;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Media;
using Android.Media.Session;
using Android.OS;
using MMMM.Core.Abstractions;
using Log = MMMM.Core.Storage.Log;

namespace MMMM.Droid
{
    /// <summary>
    /// Foreground-сервис «идёт воспроизведение» с медиа-уведомлением.
    ///
    /// Звук играет WebView, а не этот сервис: дублировать плеер на
    /// MediaPlayer значило бы держать две реализации и расхождение между
    /// ними. Задачи сервиса две:
    ///   1. не дать системе выгрузить процесс, пока человек слушает;
    ///   2. показать в шторке кнопки play/pause, next, prev — чтобы не
    ///      открывать приложение ради паузы.
    ///
    /// Кнопки работают через событие <see cref="Command"/>: сервис не умеет
    /// управлять звуком сам, он только сообщает UI, что нажали, а UI делает
    /// то же, что и по нажатию в интерфейсе. Один путь на оба случая —
    /// поэтому поведение кнопки в шторке и в приложении не разъедется.
    ///
    /// Используется платформенный MediaSession (API 21+), а не
    /// MediaSessionCompat: AndroidX в проекте запрещён, а платформенного
    /// достаточно для шторки, экрана блокировки и кнопок на наушниках.
    /// </summary>
    [Service(
        Exported = false,
        // Сервис должен умирать вместе с задачей — иначе свайп приложения из
        // «недавних» убивает Activity и WebView (звук пропадает), а сервис
        // продолжает жить: в шторке висит уведомление с треком и кнопками,
        // которые уже никуда не ведут, процесс не выгружается и жжёт батарею.
        //
        // Атрибута StopWithTask в биндинге .NET Android нет, поэтому это
        // делает переопределённый OnTaskRemoved ниже.
        ForegroundServiceType = global::Android.Content.PM.ForegroundService.TypeMediaPlayback)]
    public sealed class PlaybackService : Service
    {
        private const string Tag = "MMMM";
        private const int NotificationId = 1001;
        private const string ChannelId = "mmmm.playback";

        // Действия кнопок. Строки стабильны: они же уходят в PendingIntent,
        // и менять их на ходу нельзя — старая нотификация перестанет работать.
        public const string ActionToggle = "xyz.dartpower.mmmm.TOGGLE";
        public const string ActionNext = "xyz.dartpower.mmmm.NEXT";
        public const string ActionPrev = "xyz.dartpower.mmmm.PREV";

        /// <summary>
        /// Нажали кнопку. Слушает MainActivity и передаёт в UI.
        ///
        /// Событие статическое, потому что сервис и Activity живут в одном
        /// процессе, а связывать их через bindService ради трёх команд —
        /// лишний код и лишние состояния.
        /// </summary>
        public static event Action<string> Command;

        private static readonly object Sync = new object();
        private static PlaybackInfo _current = new PlaybackInfo();
        private static PlaybackService _instance;

        private MediaSession _session;
        private bool _foreground;

        /// <summary>
        /// Номер текущего обновления. Растёт на каждом Update: пока обложка
        /// качается, состояние успевает смениться (следующий трек, пауза),
        /// и устаревший результат не должен перебить свежее уведомление.
        /// </summary>
        private int _version;

        public override IBinder OnBind(Intent intent)
        {
            return null;
        }

        public override void OnCreate()
        {
            base.OnCreate();

            _instance = this;

            CreateChannel();
            CreateSession();

            // Update() вызывается ДО старта сервиса (сначала UI сообщает
            // состояние, потом AndroidHost поднимает сервис), и в тот
            // момент экземпляра ещё нет — обложку загружать было некому.
            // Догоняем здесь: уведомление уже можно показать, а картинка
            // подтянется следом.
            PlaybackInfo info = Snapshot();
            if (info.HasTrack) ApplyUpdateAsync();
        }

        public override StartCommandResult OnStartCommand(Intent intent, StartCommandFlags flags, int startId)
        {
            // intent == null — сервис перезапустила система после того, как
            // процесс выгрузили. Звук живёт в WebView, а его больше нет:
            // показывать уведомление не о чем. Сразу выходим, иначе в шторке
            // висит «MMMM играет музыку» без трека и с мёртвыми кнопками.
            if (intent == null)
            {
                Log.Info(Tag, "перезапуск без UI — останавливаюсь");
                StopSelf();
                return StartCommandResult.NotSticky;
            }

            string action = intent.Action ?? "";

            EnsureForeground();

            // Нажатие кнопки: сообщаем UI и НЕ трогаем состояние сами —
            // настоящим состоянием владеет плеер в WebView, он и пришлёт
            // обновление через player.setPlaying.
            if (action == ActionToggle || action == ActionNext || action == ActionPrev)
            {
                Raise(action);
                return StartCommandResult.NotSticky;
            }

            // NotSticky, а не Sticky: воспроизведение не переживает смерть
            // процесса, значит и сервис перезапускать незачем.
            return StartCommandResult.NotSticky;
        }

        /// <summary>
        /// Задачу убрали из «недавних» — гасим всё.
        ///
        /// Дублирует StopWithTask, но работает и там, где атрибут
        /// игнорируется прошивкой.
        /// </summary>
        public override void OnTaskRemoved(Intent rootIntent)
        {
            Log.Info(Tag, "задача закрыта — останавливаюсь");
            StopSelf();
            base.OnTaskRemoved(rootIntent);
        }

        private void Raise(string action)
        {
            string name = action == ActionToggle ? "toggle"
                : action == ActionNext ? "next"
                : action == ActionPrev ? "prev" : action;

            Action<string> handler = Command;
            if (handler == null)
            {
                // Приложение могло быть выгружено: команду выполнять некому.
                // Ничего не делаем — сервис живёт до явной остановки.
                Log.Debug(Tag, "медиа-кнопка без подписчика: " + name);
                return;
            }

            try
            {
                handler(name);
                Log.Debug(Tag, "медиа-кнопка: " + name);
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, "медиа-кнопка: " + ex.Message);
            }
        }

        /// <summary>
        /// Обновить уведомление и состояние сессии. Вызывается из UI при
        /// каждом play/pause и смене трека.
        /// </summary>
        public static void Update(PlaybackInfo info)
        {
            if (info == null) return;

            lock (Sync)
            {
                _current = info;
            }

            PlaybackService instance = _instance;
            if (instance == null) return;

            instance.ApplyUpdateAsync();
        }

        /// <summary>
        /// Показать текущее состояние сразу, а обложку — когда догрузится.
        ///
        /// async void здесь осознанно: это обработчик события сервиса, а не
        /// метод, у которого кто-то ждёт результат. Блокировать нельзя —
        /// Update приходит и с UI-потока, и с потока моста; любой
        /// GetAwaiter().GetResult() там подвесил бы интерфейс на время
        /// сетевого запроса.
        ///
        /// Первый звук не должен ждать картинку: сначала показываем
        /// уведомление с тем, что уже в кэше (возможно, ни с чем), потом
        /// после загрузки обновляем его повторно.
        /// </summary>
        private async void ApplyUpdateAsync()
        {
            int version = Interlocked.Increment(ref _version);

            try
            {
                EnsureForeground();

                // Первый проход — синхронно и без сети.
                ApplyNow();

                PlaybackInfo info = Snapshot();
                if (!info.HasTrack || string.IsNullOrEmpty(info.CoverUrl)) return;

                // Обложка уже была в кэше — её показал первый проход,
                // второй Notify ничего не изменит.
                if (CoverLoader.TryGetCached(info.CoverUrl) != null) return;

                Bitmap cover = await CoverLoader
                    .GetAsync(info.CoverUrl, CancellationToken.None)
                    .ConfigureAwait(false);

                if (cover == null) return;

                // Пока качали, пришло более свежее состояние. Его покажет
                // свой вызов ApplyUpdateAsync, а наш результат уже устарел.
                if (Volatile.Read(ref _version) != version) return;

                ApplyNow();
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, "notify: " + ex.Message);
            }
        }

        /// <summary>
        /// Построить уведомление и состояние сессии по текущему снимку.
        /// Обложка берётся только из кэша: сеть — в <see cref="ApplyUpdateAsync"/>.
        /// </summary>
        private void ApplyNow()
        {
            PlaybackInfo info = Snapshot();
            Bitmap cover = info.HasTrack ? CoverLoader.TryGetCached(info.CoverUrl) : null;

            if (_foreground)
            {
                var manager = (NotificationManager)GetSystemService(NotificationService);
                manager?.Notify(NotificationId, BuildNotification(info, cover));
            }

            UpdateSession(info, cover);
        }

        private static PlaybackInfo Snapshot()
        {
            lock (Sync)
            {
                return _current;
            }
        }

        private void EnsureForeground()
        {
            if (_foreground) return;

            try
            {
                StartForeground(NotificationId, BuildNotification());
                _foreground = true;
            }
            catch (Exception ex)
            {
                // Без разрешения FOREGROUND_SERVICE_MEDIA_PLAYBACK (API 34+)
                // сервис не станет foreground. Музыка всё равно играет,
                // пока приложение на экране — это лучше, чем падение.
                Log.Warn(Tag, "foreground: " + ex.Message);
            }
        }

        private void CreateChannel()
        {
            if (Build.VERSION.SdkInt < BuildVersionCodes.O) return;

            var manager = (NotificationManager)GetSystemService(NotificationService);
            if (manager == null) return;

            if (manager.GetNotificationChannel(ChannelId) != null) return;

            var channel = new NotificationChannel(
                ChannelId,
                GetString(Resource.String.notification_channel_playback),
                NotificationImportance.Low)
            {
                Description = GetString(Resource.String.notification_channel_playback_desc)
            };

            // Без звука и вибрации: это не событие, а постоянный индикатор.
            channel.SetSound(null, null);
            channel.EnableVibration(false);
            channel.SetShowBadge(false);
            channel.LockscreenVisibility = NotificationVisibility.Public;

            manager.CreateNotificationChannel(channel);
        }

        private void CreateSession()
        {
            try
            {
                _session = new MediaSession(this, "MMMM");
                _session.SetFlags(MediaSessionFlags.HandlesMediaButtons | MediaSessionFlags.HandlesTransportControls);

                // Без SessionActivity тап по виджету на экране блокировки
                // ничего не открывает: система не знает, какое приложение
                // показывать. На Samsung это выглядит как «плеер есть, но
                // мёртвый».
                var open = new Intent(this, typeof(MainActivity));
                open.AddFlags(ActivityFlags.SingleTop);

                _session.SetSessionActivity(
                    PendingIntent.GetActivity(
                        this, 20, open,
                        PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable));

                _session.SetCallback(new SessionCallback(this));
                _session.Active = true;
            }
            catch (Exception ex)
            {
                // Сессия нужна только для кнопок на экране блокировки и
                // наушниках. Без неё уведомление всё равно работает.
                Log.Warn(Tag, "media session: " + ex.Message);
            }
        }

        private sealed class SessionCallback : MediaSession.Callback
        {
            private readonly PlaybackService _service;

            public SessionCallback(PlaybackService service)
            {
                _service = service;
            }

            public override void OnPlay()
            {
                _service.Raise("play");
            }

            public override void OnPause()
            {
                _service.Raise("pause");
            }

            public override void OnSkipToNext()
            {
                _service.Raise(ActionNext);
            }

            public override void OnSkipToPrevious()
            {
                _service.Raise(ActionPrev);
            }
        }

        private void UpdateSession(PlaybackInfo info, Bitmap cover)
        {
            if (_session == null) return;

            try
            {
                var metadataBuilder = new MediaMetadata.Builder()
                    .PutString(MediaMetadata.MetadataKeyTitle, info.Title ?? "")
                    .PutString(MediaMetadata.MetadataKeyArtist, info.Artist ?? "");

                // Нулевую длительность не передаём вовсе: с ней развёрнутый
                // медиа-макет рисует полосу прогресса длиной 0 и выглядит
                // сломанным. Пусть лучше полосы не будет, пока плеер не
                // узнал реальную длительность из audio.duration.
                long durationMs = info.DurationMs;
                if (durationMs > 0)
                {
                    metadataBuilder.PutLong(MediaMetadata.MetadataKeyDuration, durationMs);
                }

                if (cover != null)
                {
                    // Именно Bitmap, а не только URI: экран блокировки и
                    // системный плеер берут обложку отсюда, а часть прошивок
                    // (в т.ч. Infinix/XOS) по URI сама ничего не грузит и
                    // показывает пустой квадрат.
                    metadataBuilder.PutBitmap(MediaMetadata.MetadataKeyArt, cover);

                    // Некоторые прошивки предпочитают URI — пусть будет и он.
                    if (!string.IsNullOrEmpty(info.CoverUrl))
                    {
                        metadataBuilder.PutString(
                            MediaMetadata.MetadataKeyAlbumArtUri, info.CoverUrl);
                    }
                }

                _session.SetMetadata(metadataBuilder.Build());

                long actions =
                    PlaybackState.ActionPlay |
                    PlaybackState.ActionPause |
                    PlaybackState.ActionPlayPause |
                    PlaybackState.ActionSkipToNext |
                    PlaybackState.ActionSkipToPrevious;

                var state = new PlaybackState.Builder()
                    .SetActions(actions)
                    .SetState(
                        info.Playing ? PlaybackStateCode.Playing : PlaybackStateCode.Paused,
                        Math.Max(0, info.PositionMs),
                        info.Playing ? 1f : 0f)
                    .Build();

                _session.SetPlaybackState(state);
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, "session state: " + ex.Message);
            }
        }

        private Notification BuildNotification()
        {
            PlaybackInfo info = Snapshot();
            Bitmap cover = info.HasTrack ? CoverLoader.TryGetCached(info.CoverUrl) : null;

            return BuildNotification(info, cover);
        }

        private Notification BuildNotification(PlaybackInfo info, Bitmap cover)
        {
            // Конструктор с channelId появился только в API 26, а minSdk у
            // проекта — 24. На Android 7 вызов бросал NoSuchMethodError,
            // EnsureForeground ловил его и оставлял _foreground = false:
            // медиа-уведомления не было вообще, ни кнопок, ни шторки.
            Notification.Builder builder = OperatingSystem.IsAndroidVersionAtLeast(26)
                ? new Notification.Builder(this, ChannelId)
                : new Notification.Builder(this).SetPriority((int)NotificationPriority.Low);

            builder
                .SetContentTitle(info.HasTrack ? info.Title : GetString(Resource.String.notification_playing))
                .SetContentText(info.HasTrack ? (info.Artist ?? "") : "")
                // Маленькая иконка — только силуэт. Полноцветный логотип
                // система заливает белым по маске, и в шапке карточки
                // получается пустой белый квадрат (ровно он и был виден).
                // Монохромный M — та же маска, но читаемая.
                .SetSmallIcon(Resource.Mipmap.appicon_monochrome)
                // Категория транспорта — не украшение: без неё система на
                // развёрнутом виде берёт обычный макет вместо медиа-макета,
                // и карточка выглядит криво. MediaStyle подставляет её сам,
                // но явно надёжнее.
                .SetCategory(Notification.CategoryTransport)
                // Без этого каждый Notify считается НОВЫМ уведомлением:
                // система сбрасывает развёрнутое состояние и перерисовывает
                // карточку — то самое «развернул и сломалось». Обложка и
                // позиция обновляются часто, так что флаг обязателен.
                .SetOnlyAlertOnce(true)
                // Постоянное, пока есть трек: на паузе смахиваемое
                // уведомление система рисует другим макетом, и при
                // разворачивании карточка прыгает. Медиа-плеер должен
                // висеть в шторке, чтобы можно было вернуться и нажать play.
                .SetOngoing(info.HasTrack)
                .SetShowWhen(false)
                .SetVisibility(NotificationVisibility.Public)
                .SetContentIntent(OpenAppIntent())
                .AddAction(Action(Resource.Drawable.ic_prev, "Назад", ActionPrev, 11))
                .AddAction(info.Playing
                    ? Action(Resource.Drawable.ic_pause, "Пауза", ActionToggle, 12)
                    : Action(Resource.Drawable.ic_play, "Играть", ActionToggle, 13))
                .AddAction(Action(Resource.Drawable.ic_next, "Вперёд", ActionNext, 14));

            // Large icon — то, что рисуется слева в шторке и на экране
            // блокировки. Без него система показывает пустой белый квадрат,
            // и плеер выглядит недоделанным. null сюда передавать нельзя:
            // SetLargeIcon(null) даёт ровно тот же пустой квадрат, поэтому
            // при отсутствии обложки строку просто не вызываем.
            if (cover != null)
            {
                builder.SetLargeIcon(cover);
            }

            // Кнопки в компактном виде — то, что видно в свёрнутой шторке.
            //
            // SetMediaSession(токен) — ОБЯЗАТЕЛЕН, и это не косметика:
            // без него система не считает уведомление медиа-плеером, и на
            // экране блокировки (а на Samsung — и в шторке) не появляется
            // ни виджет плеера, ни управление. Именно из-за отсутствия этой
            // строки плеер был только в приложении.
            var style = new Notification.MediaStyle().SetShowActionsInCompactView(0, 1, 2);

            if (_session != null)
            {
                try
                {
                    style.SetMediaSession(_session.SessionToken);
                }
                catch (Exception ex)
                {
                    Log.Warn(Tag, "media style token: " + ex.Message);
                }
            }

            builder.SetStyle(style);

            return builder.Build();
        }

        /// <summary>
        /// Тап по уведомлению открывает приложение напрямую.
        ///
        /// Почему не через сервис: с Android 10 фоновому сервису запрещено
        /// запускать Activity, и StartActivity молча игнорируется — тап по
        /// плееру в шторке ничего не делал. PendingIntent.GetActivity такого
        /// ограничения не имеет: систему просит сама система уведомлений.
        /// </summary>
        private PendingIntent OpenAppIntent()
        {
            var open = new Intent(this, typeof(MainActivity));
            open.AddFlags(ActivityFlags.SingleTop);

            return PendingIntent.GetActivity(
                this, 10, open,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
        }

        private PendingIntent Pending(string action, int requestCode)
        {
            var intent = new Intent(this, typeof(PlaybackService));
            intent.SetAction(action);

            return PendingIntent.GetService(
                this, requestCode, intent,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
        }

        private Notification.Action Action(int icon, string title, string action, int requestCode)
        {
            return new Notification.Action.Builder(
                global::Android.Graphics.Drawables.Icon.CreateWithResource(this, icon),
                title,
                Pending(action, requestCode)).Build();
        }

        public override void OnDestroy()
        {
            if (ReferenceEquals(_instance, this)) _instance = null;
            Interlocked.Increment(ref _version);
            _foreground = false;
            StopForeground(StopForegroundFlags.Remove);

            try
            {
                if (_session != null)
                {
                    _session.Active = false;
                    _session.Release();
                    _session = null;
                }
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, "session release: " + ex.Message);
            }

            Log.Info(Tag, "foreground: остановлен");
            base.OnDestroy();
        }
    }
}
