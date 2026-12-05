using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MMMM.Core.Abstractions;
using MMMM.Core.Ipc;
using MMMM.Core.Models;

namespace MMMM.Core.Storage
{
    /// <summary>
    /// Локальная библиотека: сохранённые треки и локальные плейлисты.
    ///
    /// Почему два JSON-файла, а не SQLite: данных единицы тысяч записей, а
    /// зависимость вроде SQLite на Android тянет нативную библиотеку под
    /// каждую архитектуру. Формат при этом должен читаться глазами и
    /// правиться руками — это спасает, когда пользователь потерял трек.
    ///
    /// Состояние держим в памяти после первого чтения: список библиотеки
    /// открывают чаще, чем меняют, и каждый разбор JSON на каждое открытие
    /// экрана — лишняя работа.
    /// </summary>
    public sealed class LibraryStore : ILibraryStore
    {
        /// <summary>Версия формата. Растёт при несовместимом изменении полей.</summary>
        private const int FileVersion = 1;

        private const string FilterAll = "all";
        private const string FilterDownloaded = "downloaded";
        private const string SortAdded = "added";
        private const string SortArtist = "artist";
        private const string SortTitle = "title";

        /// <summary>Имя по умолчанию: пустое имя плейлиста в UI выглядит как баг.</summary>
        private const string DefaultPlaylistName = "Плейлист";

        private const int MaxPlaylistNameLength = 80;

        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

        private readonly string _libraryPath;
        private readonly string _playlistsPath;

        private Dictionary<string, TrackRecord> _tracks;
        private List<PlaylistRecord> _playlists;

        public LibraryStore()
            : this(AppPaths.LibraryFile, AppPaths.PlaylistsFile)
        {
        }

        /// <summary>Пути явно — для тестов и portable-режима.</summary>
        public LibraryStore(string libraryPath, string playlistsPath)
        {
            _libraryPath = libraryPath;
            _playlistsPath = playlistsPath;
        }

        // ------------------------------------------------------------------
        //  Треки
        // ------------------------------------------------------------------

        public async Task<List<Track>> ListTracksAsync(string filter, string sort, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureLoaded();

                string f = string.IsNullOrEmpty(filter) ? FilterAll : filter.Trim().ToLowerInvariant();
                string s = string.IsNullOrEmpty(sort) ? SortAdded : sort.Trim().ToLowerInvariant();

                List<TrackRecord> selected = new List<TrackRecord>(_tracks.Count);
                foreach (TrackRecord record in _tracks.Values)
                {
                    if (f == FilterDownloaded && !record.Cached) continue;
                    selected.Add(record);
                }

                SortRecords(selected, s);

                List<Track> result = new List<Track>(selected.Count);
                for (int i = 0; i < selected.Count; i++)
                {
                    result.Add(ToTrack(selected[i]));
                }
                return result;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task AddTrackAsync(Track track, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (track == null || string.IsNullOrEmpty(track.FileId)) return;

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureLoaded();

                TrackRecord existing;
                if (_tracks.TryGetValue(track.FileId, out existing))
                {
                    // addedAt и cached принадлежат пользователю, а не API: трек,
                    // скачанный месяц назад, не должен «стать новым» от повторного
                    // открытия карточки.
                    long addedAt = existing.AddedAt;
                    bool cached = existing.Cached;

                    ApplyMetadata(existing, track);
                    existing.AddedAt = addedAt;
                    existing.Cached = cached;
                }
                else
                {
                    TrackRecord record = new TrackRecord();
                    ApplyMetadata(record, track);
                    record.AddedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    record.Cached = false;
                    _tracks[record.FileId] = record;
                }

                RefreshSavedSnapshot();
                SaveLibraryLocked();
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task RemoveTrackAsync(string fileId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(fileId)) return;

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureLoaded();

                bool removed = _tracks.Remove(fileId);
                bool playlistsChanged = false;

                if (removed) RefreshSavedSnapshot();

                // Трек уходит из всех локальных плейлистов: «висячий» fileId
                // в плейлисте — это пустая строка в списке, которую нельзя
                // ни объяснить, ни убрать из UI.
                for (int i = 0; i < _playlists.Count; i++)
                {
                    if (_playlists[i].FileIds != null && _playlists[i].FileIds.Remove(fileId))
                    {
                        _playlists[i].UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        playlistsChanged = true;
                    }
                }

                if (removed) SaveLibraryLocked();
                if (playlistsChanged) SavePlaylistsLocked();
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<bool> HasTrackAsync(string fileId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(fileId)) return false;

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureLoaded();
                return _tracks.ContainsKey(fileId);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task SetCachedAsync(string fileId, bool cached, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(fileId)) return;

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureLoaded();

                TrackRecord record;
                if (!_tracks.TryGetValue(fileId, out record)) return;
                if (record.Cached == cached) return;

                record.Cached = cached;
                SaveLibraryLocked();
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<int> RefreshCachedFlagsAsync(Func<string, bool> isCached, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (isCached == null) return 0;

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureLoaded();

                int changed = 0;

                foreach (TrackRecord record in _tracks.Values)
                {
                    if (record == null || string.IsNullOrEmpty(record.FileId)) continue;

                    bool actual;
                    try
                    {
                        actual = isCached(record.FileId);
                    }
                    catch (Exception)
                    {
                        // Проверка кэша не должна валить список.
                        continue;
                    }

                    if (record.Cached == actual) continue;

                    record.Cached = actual;
                    changed++;
                }

                if (changed > 0) SaveLibraryLocked();

                return changed;
            }
            finally
            {
                _gate.Release();
            }
        }

        // ------------------------------------------------------------------
        //  Локальные плейлисты
        // ------------------------------------------------------------------

        public async Task<List<LocalPlaylistDto>> ListPlaylistsAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureLoaded();

                List<LocalPlaylistDto> result = new List<LocalPlaylistDto>(_playlists.Count);
                for (int i = 0; i < _playlists.Count; i++)
                {
                    result.Add(ToDto(_playlists[i]));
                }
                return result;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<LocalPlaylistDto> CreatePlaylistAsync(string name, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureLoaded();

                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

                PlaylistRecord record = new PlaylistRecord();
                record.Id = "p_" + Guid.NewGuid().ToString("N");
                record.Name = NormalizeName(name);
                record.CreatedAt = now;
                record.UpdatedAt = now;
                record.FileIds = new List<string>();

                _playlists.Add(record);
                SavePlaylistsLocked();

                return ToDto(record);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task RenamePlaylistAsync(string playlistId, string name, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(playlistId)) return;

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureLoaded();

                PlaylistRecord record = FindPlaylist(playlistId);
                if (record == null) return;

                record.Name = NormalizeName(name);
                record.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                SavePlaylistsLocked();
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task DeletePlaylistAsync(string playlistId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(playlistId)) return;

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureLoaded();

                int index = IndexOfPlaylist(playlistId);
                if (index < 0) return;

                // Треки остаются в библиотеке: пользователь удаляет список, а не
                // коллекцию. Обратное поведение необратимо и потому недопустимо.
                _playlists.RemoveAt(index);
                SavePlaylistsLocked();
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task AddToPlaylistAsync(string playlistId, Track track, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(playlistId) || track == null) return;

            string fileId = track.FileId;
            if (string.IsNullOrEmpty(fileId)) return;

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureLoaded();

                PlaylistRecord record = FindPlaylist(playlistId);
                if (record == null) return;

                if (record.FileIds == null) record.FileIds = new List<string>();
                if (record.Tracks == null) record.Tracks = new List<TrackRecord>();

                bool changed = false;

                // Без дублей: повторное нажатие «+» не должно плодить копии.
                if (!record.FileIds.Contains(fileId))
                {
                    record.FileIds.Add(fileId);
                    changed = true;
                }

                // Снимок метаданных: трек может отсутствовать в библиотеке
                // (кнопка «+» есть в жанре, поиске, чарте), и тогда плейлист
                // показывал пустоту, хотя трек добавлен. Обновляем снимок,
                // чтобы правки названия на сервере доезжали до плейлиста.
                TrackRecord snapshot = null;
                for (int i = 0; i < record.Tracks.Count; i++)
                {
                    if (string.Equals(record.Tracks[i].FileId, fileId, StringComparison.Ordinal))
                    {
                        snapshot = record.Tracks[i];
                        break;
                    }
                }

                if (snapshot == null)
                {
                    snapshot = new TrackRecord();
                    snapshot.FileId = fileId;
                    record.Tracks.Add(snapshot);
                    changed = true;
                }

                ApplyMetadata(snapshot, track);

                if (changed)
                {
                    record.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    SavePlaylistsLocked();
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task RemoveFromPlaylistAsync(string playlistId, string fileId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(playlistId) || string.IsNullOrEmpty(fileId)) return;

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureLoaded();

                PlaylistRecord record = FindPlaylist(playlistId);
                if (record == null || record.FileIds == null) return;

                if (!record.FileIds.Remove(fileId)) return;

                // Снимок тоже убираем: иначе он останется в файле мусором и
                // при повторном добавлении покажет устаревшие метаданные.
                if (record.Tracks != null)
                {
                    for (int i = record.Tracks.Count - 1; i >= 0; i--)
                    {
                        if (string.Equals(record.Tracks[i].FileId, fileId, StringComparison.Ordinal))
                            record.Tracks.RemoveAt(i);
                    }
                }

                record.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                SavePlaylistsLocked();
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<List<Track>> GetPlaylistTracksAsync(string playlistId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureLoaded();

                List<Track> result = new List<Track>();
                PlaylistRecord record = FindPlaylist(playlistId);
                if (record == null || record.FileIds == null) return result;

                // Порядок из плейлиста, а не из библиотеки: пользователь его
                // задал сам. Отсутствующие в библиотеке — молча пропускаем.
                // Снимок из плейлиста — приоритетнее библиотеки: трек мог быть
                // добавлен в плейлист, минуя «Библиотеку».
                for (int i = 0; i < record.FileIds.Count; i++)
                {
                    string fileId = record.FileIds[i];

                    TrackRecord snapshot = null;
                    if (record.Tracks != null)
                    {
                        for (int j = 0; j < record.Tracks.Count; j++)
                        {
                            if (string.Equals(record.Tracks[j].FileId, fileId, StringComparison.Ordinal))
                            {
                                snapshot = record.Tracks[j];
                                break;
                            }
                        }
                    }

                    if (snapshot != null)
                    {
                        result.Add(ToTrack(snapshot));
                        continue;
                    }

                    // Старый файл без снимков: метаданные берём из библиотеки.
                    TrackRecord track;
                    if (_tracks.TryGetValue(fileId, out track)) result.Add(ToTrack(track));
                }
                return result;
            }
            finally
            {
                _gate.Release();
            }
        }

        // ------------------------------------------------------------------
        //  Загрузка/сохранение (вызывать только под _gate)
        // ------------------------------------------------------------------

        /// <summary>
        /// Снимок fileId сохранённых треков — БЕЗ async.
        ///
        /// Нужен качалке: при чистке кэша по лимиту она обязана знать, что
        /// удалять нельзя. Вызывается из фонового потока, поэтому отдаём
        /// готовый неизменяемый снимок, а не сам словарь: словарь живёт под
        /// семафором, и читать его снаружи нельзя.
        ///
        /// Ссылка обновляется после каждой мутации (внутри семафора), чтение
        /// ссылки атомарно.
        /// </summary>
        public IReadOnlyCollection<string> SavedFileIdsSnapshot()
        {
            HashSet<string> snapshot = _savedSnapshot;
            return snapshot ?? (IReadOnlyCollection<string>)Array.Empty<string>();
        }

        private void RefreshSavedSnapshot()
        {
            // Копия: вызывающий может держать её сколько угодно.
            _savedSnapshot = new HashSet<string>(_tracks.Keys, StringComparer.Ordinal);
        }

        private volatile HashSet<string> _savedSnapshot;

        /// <summary>
        /// Библиотека не прочиталась — писать нельзя, иначе затрём файл,
        /// который не смогли разобрать. Ставится в EnsureLoaded.
        /// </summary>
        private bool _writeBlocked;

        private void EnsureLoaded()
        {
            if (_tracks != null && _playlists != null) return;

            if (_tracks == null)
            {
                LibraryFileModel model;

                try
                {
                    model = JsonFile.Load<LibraryFileModel>(
                        _libraryPath, delegate { return new LibraryFileModel(); });
                }
                catch (Exception ex)
                {
                    // Файл есть, но не читается (залочен, нет прав). Загружать
                    // пустоту нельзя: следующее сохранение затрёт библиотеку.
                    // Помечаем и работаем «в памяти», но не пишем.
                    Log.Error("LIB", "библиотека не прочитана, запись отключена: " + ex.Message);
                    _writeBlocked = true;
                    model = new LibraryFileModel();
                }

                if (model == null || model.Tracks == null) model = new LibraryFileModel();

                Dictionary<string, TrackRecord> map = new Dictionary<string, TrackRecord>(StringComparer.Ordinal);
                for (int i = 0; i < model.Tracks.Count; i++)
                {
                    TrackRecord record = model.Tracks[i];
                    if (record == null || string.IsNullOrEmpty(record.FileId)) continue;
                    // Значение с тем же fileId — последнее в файле: так правка
                    // руками «добавь в конец» работает предсказуемо.
                    map[record.FileId] = record;
                }

                _tracks = map;
                RefreshSavedSnapshot();
            }

            if (_playlists == null)
            {
                PlaylistsFileModel model = JsonFile.Load<PlaylistsFileModel>(
                    _playlistsPath, delegate { return new PlaylistsFileModel(); });

                if (model == null || model.Playlists == null) model = new PlaylistsFileModel();

                List<PlaylistRecord> list = new List<PlaylistRecord>(model.Playlists.Count);
                HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);

                for (int i = 0; i < model.Playlists.Count; i++)
                {
                    PlaylistRecord record = model.Playlists[i];
                    if (record == null || string.IsNullOrEmpty(record.Id)) continue;
                    if (!seen.Add(record.Id)) continue;
                    if (record.FileIds == null) record.FileIds = new List<string>();
                    list.Add(record);
                }

                _playlists = list;
            }
        }

        private void SaveLibraryLocked()
        {
            if (_writeBlocked)
            {
                // Библиотека не прочиталась при старте. Писать нельзя: это
                // затрёт файл, который мы не смогли разобрать.
                Log.Warn("LIB", "сохранение библиотеки пропущено: файл не был прочитан");
                return;
            }

            LibraryFileModel model = new LibraryFileModel();
            model.Version = FileVersion;
            model.Tracks = new List<TrackRecord>(_tracks.Count);

            foreach (TrackRecord record in _tracks.Values)
            {
                model.Tracks.Add(record);
            }

            try
            {
                JsonFile.Save(_libraryPath, model);
            }
            catch (Exception ex)
            {
                // Диск полон/нет прав — библиотека в памяти уже изменена, UI покажет
                // новый список, но запись потеряется. Об этом обязан быть след в логе.
                Log.Error("LIB", "не удалось сохранить библиотеку: " + Describe(ex));
            }
        }

        private void SavePlaylistsLocked()
        {
            PlaylistsFileModel model = new PlaylistsFileModel();
            model.Version = FileVersion;
            model.Playlists = _playlists;

            try
            {
                JsonFile.Save(_playlistsPath, model);
            }
            catch (Exception ex)
            {
                Log.Error("LIB", "не удалось сохранить плейлисты: " + Describe(ex));
            }
        }

        // ------------------------------------------------------------------
        //  Вспомогательное
        // ------------------------------------------------------------------

        private PlaylistRecord FindPlaylist(string id)
        {
            int index = IndexOfPlaylist(id);
            return index < 0 ? null : _playlists[index];
        }

        private int IndexOfPlaylist(string id)
        {
            for (int i = 0; i < _playlists.Count; i++)
            {
                if (string.Equals(_playlists[i].Id, id, StringComparison.Ordinal)) return i;
            }
            return -1;
        }

        private static string NormalizeName(string name)
        {
            string value = name == null ? "" : name.Trim();

            // Обрезаем по длине, а не запрещаем: пользователь вставил абзац —
            // плейлист всё равно должен создаться.
            if (value.Length > MaxPlaylistNameLength) value = value.Substring(0, MaxPlaylistNameLength).TrimEnd();

            return value.Length == 0 ? DefaultPlaylistName : value;
        }

        private static void SortRecords(List<TrackRecord> items, string sort)
        {
            // InvariantCulture + игнор регистра: «ёлка» и «Ёлка» рядом, а «A»
            // и «a» не разъезжаются в зависимости от региональных настроек.
            StringComparer text = StringComparer.Create(CultureInfo.InvariantCulture, true);

            if (sort == SortArtist)
            {
                items.Sort(delegate (TrackRecord a, TrackRecord b)
                {
                    int byArtist = text.Compare(a.Artist, b.Artist);
                    if (byArtist != 0) return byArtist;
                    return text.Compare(a.Title, b.Title);
                });
                return;
            }

            if (sort == SortTitle)
            {
                items.Sort(delegate (TrackRecord a, TrackRecord b)
                {
                    int byTitle = text.Compare(a.Title, b.Title);
                    if (byTitle != 0) return byTitle;
                    return text.Compare(a.Artist, b.Artist);
                });
                return;
            }

            // "added" и любой неизвестный sort: новые сверху — это ожидание
            // пользователя после «сохранить трек».
            items.Sort(delegate (TrackRecord a, TrackRecord b)
            {
                if (a.AddedAt != b.AddedAt) return b.AddedAt.CompareTo(a.AddedAt);
                return text.Compare(a.Title, b.Title);
            });
        }

        private static void ApplyMetadata(TrackRecord record, Track track)
        {
            record.FileId = track.FileId;
            record.TrackId = track.TrackId;
            record.Title = track.Title == null ? "" : track.Title;
            record.Artist = track.Artist == null ? "" : track.Artist;
            record.ArtistId = track.ArtistId;
            record.Album = track.Album == null ? "" : track.Album;
            record.DurationSeconds = track.DurationSeconds;
            record.SizeBytes = track.SizeBytes;
            record.IsHq = track.IsHq;
            record.CoverUrl = track.CoverUrl == null ? "" : track.CoverUrl;
            record.UrlId = track.UrlId == null ? "" : track.UrlId;
        }

        private static Track ToTrack(TrackRecord record)
        {
            Track track = new Track();
            // JSON может принести null в любом строковом поле (файл правили
            // руками). Модель Track обещает пустую строку, а не null, — держим
            // обещание здесь, чтобы UI не ловил NullReferenceException.
            track.FileId = record.FileId == null ? "" : record.FileId;
            track.TrackId = record.TrackId;
            track.Title = record.Title == null ? "" : record.Title;
            track.Artist = record.Artist == null ? "" : record.Artist;
            track.ArtistId = record.ArtistId;
            track.Album = record.Album == null ? "" : record.Album;
            track.DurationSeconds = record.DurationSeconds;
            track.SizeBytes = record.SizeBytes;
            track.IsHq = record.IsHq;
            track.CoverUrl = record.CoverUrl == null ? "" : record.CoverUrl;
            track.UrlId = record.UrlId == null ? "" : record.UrlId;
            return track;
        }

        private static LocalPlaylistDto ToDto(PlaylistRecord record)
        {
            LocalPlaylistDto dto = new LocalPlaylistDto();
            dto.Id = record.Id;
            dto.Name = record.Name;
            dto.CreatedAt = record.CreatedAt;
            dto.UpdatedAt = record.UpdatedAt;
            dto.TrackCount = record.FileIds == null ? 0 : record.FileIds.Count;
            return dto;
        }

        private static string Describe(Exception ex)
        {
            if (ex == null) return "?";
            return ex.GetType().Name + ": " + ex.Message;
        }

        // ------------------------------------------------------------------
        //  Формат файлов. Поля — публичные: сериализуются как есть, без
        //  атрибутов и церемоний, поэтому файл открывается блокнотом.
        //
        //  internal, а не private: System.Text.Json работает рефлексией, и
        //  вложенные приватные типы он сериализует, но внутренние понятнее
        //  при отладке. Наружу они всё равно не видны.
        // ------------------------------------------------------------------

        internal sealed class LibraryFileModel
        {
            public int Version = FileVersion;
            public List<TrackRecord> Tracks = new List<TrackRecord>();
        }

        internal sealed class TrackRecord
        {
            public string FileId = "";
            public long TrackId;
            public string Title = "";
            public string Artist = "";
            public long ArtistId;
            public string Album = "";
            public int DurationSeconds;
            public long SizeBytes;
            public bool IsHq;
            public string CoverUrl = "";
            public string UrlId = "";
            /// <summary>Unix-время сохранения. По нему сортировка «сначала новые».</summary>
            public long AddedAt;
            /// <summary>Файл лежит в кэше. Обновляется при скачивании и очистке кэша.</summary>
            public bool Cached;
        }

        internal sealed class PlaylistsFileModel
        {
            public int Version = FileVersion;
            public List<PlaylistRecord> Playlists = new List<PlaylistRecord>();
        }

        internal sealed class PlaylistRecord
        {
            public string Id = "";
            public string Name = "";
            public long CreatedAt;
            public long UpdatedAt;
            public List<string> FileIds = new List<string>();

            /// <summary>
            /// Снимки метаданных треков плейлиста.
            ///
            /// Зачем: в плейлист можно добавить трек, которого нет в
            /// библиотеке (кнопка «+» есть у каждой строки — в жанре, поиске,
            /// чарте). Раньше хранился только fileId, а метаданные брались из
            /// библиотеки — и плейлист показывал пустоту, хотя трек добавлен.
            /// Снимок решает это, не засоряя «Библиотеку».
            ///
            /// Старые playlists.json без этого поля читаются нормально:
            /// список пуст, и метаданные берутся из библиотеки, как раньше.
            /// </summary>
            public List<TrackRecord> Tracks = new List<TrackRecord>();
        }
    }
}