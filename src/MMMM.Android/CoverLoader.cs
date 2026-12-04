using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Android.Graphics;
using Log = MMMM.Core.Storage.Log;

namespace MMMM.Droid
{
    /// <summary>
    /// Обложка для медиа-уведомления: скачать, уменьшить, запомнить.
    ///
    /// Зачем кэш в памяти: уведомление перестраивается на каждый play/pause
    /// и на каждую смену трека. Без кэша это HTTP-запрос к mail.ru каждый
    /// раз — трафик и задержка там, где картинка уже есть.
    ///
    /// Почему Bitmap в памяти, а не файл на диске: обложки крошечные
    /// (154×154 в каталоге), их максимум восемь, а чтение с флеша на
    /// слабом телефоне медленнее, чем взять готовый Bitmap.
    ///
    /// Обложка — украшение: любая ошибка здесь возвращает null, но никогда
    /// не бросает исключение. Иначе битая ссылка из сети роняла бы
    /// воспроизведение, которое к картинке не имеет отношения.
    /// </summary>
    public static class CoverLoader
    {
        private const string Tag = "COVER";

        /// <summary>
        /// Восемь, а не «сколько влезет»: 512×512 ARGB — это около мегабайта
        /// на обложку, и десяток треков подряд уже заметен в памяти процесса.
        /// </summary>
        private const int MaxEntries = 8;

        /// <summary>
        /// 512 по большей стороне — с запасом для 3x-экрана: системный
        /// плеер рисует обложку максимум в ~200dp, то есть ~600px.
        /// </summary>
        private const int MaxSide = 512;

        /// <summary>
        /// Длиннее — уже не обложка, а попытка заставить нас тянуть мусор.
        /// </summary>
        private const int MaxUrlLength = 2048;

        private static readonly object Sync = new object();

        private static readonly Dictionary<string, Entry> Cache =
            new Dictionary<string, Entry>(StringComparer.Ordinal);

        /// <summary>
        /// Один клиент на процесс. HttpClient на каждую обложку — это новый
        /// пул сокетов и мусор в TIME_WAIT: после пары треков телефон
        /// начинает отказывать в соединениях.
        /// </summary>
        private static readonly HttpClient Http = CreateClient();

        /// <summary>
        /// Счётчик обращений для вытеснения. Растёт только под <see cref="Sync"/>.
        /// </summary>
        private static long _clock;

        private sealed class Entry
        {
            public Bitmap Bitmap;
            public long Used;
        }

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

            // Честный User-Agent, не притворяемся браузером (см. AGENTS.md).
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "MMMM/0.1");
            return client;
        }

        /// <summary>
        /// Обложка по URL: из кэша, иначе из сети. null — если URL пустой,
        /// не http(s), сеть упала или файл оказался не картинкой.
        /// </summary>
        public static async Task<Bitmap> GetAsync(string url, CancellationToken ct)
        {
            Bitmap cached = TryGetCached(url);
            if (cached != null) return cached;

            if (!IsAllowed(url)) return null;

            try
            {
                byte[] bytes = await Http.GetByteArrayAsync(url, ct).ConfigureAwait(false);
                if (bytes == null || bytes.Length == 0) return null;

                Bitmap bitmap = Decode(bytes);
                if (bitmap == null) return null;

                return Store(url, bitmap);
            }
            catch (OperationCanceledException)
            {
                // Отмена — не ошибка: сервис могли остановить. Обложка не нужна.
                return null;
            }
            catch (Exception ex)
            {
                // 404, обрыв сети, битые байты — уведомление обязано выжить
                // без картинки, поэтому исключение наружу не уходит.
                Log.Warn(Tag, "загрузка: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Взять обложку из кэша без сети. Нужен синхронному пути
        /// (первое уведомление при старте сервиса): картинка либо уже есть,
        /// либо появится позже — ждать её там нельзя.
        /// </summary>
        public static Bitmap TryGetCached(string url)
        {
            if (string.IsNullOrEmpty(url)) return null;

            lock (Sync)
            {
                Entry entry;
                if (!Cache.TryGetValue(url, out entry)) return null;

                // Обращение = использование: вытесняем то, что давно не
                // показывали, а не то, что раньше положили.
                entry.Used = ++_clock;
                return entry.Bitmap;
            }
        }

        /// <summary>
        /// Только http/https. URL приходит из JSON mail.ru, то есть из сети,
        /// и это недоверенные данные: file://, content:// и data: здесь
        /// не нужны, а лишние схемы — лишняя поверхность атаки.
        /// </summary>
        private static bool IsAllowed(string url)
        {
            if (string.IsNullOrEmpty(url) || url.Length > MaxUrlLength) return false;

            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri)) return false;

            return uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp;
        }

        /// <summary>
        /// Декодирование с уменьшением. InSampleSize читает только заголовок
        /// картинки, поэтому полноразмерная обложка на несколько мегабайт
        /// не разворачивается в память целиком: сначала узнаём размеры,
        /// потом декодируем сразу в уменьшенном виде.
        /// </summary>
        private static Bitmap Decode(byte[] bytes)
        {
            var probe = new BitmapFactory.Options { InJustDecodeBounds = true };
            BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, probe);

            int width = probe.OutWidth;
            int height = probe.OutHeight;
            if (width <= 0 || height <= 0) return null;

            int sample = 1;
            int longest = Math.Max(width, height);

            // InSampleSize умеет только степени двойки: уменьшаем, пока не
            // попадём в диапазон «не больше 512 после деления».
            while (longest / sample > MaxSide) sample *= 2;

            var options = new BitmapFactory.Options { InSampleSize = sample };
            Bitmap decoded = BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, options);
            if (decoded == null) return null;

            int side = Math.Max(decoded.Width, decoded.Height);
            if (side <= MaxSide) return decoded;

            // Степень двойки даёт грубый шаг: 1024 → 512 это ровно, а
            // 700 → 350 при sample=2. Доводим до точного размера, чтобы
            // не держать в памяти вдвое больше нужного.
            float scale = (float)MaxSide / side;
            int targetWidth = Math.Max(1, (int)(decoded.Width * scale));
            int targetHeight = Math.Max(1, (int)(decoded.Height * scale));

            Bitmap scaled = Bitmap.CreateScaledBitmap(decoded, targetWidth, targetHeight, true);

            if (scaled == null) return decoded;

            if (!ReferenceEquals(scaled, decoded)) Recycle(decoded);
            return scaled;
        }

        /// <summary>
        /// Положить в кэш, вытеснив самую давно использованную обложку.
        /// Вытесняем по счётчику обращений, а не «первую попавшуюся»:
        /// пользователь листает треки подряд, и недавние обложки ещё
        /// пригодятся, а старая — уже вряд ли.
        /// </summary>
        private static Bitmap Store(string url, Bitmap bitmap)
        {
            lock (Sync)
            {
                Entry existing;
                if (Cache.TryGetValue(url, out existing))
                {
                    // Пока качали, тот же трек успел обновить уведомление и
                    // уже положил обложку в кэш. Свежую копию освобождаем:
                    // две одинаковые картинки в памяти никому не нужны.
                    existing.Used = ++_clock;
                    Recycle(bitmap);
                    return existing.Bitmap;
                }

                if (Cache.Count >= MaxEntries) EvictOldest();

                Cache[url] = new Entry { Bitmap = bitmap, Used = ++_clock };
                return bitmap;
            }
        }

        private static void EvictOldest()
        {
            string oldestKey = null;
            long oldestUse = long.MaxValue;

            foreach (KeyValuePair<string, Entry> pair in Cache)
            {
                if (pair.Value.Used >= oldestUse) continue;

                oldestUse = pair.Value.Used;
                oldestKey = pair.Key;
            }

            if (oldestKey == null) return;

            Entry victim = Cache[oldestKey];
            Cache.Remove(oldestKey);

            // Без Recycle вытесненная картинка живёт до сборки мусора, а
            // на длинной сессии это десятки мегабайт в native-памяти.
            Recycle(victim.Bitmap);
        }

        private static void Recycle(Bitmap bitmap)
        {
            if (bitmap == null) return;

            try
            {
                bitmap.Recycle();
            }
            catch (Exception)
            {
                // Уже освобождён или занят — это не повод ронять сервис.
            }
        }
    }
}
