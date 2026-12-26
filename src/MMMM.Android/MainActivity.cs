using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Android.Webkit;
using Android.Widget;
using MMMM.Core;
using MMMM.Core.Abstractions;
using MMMM.Core.Storage;
using Log = MMMM.Core.Storage.Log;

namespace MMMM.Droid
{
    /// <summary>
    /// Единственный экран приложения: WebView во весь экран.
    ///
    /// Activity здесь — тонкая оболочка. Всё, что видно, рисует общий web\,
    /// поэтому интерфейс совпадает с Windows до пикселя, и правки не нужно
    /// делать дважды.
    ///
    /// Почему не AndroidX Activity: без него меньше зависимостей и меньше
    /// поводов «на телефоне не собирается». Обычной Activity хватает.
    /// </summary>
    [Activity(
#if MMMM_PREVIEW
        Label = "MMMM Preview",
#else
        Label = "@string/app_name",
#endif
        MainLauncher = true,
        Exported = true,
        LaunchMode = LaunchMode.SingleTask,
        // Тема задаётся ЗДЕСЬ, а не в манифесте: манифест больше не
        // объявляет активность вообще (иначе получались две записи и два
        // ярлыка на рабочем столе).
        Theme = "@style/MmmmTheme",
        // Name НЕ задаётся намеренно.
        //
        // Явное Name = "MMMM.Android.MainActivity" давало Java-класс с
        // пакетом в верхнем регистре, и .NET Android не регистрировал для
        // него managed-тип: приложение падало на старте с
        // UnsatisfiedLinkError «No implementation found for
        // n_onCreate». С автоматическим именем (crc64...MainActivity)
        // регистрация идёт штатным путём, который и тестируется в SDK.
        ConfigurationChanges =
            ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout |
            ConfigChanges.KeyboardHidden | ConfigChanges.UiMode | ConfigChanges.Density |
            ConfigChanges.SmallestScreenSize)]
    public sealed class MainActivity : Activity
    {
        private const string Tag = "MMMM";

        /// <summary>
        /// Тот же origin, что у Windows-версии. Так пути внутри index.html
        /// (/css/app.css, /js/app.js) работают одинаково на обеих платформах
        /// без единой правки в вёрстке.
        /// </summary>
        public const string VirtualHost = "https://mmmm.local";

        private WebView _web;
        private AppServices _services;
        private AndroidHost _host;

        /// <summary>Подписка на статическое Log.Line. Снимается в OnDestroy.</summary>
        private Action<string> _logSink;

        protected override void OnCreate(Bundle savedInstanceState)
        {
            base.OnCreate(savedInstanceState);

            // Наш журнал — в logcat.
            //
            // Без этого на телефоне не видно НИЧЕГО: Log пишет только в
            // файл, а файл в Release-сборке недоступен (run-as работает
            // лишь для debuggable). Именно так чёрный экран превращается в
            // «непонятно, что сломалось» — грабля, знакомая по AutoZapret.
            // Делегат хранится в поле: подписка на СТАТИЧЕСКОЕ событие обязана
            // быть парной. Раньше был лямбда-литерал, снять его в OnDestroy
            // невозможно, и при каждом пересоздании Activity (смена языка,
            // «не хранить активности») каждая строка журнала уходила в logcat
            // ещё раз — диагностика превращалась в шум.
            _logSink = line =>
            {
                try
                {
                    global::Android.Util.Log.Info(Tag, line);
                }
                catch (Exception)
                {
                    // logcat может быть недоступен — не повод падать.
                }
            };

            Log.Line += _logSink;

            Log.Info(Tag, "onCreate");

            // Кнопки в шторке → в UI.
            //
            // Сервис не умеет управлять звуком: звук в WebView. Поэтому
            // нажатие приходит сюда, а отсюда — в страницу тем же путём,
            // что и остальные события.
            PlaybackService.Command -= OnPlayerCommand;
            PlaybackService.Command += OnPlayerCommand;

            RequestNotificationPermission();

            try
            {
                _host = new AndroidHost(this);
                _services = new AppServices(_host);
            }
            catch (Exception ex)
            {
                Log.Error(Tag, "init: " + ex.Message);
                ShowFatal("Не удалось запустить MMMM.\r\n\r\n" + ex.Message);
                return;
            }

            // Если запуск не удался, плеер повторит попытку при первом воспроизведении.
            try
            {
                _services.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, "медиа-сервер не поднялся: " + ex.Message);
            }

            BuildWebView();
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
            {
                _back = new BackCallback(this);
                OnBackInvokedDispatcher.RegisterOnBackInvokedCallback(0, _back);
            }
        }

        private void BuildWebView()
        {
            _web = new WebView(this);
            _web.SetBackgroundColor(global::Android.Graphics.Color.ParseColor("#0E1116"));

            WebSettings settings = _web.Settings;
            settings.JavaScriptEnabled = true;
            settings.DomStorageEnabled = true;
            settings.DatabaseEnabled = true;
            settings.MediaPlaybackRequiresUserGesture = false;
            settings.AllowFileAccess = false;
            settings.AllowContentAccess = false;
            settings.SetSupportZoom(false);
            settings.BuiltInZoomControls = false;
            settings.LoadWithOverviewMode = false;
            settings.UseWideViewPort = false;

            // Без этого WebView на Android не отдаёт Range для аудио и не
            // умеет нормально тянуть длинные mp3 с перемоткой.
            //
            // SetRenderPriority помечен deprecated с API 18 и на современных
            // версиях ничего не делает — убрано осознанно, чтобы не тащить
            // предупреждение. Аппаратное ускорение включается в манифесте
            // (android:hardwareAccelerated), этого достаточно.

            _web.SetWebViewClient(new AssetWebViewClient(this));
            _web.SetWebChromeClient(new ConsoleChromeClient());

            // Мост: JS вызывает window.MMMM.postMessage(json).
            var bridge = new AndroidBridge(this, _services.Dispatcher, _web);
            _web.AddJavascriptInterface(bridge, "MMMM");

            _web.LoadUrl(VirtualHost + "/index.html");

            SetContentView(_web);

            // Отступы системных панелей → в CSS.
            //
            // Android 15+ рисует приложение под статус-баром и навигационной
            // панелью (edge-to-edge обязателен для targetSdk 35+). Без этого
            // часы и батарея оказываются поверх шапки — ровно то, что видно
            // на Samsung.
            _web.SetOnApplyWindowInsetsListener(new InsetsListener(this));
        }

        /// <summary>
        /// Сообщает странице высоту статус-бара и навигационной панели.
        ///
        /// Через CSS-переменные, а не через padding на самом WebView: тогда
        /// фон шапки и плеера уходит под системные панели и интерфейс
        /// выглядит цельным, а контент остаётся в безопасной зоне.
        /// </summary>
        private sealed class InsetsListener : Java.Lang.Object, Android.Views.View.IOnApplyWindowInsetsListener
        {
            private readonly MainActivity _activity;

            public InsetsListener(MainActivity activity)
            {
                _activity = activity;
            }

            public WindowInsets OnApplyWindowInsets(Android.Views.View view, WindowInsets insets)
            {
                int top = 0, bottom = 0, left = 0, right = 0;

                try
                {
                    if (OperatingSystem.IsAndroidVersionAtLeast(30))
                    {
                        // API 30+: типизированные вставки. Именно они дают
                        // правильные значения при вырезе в экране и при
                        // жестовой навигации.
                        var bars = insets.GetInsets(WindowInsets.Type.StatusBars());
                        var nav = insets.GetInsets(WindowInsets.Type.NavigationBars());

                        top = bars.Top;
                        bottom = nav.Bottom;
                        left = Math.Max(bars.Left, nav.Left);
                        right = Math.Max(bars.Right, nav.Right);
                    }
                    else
                    {
                        // API 24..29: старый API. Устарел, но других нет.
                        top = insets.SystemWindowInsetTop;
                        bottom = insets.SystemWindowInsetBottom;
                        left = insets.SystemWindowInsetLeft;
                        right = insets.SystemWindowInsetRight;
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn(Tag, "insets: " + ex.Message);
                }

                _activity.ApplyInsets(top, bottom, left, right);

                return view.OnApplyWindowInsets(insets);
            }
        }

        /// <summary>
        /// Записать отступы в CSS.
        ///
        /// Значения запоминаются в полях: страница загружается асинхронно, и
        /// первый вызов слушателя почти всегда приходит ДО того, как WebView
        /// выполнит хоть строку нашего скрипта. Если бы мы просто дёрнули JS
        /// один раз, отступы потерялись бы, и шапка осталась бы под
        /// статус-баром — ровно это и было видно на Samsung.
        /// Поэтому после onPageFinished вызывается <see cref="ReapplyInsets"/>,
        /// который повторяет те же значения уже на живой странице.
        /// </summary>
        public void ApplyInsets(int top, int bottom, int left, int right)
        {
            _insetTop = top;
            _insetBottom = bottom;
            _insetLeft = left;
            _insetRight = right;

            PushInsets();
        }

        /// <summary>Повторно отправить отступы в уже загруженную страницу.</summary>
        public void ReapplyInsets()
        {
            PushInsets();
        }

        private void PushInsets()
        {
            // Плотность: WindowInsets приходят в пикселях, а CSS живёт в
            // независимых пикселях. Без деления на плотность на экране 3x
            // отступ был бы втрое больше нужного.
            float density = Resources?.DisplayMetrics?.Density ?? 1f;
            if (density <= 0f) density = 1f;

            try
            {
                RunOnUiThread(() =>
                {
                    try
                    {
                        // Свойства ставим по одному: строка с «;» внутри
                        // setProperty не разбирается, а собирать её в один
                        // вызов — значит получить молча неработающий CSS.
                        SetCssVar("--inset-top", _insetTop / density);
                        SetCssVar("--inset-bottom", _insetBottom / density);
                        SetCssVar("--inset-left", _insetLeft / density);
                        SetCssVar("--inset-right", _insetRight / density);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn(Tag, "apply insets: " + ex.Message);
                    }
                });
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, "apply insets: " + ex.Message);
            }
        }

        private int _insetTop;
        private int _insetBottom;
        private int _insetLeft;
        private int _insetRight;

        private void SetCssVar(string name, float value)
        {
            string text = value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

            _web.EvaluateJavascript(
                "if (document.documentElement) document.documentElement.style.setProperty('" + name + "','" + text + "px');", null);
        }

        /// <summary>
        /// Нажали кнопку в шторке. Передаём в страницу событием, а не вызовом:
        /// страница сама решит, что делать, — точно так же, как если бы
        /// человек нажал ту же кнопку в интерфейсе.
        /// </summary>
        private void OnPlayerCommand(string action)
        {
            if (string.IsNullOrEmpty(action)) return;

            try
            {
                string json = "{\"event\":\"" + MMMM.Core.Ipc.BridgeContract.Events.PlayerCommand +
                              "\",\"data\":{\"action\":" +
                              System.Text.Json.JsonSerializer.Serialize(action) + "}}";

                PostEvent(json);
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, "player command: " + ex.Message);
            }
        }

        /// <summary>
        /// Разрешение на уведомления (API 33+).
        ///
        /// После отказа не повторяем системный запрос при каждом старте.
        /// </summary>
        private void RequestNotificationPermission()
        {
            try
            {
                if (Build.VERSION.SdkInt < BuildVersionCodes.Tiramisu) return;

                if (CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications)
                    == global::Android.Content.PM.Permission.Granted)
                    return;

                var prefs = GetPreferences(FileCreationMode.Private);
                if (prefs.GetBoolean("notificationsAsked", false)) return;
                RequestPermissions(
                    new[] { global::Android.Manifest.Permission.PostNotifications },
                    NotificationRequestCode);
                prefs.Edit().PutBoolean("notificationsAsked", true).Apply();
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, "notification permission: " + ex.Message);
            }
        }

        private const int NotificationRequestCode = 42;
        private const int FolderRequestCode = 43;
        private TaskCompletionSource<string> _folderRequest;

        internal async Task<string> PickFolderAsync(CancellationToken ct)
        {
            var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            RunOnUiThread(() =>
            {
                if (IsFinishing || IsDestroyed || ct.IsCancellationRequested || _folderRequest != null)
                {
                    pending.TrySetResult("");
                    return;
                }
                _folderRequest = pending;
                try
                {
                    using var intent = new Intent(Intent.ActionOpenDocumentTree);
                    intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission |
                        ActivityFlags.GrantPersistableUriPermission | ActivityFlags.GrantPrefixUriPermission);
                    StartActivityForResult(intent, FolderRequestCode);
                }
                catch (Exception ex)
                {
                    _folderRequest = null;
                    pending.TrySetException(new MusicApiException(Core.Ipc.BridgeContract.ErrorCodes.Unavailable,
                        "Нет системного диалога папок", ex));
                }
            });
            return await pending.Task.WaitAsync(ct).ConfigureAwait(false);
        }

        protected override void OnActivityResult(int requestCode, Result resultCode, Intent data)
        {
            base.OnActivityResult(requestCode, resultCode, data);
            if (requestCode != FolderRequestCode || _folderRequest == null) return;
            var pending = _folderRequest;
            _folderRequest = null;
            var uri = data?.Data;
            if (resultCode != Result.Ok || uri == null)
            {
                pending.TrySetResult("");
                return;
            }
            try
            {
                const ActivityFlags grants = ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission;
                if ((data.Flags & grants) != grants) throw new UnauthorizedAccessException();
                ContentResolver.TakePersistableUriPermission(uri, grants);
                pending.TrySetResult(uri.ToString());
            }
            catch (Exception ex) { pending.TrySetException(new UnauthorizedAccessException("Нет доступа к папке", ex)); }
        }

        /// <summary>
        /// Отправить событие в JS. Вызывается из любого потока.
        ///
        /// Аргумент кодируется как JSON-строка, а не склеивается вручную:
        /// иначе одна кавычка в названии трека ломает скрипт, и UI
        /// перестаёт получать события вообще.
        /// </summary>
        public void PostEvent(string json)
        {
            if (_web == null || string.IsNullOrEmpty(json)) return;

            try
            {
                string literal = System.Text.Json.JsonSerializer.Serialize(json);

                RunOnUiThread(() =>
                {
                    try
                    {
                        _web.EvaluateJavascript("window.__mmmmEvent(" + literal + ");", null);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn(Tag, "event: " + ex.Message);
                    }
                });
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, "event encode: " + ex.Message);
            }
        }

        private void ShowFatal(string message)
        {
            var text = new TextView(this)
            {
                Text = message,
                TextSize = 14f
            };

            text.SetPadding(48, 96, 48, 48);
            text.SetTextColor(global::Android.Graphics.Color.ParseColor("#FF6B6B"));

            SetContentView(text);
        }

        // При targetSdk 36 Android 16 больше не вызывает старый OnBackPressed.
        private BackCallback _back;
        private sealed class BackCallback : Java.Lang.Object, Android.Window.IOnBackInvokedCallback
        {
            private readonly MainActivity _owner;
            public BackCallback(MainActivity owner) { _owner = owner; }
            public void OnBackInvoked() => _owner.NavigateBack();
        }

        public override void OnBackPressed() => NavigateBack();

        private void NavigateBack()
        {
            // Сначала «назад» внутри UI (из экрана жанра в список жанров),
            // и только потом выход из приложения. Иначе одно нажатие
            // закрывает программу из любого места — это ощущается как
            // случайное закрытие.
            if (_web != null)
            {
                _web.EvaluateJavascript(
                    "(function(){ if (window.__mmmmBack && window.__mmmmBack()) return '1'; return '0'; })();",
                    new BackResult(this));
                return;
            }

            Finish();
        }

        private sealed class BackResult : Java.Lang.Object, IValueCallback
        {
            private readonly MainActivity _activity;

            public BackResult(MainActivity activity)
            {
                _activity = activity;
            }

            public void OnReceiveValue(Java.Lang.Object value)
            {
                string result = value?.ToString() ?? "0";

                if (result != "\"1\"")
                    _activity.RunOnUiThread(() => _activity.Finish());
            }
        }

        protected override void OnDestroy()
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(33) && _back != null)
                OnBackInvokedDispatcher.UnregisterOnBackInvokedCallback(_back);
            PlaybackService.Command -= OnPlayerCommand;

            if (_logSink != null)
            {
                Log.Line -= _logSink;
                _logSink = null;
            }

            _folderRequest?.TrySetCanceled();
            _folderRequest = null;
            // Сервис держит процесс живым, а звука больше нет — WebView
            // уничтожается ниже. Останавливаем явно, не полагаясь только на
            // OnTaskRemoved: Activity может умереть и без закрытия задачи.
            try
            {
                StopService(new Intent(this, typeof(PlaybackService)));
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, "остановка сервиса: " + ex.Message);
            }
            if (_services != null) _ = _services.StopAsync(CancellationToken.None);

            if (_web != null)
            {
                _web.Destroy();
                _web = null;
            }

            base.OnDestroy();
        }
    }
}
