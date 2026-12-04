using System;
using System.Collections.Generic;

namespace MMMM.Core.Api
{
    /// <summary>
    /// Кэш ответов каталога в памяти: строка JSON как есть.
    ///
    /// Почему строка, а не разобранные модели: разные команды просят разные
    /// срезы одного и того же ответа (треки жанра и total из extra), а
    /// повторный разбор дешевле, чем промах кэша и лишние 150 мс паузы.
    ///
    /// TTL задаёт вызывающий: списки живут 10–15 минут, метаданные трека —
    /// 24 часа, потому что меняется там только playCount (§9 разбора API).
    ///
    /// Ёмкость ограничена: каталог бесконечный, а память нет. При переполнении
    /// выкидывается самая старая запись по порядку вставки (Queue), а не самая
    /// давно запрошенная — для каталога это эквивалентно и проще.
    /// </summary>
    public sealed class CatalogCache
    {
        /// <summary>Списки и прочее, что меняется.</summary>
        public static readonly TimeSpan ListTtl = TimeSpan.FromMinutes(12);

        /// <summary>Метаданные трека: название и длительность не меняются.</summary>
        public static readonly TimeSpan TrackTtl = TimeSpan.FromHours(24);

        private const int MaxEntries = 400;

        private sealed class Entry
        {
            public string Json;
            public DateTime ExpiresUtc;
        }

        private readonly object _sync = new object();
        private readonly Dictionary<string, Entry> _map = new Dictionary<string, Entry>(StringComparer.Ordinal);

        // Порядок вставки: нужен только чтобы знать, кого выкинуть первым.
        private readonly Queue<string> _order = new Queue<string>();

        /// <summary>Сколько записей сейчас (включая просроченные, ещё не убранные).</summary>
        public int Count
        {
            get
            {
                lock (_sync) { return _map.Count; }
            }
        }

        /// <summary>Значение или пустая строка. Пустая строка кэшем не считается.</summary>
        public string Get(string key)
        {
            string json;
            return TryGet(key, out json) ? json : "";
        }

        public bool TryGet(string key, out string json)
        {
            json = "";
            if (string.IsNullOrEmpty(key)) return false;

            lock (_sync)
            {
                Entry entry;
                if (!_map.TryGetValue(key, out entry)) return false;

                if (entry.ExpiresUtc <= DateTime.UtcNow)
                {
                    // Просроченное удаляем сразу: иначе оно занимает слот.
                    _map.Remove(key);
                    return false;
                }

                json = entry.Json;
                return true;
            }
        }

        /// <summary>
        /// Положить ответ. Пустой json и пустой ключ игнорируются: кэшировать
        /// «ничего» вредно — промах дешевле, чем повторный пустой экран.
        /// </summary>
        public void Set(string key, string json, TimeSpan ttl)
        {
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(json)) return;
            if (ttl <= TimeSpan.Zero) return;

            lock (_sync)
            {
                bool isNew = !_map.ContainsKey(key);

                _map[key] = new Entry
                {
                    Json = json,
                    ExpiresUtc = DateTime.UtcNow + ttl
                };

                if (isNew) _order.Enqueue(key);

                Trim();
            }
        }

        /// <summary>Убрать всё. Нужно при смене настроек/сети, но не обязательно.</summary>
        public void Clear()
        {
            lock (_sync)
            {
                _map.Clear();
                _order.Clear();
            }
        }

        /// <summary>Удалить одну запись по префиксу ключа (например, все «track:»).</summary>
        public void RemoveByPrefix(string prefix)
        {
            if (string.IsNullOrEmpty(prefix)) return;

            lock (_sync)
            {
                var dead = new List<string>();
                foreach (string key in _map.Keys)
                {
                    if (key.StartsWith(prefix, StringComparison.Ordinal)) dead.Add(key);
                }

                for (int i = 0; i < dead.Count; i++)
                {
                    _map.Remove(dead[i]);
                }

                // _order не чистим точечно: Trim пропускает ключи, которых уже
                // нет в _map, а хвост пересобирается по размеру.
                CompactOrder();
            }
        }

        private void Trim()
        {
            if (_map.Count > MaxEntries)
            {
                // Просроченное выкидываем первым: оно точно не понадобится и не
                // должно вытеснять живые ответы.
                DateTime now = DateTime.UtcNow;
                var expired = new List<string>();
                foreach (KeyValuePair<string, Entry> pair in _map)
                {
                    if (pair.Value.ExpiresUtc <= now) expired.Add(pair.Key);
                }
                for (int i = 0; i < expired.Count; i++)
                {
                    _map.Remove(expired[i]);
                }

                // Дальше — по порядку вставки, пока не влезем в лимит.
                while (_map.Count > MaxEntries && _order.Count > 0)
                {
                    string oldest = _order.Dequeue();

                    // Ключи, удалённые точечно или уже вытесненные, пропускаем.
                    if (_map.Remove(oldest) && _map.Count <= MaxEntries) break;
                }
            }

            // Очередь копит ссылки на давно удалённые ключи: за долгую сессию
            // она перерастает саму карту в разы.
            CompactOrder();
        }

        /// <summary>Пересобрать очередь, если она разрослась мусорными ключами.</summary>
        private void CompactOrder()
        {
            if (_order.Count <= MaxEntries * 2) return;

            _order.Clear();
            foreach (string key in _map.Keys) _order.Enqueue(key);
        }
    }
}