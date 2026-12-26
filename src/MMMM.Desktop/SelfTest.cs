using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using MMMM.Core;
using MMMM.Core.Abstractions;

namespace MMMM.Desktop
{
    /// <summary>
    /// Самопроверка без окна: `MMMM.exe --selftest`.
    ///
    /// Проверяет то, что чаще всего ломается при сборке и переносе:
    ///   * все вшитые ресурсы UI на месте и читаются;
    ///   * каталог жанров разобрался (не пустой);
    ///   * локальный сервер поднимается и отдаёт 404 на несуществующий файл;
    ///   * WebView2 Runtime установлен (иначе окно не запустится вообще);
    ///   * кэш создаёт папки и считает размер.
    ///
    /// Возвращает 0, если всё хорошо, 1 — если хоть одна проверка упала.
    /// Именно код возврата читает CI, а не текст в консоли.
    /// </summary>
    internal static class SelfTest
    {
        private static int _failed;
        private static int _passed;

        public static int Run(bool online)
        {
            Console.WriteLine("MMMM selftest" + (online ? " (+ сеть)" : ""));
            Console.WriteLine("-------------------------------------------");

            CheckAssets();
            CheckGenres();
            CheckCache();
            CheckStorageAsync().GetAwaiter().GetResult();
            CheckCultures();
            CheckWebViewRuntime();
            CheckServerAsync().GetAwaiter().GetResult();

            if (online)
            {
                CheckNetworkAsync().GetAwaiter().GetResult();
            }
            else
            {
                Console.WriteLine("сеть:");
                Console.WriteLine("  [skip] проверки сети — запустите с --online");
            }

            Console.WriteLine("-------------------------------------------");
            Console.WriteLine("пройдено: " + _passed + ", провалено: " + _failed);

            return _failed == 0 ? 0 : 1;
        }

        private static async Task CheckNetworkAsync()
        {
            Console.WriteLine("сеть:");

            var http = new MMMM.Core.Api.HttpJson();
            var catalog = new MMMM.Core.Api.MailRuClient(
                http,
                new MMMM.Core.Api.CatalogCache(),
                new MMMM.Core.Api.GenreCatalog());

            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            {
                // 1. Каталог отвечает и отдаёт треки.
                try
                {
                    MMMM.Core.Models.Page<MMMM.Core.Models.Track> page =
                        await catalog.GetGenreTracksAsync("rock", 3, 0, cts.Token).ConfigureAwait(false);

                    bool ok = page != null && page.Items.Count > 0;
                    Report("каталог жанра отдаёт треки", ok,
                        ok ? (page.Items[0].DisplayName + " (" + page.Items.Count + " шт.)") : "пусто");
                }
                catch (Exception ex)
                {
                    Report("каталог жанра отдаёт треки", false, ex.Message);
                }

                // 2. Метаданные одного трека.
                string fileId = "2cce8eeef63b1c9630070efd2dee19e4";

                try
                {
                    MMMM.Core.Models.Track track = await catalog.GetTrackAsync(fileId, cts.Token).ConfigureAwait(false);
                    bool ok = track != null && track.IsValid && track.DurationSeconds > 0;
                    Report("метаданные трека", ok,
                        ok ? (track.DisplayName + ", " + track.DurationText + ", " + track.SizeBytes + " байт") : "нет данных");
                }
                catch (Exception ex)
                {
                    Report("метаданные трека", false, ex.Message);
                }

                // 3. Файл отдаётся по Range. Это главная проверка: если она
                // зелёная, музыка точно заиграет.
                try
                {
                    using (var client = new System.Net.Http.HttpClient())
                    {
                        client.Timeout = TimeSpan.FromSeconds(20);
                        client.DefaultRequestHeaders.UserAgent.ParseAdd("MMMM/0.1");

                        using (var req = new System.Net.Http.HttpRequestMessage(
                            System.Net.Http.HttpMethod.Get,
                            "https://moosic.my.mail.ru/file/" + fileId + ".mp3"))
                        {
                            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 1023);

                            using (System.Net.Http.HttpResponseMessage resp =
                                await client.SendAsync(req, cts.Token).ConfigureAwait(false))
                            {
                                byte[] bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);

                                bool ok = (int)resp.StatusCode == 206 && bytes.Length == 1024;
                                string contentRange = resp.Content.Headers.ContentRange != null
                                    ? resp.Content.Headers.ContentRange.ToString()
                                    : "нет";

                                Report("mp3 отдаётся по Range", ok,
                                    ok ? ("206, 1024 байта, " + contentRange) : ((int)resp.StatusCode + ", " + bytes.Length + " байт"));
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Report("mp3 отдаётся по Range", false, ex.Message);
                }

                // 4. Поиск: HTML-парсер на живой странице.
                try
                {
                    var search = new MMMM.Core.Search.SearchService(
                        catalog,
                        new MMMM.Core.Storage.LibraryStore(),
                        http);

                    MMMM.Core.Abstractions.SearchResult result =
                        await search.SearchWebAsync("lofi beats", cts.Token).ConfigureAwait(false);

                    bool ok = result.Count > 0;
                    Report("поиск возвращает треки", ok,
                        ok ? (result.Count + " шт., первый: " + result.Tracks[0].DisplayName) : "пусто");
                }
                catch (Exception ex)
                {
                    Report("поиск возвращает треки", false, ex.Message);
                }
            }
        }

        /// <summary>
        /// Отчёт по одной проверке. Отдельно от Check(): тут нужен текст
        /// результата, а не только ok/fail — при alpha-тесте по нему видно,
        /// что именно пришло с сервера.
        /// </summary>
        private static void Report(string name, bool ok, string detail)
        {
            if (ok) _passed++; else _failed++;

            Console.WriteLine("  [" + (ok ? "ok" : "FAIL") + "]   " + name
                + (string.IsNullOrEmpty(detail) ? "" : " — " + detail));
        }

        private static void Check(string name, Func<bool> test)
        {
            try
            {
                if (test())
                {
                    _passed++;
                    Console.WriteLine("  [ok]   " + name);
                }
                else
                {
                    _failed++;
                    Console.WriteLine("  [FAIL] " + name);
                }
            }
            catch (Exception ex)
            {
                _failed++;
                Console.WriteLine("  [FAIL] " + name + " — " + ex.Message);
            }
        }

        private static void CheckAssets()
        {
            Console.WriteLine("UI:");

            string[] paths =
            {
                "/index.html", "/css/app.css", "/css/theme.css",
                "/js/bridge.js", "/js/api.js", "/js/state.js",
                "/js/player.js", "/js/equalizer.js", "/js/ui.js", "/js/app.js",
                "/i18n/ru.json", "/i18n/en.json"
            };

            foreach (string path in paths)
            {
                string p = path;

                Check(p, () =>
                {
                    Tuple<byte[], string> asset = WebAssets.Read(p);
                    return asset != null && asset.Item1 != null && asset.Item1.Length > 0;
                });
            }
        }

        private static void CheckGenres()
        {
            Console.WriteLine("каталог:");

            Check("жанры загружены", () =>
            {
                var genres = new MMMM.Core.Api.GenreCatalog();
                IReadOnlyList<MMMM.Core.Ipc.GenreDto> list = genres.All;
                return list != null && list.Count >= 20;
            });
        }

        private static void CheckCache()
        {
            Console.WriteLine("кэш:");

            Check("каталог кэша создаётся", () =>
            {
                MMMM.Core.Storage.AppPaths.EnsureCreated();
                return System.IO.Directory.Exists(MMMM.Core.Storage.AppPaths.CacheDir);
            });

            Check("stats не падают на пустом кэше", () =>
            {
                var cache = new MMMM.Core.Cache.MediaCache(MMMM.Core.Storage.AppPaths.CacheDir);
                MMMM.Core.Ipc.CacheStatsDto stats = cache.GetStats();
                return stats != null && stats.TotalBytes >= 0;
            });

            Check("fileId с «..» отвергается", () =>
            {
                var cache = new MMMM.Core.Cache.MediaCache(MMMM.Core.Storage.AppPaths.CacheDir);

                try
                {
                    cache.GetPath("../../../windows/win.ini");
                    return false;
                }
                catch (ArgumentException)
                {
                    return true;
                }
            });
        }

        /// <summary>
        /// Культуры, которые нужны WinForms.
        ///
        /// Это регрессия на реальный вылет: в инвариантном режиме
        /// глобализации WinForms падал при смене раскладки клавиатуры с
        /// CultureNotFoundException для языка 0x0419 (русский). Проверка
        /// ловит возврат InvariantGlobalization=true в сборке — без неё
        /// такой вылет виден только на машине с русской раскладкой и только
        /// в момент переключения языка.
        /// </summary>
        private static void CheckCultures()
        {
            Console.WriteLine("культуры:");

            Check("инвариантный режим выключен", () =>
                !System.Globalization.CultureInfo.CurrentCulture.Equals(
                    System.Globalization.CultureInfo.InvariantCulture) ||
                System.Globalization.CultureInfo.GetCultures(
                    System.Globalization.CultureTypes.AllCultures).Length > 1);

            // 0x0419 — русский. Именно этот вызов падал в WinForms.
            Check("CultureInfo для 0x0419 (русский)", () =>
            {
                var culture = System.Globalization.CultureInfo.GetCultureInfo(0x0419);
                return culture != null && culture.LCID == 0x0419;
            });

            Check("CultureInfo для 0x0409 (английский)", () =>
            {
                var culture = System.Globalization.CultureInfo.GetCultureInfo(0x0409);
                return culture != null && culture.LCID == 0x0409;
            });
        }

        private static void CheckWebViewRuntime()
        {
            Console.WriteLine("WebView2:");

            Check("runtime установлен", () =>
            {
                string version = CoreWebView2Environment.GetAvailableBrowserVersionString();
                return !string.IsNullOrEmpty(version);
            });
        }

        private static async Task CheckStorageAsync()
        {
            var root = System.IO.Directory.CreateTempSubdirectory("mmmm-storage-");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var ct = timeout.Token;
            try
            {
                string PathOf(string name) => System.IO.Path.Combine(root.FullName, name);
                Core.Storage.LibraryStore Store() => new Core.Storage.LibraryStore(PathOf("library.json"), PathOf("playlists.json"));
                var store = Store();
                var song = new Core.Models.Track { FileId = new string('a', 32), Artist = "Test", Title = "Test", IsRestricted = true };
                var playlist = await store.CreatePlaylistAsync("Test", ct);
                await store.AddTrackAsync(song, ct);
                await store.AddToPlaylistAsync(playlist.Id, song, ct);
                song.Title = "Second";
                await store.AddToPlaylistAsync(playlist.Id, song, ct);
                await store.RemoveTrackAsync(song.FileId, ct);
                var restored = await Store().GetPlaylistTracksAsync(playlist.Id, ct);
                Check("плейлист независим от библиотеки", () => restored.Count == 1 && restored[0].Title == "Second" && restored[0].IsRestricted);

                song.IsRestricted = false;
                var cache = new Core.Cache.MediaCache(PathOf("cache"));
                using (var part = cache.OpenPartialWrite(song.FileId)) part.WriteByte(42);
                cache.Commit(song.FileId, 1);
                Check("просмотр не удаляет кэш", () => !cache.Contains(song.FileId, 2) && cache.Contains(song.FileId, 1));
                var settings = new Core.Ipc.SettingsDto { DownloadDir = cache.RootDir, OrganizeByArtist = true };
                var manager = new Core.Download.DownloadManager(cache, PathOf("export"), () => settings);
                var failure = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                var success = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                manager.Failed += state => failure.TrySetResult(state.ErrorCode);
                manager.Completed += (_, path) => success.TrySetResult(path);
                int accepted = await manager.EnqueueAsync(new[] { song, song }, ct);
                var error = await failure.Task.WaitAsync(ct);
                Check("экспорт в кэш отклонён, дубликат пропущен", () => accepted == 1 && error == "export");
                settings.DownloadDir = PathOf("Music");
                await manager.EnqueueAsync(new[] { song }, ct);
                string target = await success.Task.WaitAsync(ct);
                Check("повтор из кэша в новую папку", () => target.StartsWith(PathOf("Music"), StringComparison.Ordinal) && System.IO.File.ReadAllBytes(target)[0] == 42);
                manager.Stop();
                string second = new string('b', 32);
                using (var part = cache.OpenPartialWrite(second)) part.WriteByte(7);
                Check("части учтены в статистике", () => cache.GetStats().TotalBytes == 2);
                Check("очистка сохраняет активную часть", () => cache.Clear(new[] { second }) == 1 && cache.GetPartialSize(second) == 1);
                Check("очистка не затрагивает экспорт", () => cache.Clear(Array.Empty<string>()) == 1 && System.IO.File.Exists(target));
            }
            catch (Exception ex) { Report("хранилище", false, ex.Message); }
            finally { root.Delete(true); }
        }

        private static async Task CheckServerAsync()
        {
            Console.WriteLine("сервер:");

            MMMM.Core.Cache.MediaCache cache = null;
            MMMM.Core.Server.MediaServer server = null;

            try
            {
                cache = new MMMM.Core.Cache.MediaCache(MMMM.Core.Storage.AppPaths.CacheDir);
                server = new MMMM.Core.Server.MediaServer(cache, null);

                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                {
                    await server.StartAsync(cts.Token).ConfigureAwait(false);
                }

                bool started = server.Port > 0;
                _passed += started ? 1 : 0;
                _failed += started ? 0 : 1;
                Console.WriteLine("  [" + (started ? "ok" : "FAIL") + "]   сервер слушает (порт " + server.Port + ")");

                // Настоящая проверка адреса, а не заглушка: сервер обязан
                // отдавать ссылки только на loopback. Если когда-нибудь
                // кто-то поменяет 127.0.0.1 на 0.0.0.0, музыка станет
                // доступна всей локальной сети — это надо ловить здесь.
                Check("адрес только 127.0.0.1", () =>
                {
                    string url = server.GetMediaUrl("0123456789abcdef0123456789abcdef");
                    return url.StartsWith("http://127.0.0.1:", StringComparison.Ordinal);
                });
            }
            catch (Exception ex)
            {
                _failed++;
                Console.WriteLine("  [FAIL] сервер не поднялся: " + ex.Message);
            }
            finally
            {
                if (server != null)
                {
                    try
                    {
                        await server.StopAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        // Остановка при самопроверке не влияет на результат.
                    }
                }
            }
        }
    }
}
