# Музыка Mail.Ru: разбор API (проверено запросами)

Документ — **источник правды** для всего кода MMMM. Каждый факт здесь получен
живым запросом, дата проверки — 2026-12-04. Если что-то не сходится с этим
файлом, прав файл, а не догадка.

Правило: **не выдумывать поля**. Если поля нет в разборе — сначала `curl`, потом код.

---

## 1. Главное в двух строках

1. **Каталог** читается JSON-эндпоинтами `https://my.mail.ru/+/music/...` —
   **без авторизации**, с нормальной пагинацией `limit`/`offset`.
2. **Файлы** лежат на `https://moosic.my.mail.ru/file/<fileId>.mp3` —
   **без авторизации**, отдают `206 Partial Content` (перемотка работает),
   `audio/mpeg`, `ETag = <fileId>`.

Поиск — единственное исключение: только HTML-страница, максимум 18 треков,
без пагинации (RPC `music.search` требует авторизации, см. §7).

---

## 2. Общие правила для JSON-эндпоинтов

| Что | Значение |
|---|---|
| База | `https://my.mail.ru` |
| Префикс | `/+/music/` |
| Метод | `GET` |
| Авторизация | **не нужна** |
| Обязательные заголовки | нет. `User-Agent` желателен, `Accept: application/json` — по вкусу |
| Формат | `application/json; charset=utf-8` |
| Пагинация | `?limit=N&offset=M`, **trailing slash обязателен** (`/tracks/`, не `/tracks`) |
| Ответ | `{ "extra": {...}, "data": ... }` |

`extra.total` — общее количество, `extra.offset` — **следующий** offset
(не текущий!). Это позволяет листать `while (offset < total)`.

Ошибки:
* `404` + пустое тело — маршрута нет (опечатка в пути или нет trailing slash);
* `401` + `{"error":...}` — эндпоинт требует логин (`top_listeners`, `auto_playlist`);
* `500` — эндпоинт есть, но без пользователя падает (`artist/{id}/playlists/`).

---

## 3. Эндпоинты каталога

### 3.1 Треки жанра

```
GET /+/music/tag/{keyword}/tracks/?limit=50&offset=0
```

`{keyword}` — латинский ключ жанра (`rock`, `pop`, `jazz`, `russian rock`).
Пробелы в URL кодировать (`%20`).

Ответ: `{ extra: { tag: {...}, total: 10000, offset: 50 }, data: [Track] }`

`extra.total` у жанров обрезан на **10000** — это не реальное число, а потолок.

Проверка 26.12.2026: у `hiphop`, `relax`, `lofi`, `oldies`, `nostalgy`,
`holiday`, `kinder`, `discorock` первая страница пуста, но есть публичные
плейлисты. Для `lofi` в каталоге было 5 плейлистов, в первом — 28 треков.
При пустой первой странице MMMM собирает до `limit` уникальных доступных
треков из первых страниц максимум трёх плейлистов этого же жанра. Признак
`fromPlaylists` добавляет сам клиент. Для полной выдачи откройте плейлист.

### 3.2 Альбомы жанра

```
GET /+/music/tag/{keyword}/albums/?limit=50&offset=0
```

Ответ: `{ extra: { tag: {...}, total: 4724, offset: 50 }, data: [Album] }`

`Album` — это `Playlist` с `isAlbum: true`, `albumYear`, `artist` и `group`
вместо `owner`. В выдаче `rock` 26.12.2026 у альбома `21471135837`
`artist.id = 523`, `group.id = -3700643` (сообщество); у `124550350900`
ещё и имена различаются. Для исполнителя используем `artist.name` и
`artist.id`, при отсутствии имени — `group.name`.

**Грабли:** при `keyword`, которого нет, `extra.tag` приходит с пустыми
полями (`keyword: ""`, `id: 0`), а `data` — валидный список. Проверять
`extra.tag.keyword`, а не падать.

### 3.3 Исполнители жанра

```
GET /+/music/tag/{keyword}/artists/?limit=50&offset=0
```

Ответ: `{ extra: { offset: 50 }, data: [Artist] }` — **без `total`**.
Используйте `extra.offset` следующего запроса. Например, 26.12.2026
`rock/artists/?limit=50&offset=4000` вернул 50 записей и `offset: 4054`.
Конец — пустая страница или отсутствие продвижения курсора. При отсутствии
`extra.offset` используйте число полученных записей и проверяйте недобор.

### 3.4 Плейлисты жанра

```
GET /+/music/tag/{keyword}/catalogue_playlists/?limit=50&offset=0
```

Ответ: `{ extra: { total: 11220, offset: 50 }, data: [Playlist] }`

### 3.5 Плейлист (метаданные)

```
GET /+/music/playlist/{playlistId}
```

Ответ: `{ data: Playlist }`

### 3.6 Треки плейлиста

```
GET /+/music/playlist/{playlistId}/tracks/?limit=100&offset=0
```

Ответ: `{ extra: { total: 43, offset: 43 }, data: { playlist: Playlist, items: [Track] } }`

**Внимание:** `data` здесь объект, а не массив. `items` — треки.

Последняя страница: `offset` в ответе равен `total`, `items` может быть
меньше `limit` (например 3 из 10) — это норма, а не ошибка.

### 3.7 Трек

```
GET /+/music/track/{fileId}
```

Ответ: `{ data: Track }`. `fileId` — 32 hex-символа (имя файла без `.mp3`).

### 3.8 Исполнитель

```
GET /+/music/artist/{id}
GET /+/music/artist/{name}        (URL-encoded, регистр важен)
```

Ответ: `{ data: Artist }`.

**Грабли:** `artist/1980` вернул артиста `id: 311` (`WaP.Ka4Ka.Ru`), а
`artist/1980/tracks/` — треки Sting (`id: 1980`). То есть путь с числом
иногда трактуется как **id**, иногда как имя. Надёжнее: сначала получить
артиста из списка жанра (там есть и `id`, и `name`), затем запрашивать по `name`.

### 3.9 Треки исполнителя

```
GET /+/music/artist/{id или name}/tracks/?limit=50&offset=0
```

Ответ: `{ data: [Track] }` — **без `extra`**. Конец — `data.length < limit`.
Размер ответа большой (~280 КБ на 50 треков): не тянуть всё сразу.

### 3.10 Альбомы исполнителя

```
GET /+/music/artist/{id}/albums/
```

Ответ `{ data: [] }` — **почти всегда пусто**. Не строить на этом UI.
Альбомы исполнителя доступны только через HTML-страницу
`/music/artists/{name}` (блок `data-playlist`) или через поиск.

### 3.11 Рекомендации

```
GET /+/music/recommendation/?page=1&ret_json=1
```

Ответ: `{ data: [Track] }`. `page` — счётчик с 1. Без логина отдаёт треки,
но у части стоит `isRestricted: true` — такие надо **фильтровать**, они не
играют.

### 3.12 Жанры (список)

Отдельного JSON нет. Источник — HTML главной страницы `https://my.mail.ru/music`,
блок `<script type="text/plain" class="b-page-config">`, поле `tags`:

```json
"tags": [{ "keyword": "rock", "name": "rock", "id": 295024,
           "url": "/music/genre/rock", "title": "Rock" }, ...]
```

**33 жанра** (проверено, полный список):

```
relax (Релакс)          hiphop (Hiphop)         holiday (Праздничная)
oldies (Романтика)      romantic (Romantic)     nostalgy (Ностальгия)
lofi (Lofi)             kinder (Детская)        discorock (Discorock)
classic (Классика)      jazz (Jazz)             alternative (Alternative)
soul (Soul)             rap (Rap)               audiobook (Аудиокнига)
instrumental (Инструментальная)                 soundtrack (Саундтрек)
electronic (Electronic) trance (Trance)         chanson (Шансон)
dubstep (Dubstep)       trap (Trap)             metal (Metal)
disco (Диско)           indie (Indie)           rock (Rock)
trip-hop (Путешествие)  house (House)           pop (Pop)
experimental (Experimental)                     punk (Punk)
easy listening (Лёгкая музыка)                  blues (Blues)
```

Список зашит в `assets/genres.json` (генерируется из этой страницы, чтобы
не тянуть 500 КБ HTML на старте).

### 3.13 Каталог жанра (описание)

```
GET /+/music/tag/{keyword}/
```

Ответ: `{ data: { keyword, name, similars: [{keyword,name,id}], id, description: {short, full}, urls: {cover, coverRaw, shareCover, squareCover} } }`

`similars` — похожие жанры, годится для «соседних» чипов в UI.

---

## 4. Модель Track (JSON, проверено)

```json
{
  "isRestricted": false,
  "hasText": false,
  "owner": { "id": 151528930, "dir": "/mail/2261718/", "auid": "...",
             "name": { "full": "..." }, "email": "...", "isVip": true,
             "avatar": { "url": { "size45": "...", "size90": "...",
                                  "size180": "...", "size600": "..." } } },
  "urlId": "filon-af-friend-from-planet-k2-18-b-...",
  "trackId": 142585675,
  "playCount": 163,
  "name": "Friend from Planet K2-18 b",
  "duration": { "second": 748, "string": "12:28" },
  "createTime": 1794821076,
  "size": 30110510,
  "fileId": "2cce8eeef63b1c9630070efd2dee19e4",
  "artist": { "url": null, "name": "Filon AF", "id": 21338277,
              "urls": { "page": null, "avatar90": null, "avatar180": null,
                        "avatar600": null, "community": "artist_..." } },
  "album": { "urlId": null, "name": null },
  "url": {
    "cover": "https://content-10.foto.my.mail.ru/...",
    "trackCover": "...", "albumCover": "...", "filedAlbumCover": "...",
    "file": "//moosic.my.mail.ru/file/2cce8eeef63b1c9630070efd2dee19e4.mp3?k2=...",
    "filedTrackCover": "..."
  },
  "isLegal": false,
  "isHq": 1
}
```

Правила разбора:
* `url.file` — **протокол-относительный** (`//host/path`). Нормализовать в
  `https:`.
* `?k2=...` в `url.file` — **подпись, необязательная**: тот же файл скачивается
  и без неё (проверено, `206`). Не хранить k2 в кэше — он истекает.
* `isRestricted: true` → трек не играет, в UI показывать серым, не качать.
* `duration.second == 0` → длительность неизвестна, не блокировать скачивание.
* `artist.name` может быть пустым → показывать «Неизвестный исполнитель».
* `album.name == null` → не альбом, а одиночный трек.

## 5. Модель Playlist / Album (JSON)

Общие поля: `id` (строка!), `name`, `description`, `urlId` (человекочитаемый),
`urls`/`url` с обложками, `counts: { like, tracks, comment, ref, play }`,
`tagList: [{keyword, name, id}]`, `isAlbum`, `isDefault`, `albumYear`,
`times: { create, change }`.

Отличия:
* **Плейлист пользователя** — `owner: {...}` (как у Track). Ссылка:
  `/music/playlists/{urlId}-{id}`.
* **Альбом** — `isAlbum: true`, `group: { id, name, dir, avatar: {...} }`,
  `albumYear: 2001`. Ссылка: `/music/albums/...`.

Обложки: `url.cover` уже с размерами (`mw=154&mh=154`), `url.filed` —
подписанная надолго, `url.raw` — оригинал. В UI брать `cover`, для полного
экрана — `filed`.

## 6. Файлы: скачивание и потоковое воспроизведение

```
GET https://moosic.my.mail.ru/file/{fileId}.mp3
GET https://moosic.my.mail.ru/file/{fileId}.mp3?k2=<подпись>
```

Проверено на живом файле (30 110 510 байт):

| Свойство | Значение |
|---|---|
| Статус | `200` / `206` при `Range` |
| `Content-Type` | `audio/mpeg` |
| `Content-Length` | размер файла |
| `Accept-Ranges` | `bytes` |
| `ETag` | `"<fileId>"` |
| `Last-Modified` | есть |
| `HEAD` | **405 Method Not Allowed** — проверять размер только `GET` + `Range: bytes=0-0` |
| CORS | `Access-Control-Allow-Credentials: true`, `Methods: GET, POST, OPTIONS` |
| Авторизация | не нужна |
| 404 | пустое тело, `audio/mpeg` |

**Никогда не делать `HEAD`.** Наш код размера файла берёт из JSON (`size`)
или из `Content-Range` при частичном запросе.

### Поток и кэш

Схема MMMM: локальный HTTP-сервер `127.0.0.1` отдаёт
`/media/{fileId}.mp3`:
* файл в кэше → отдаём с диска, с поддержкой `Range` (перемотка мгновенная);
* файла нет → тянем с `moosic`, **одновременно** отдаём клиенту и пишем в
  кэш (tee), при обрыве продолжаем с `Range` от последнего байта.

Почему так, а не `<audio src="https://moosic...">`: без локального сервера
нет ни кэша, ни офлайна, ни кросс-доменных проблем при экспорте, и нельзя
подменить источник на локальный файл.

## 7. Поиск: HTML, без пагинации, с редиректом на артиста

Поиск — единственное место, где JSON нет вовсе.

```
GET https://my.mail.ru/music/search/{query}
```

**Сколько отдаёт — зависит от запроса** (проверено 2026-12-04):

| Запрос | Ответ | Уникальных треков |
|---|---|---|
| `filon` | 200 OK, обычная выдача | 18 |
| `lofi beats` | 200 OK, широкая выдача | 95 (100 блоков, 5 дублей) |
| `sting` | **301** → `/music/artists/Sting` | 219 (230 блоков) |
| `кино` | **301** → `/music/artists/Кино` | 231 (249 блоков) |

То есть первая версия разбора («ровно 18») была неверной: 18 — это частный
случай узкого запроса. Реальная картина:

* **обычный запрос** — от 18 до ~100 треков, сколько решит сайт;
* **запрос, похожий на имя артиста** — сайт отвечает `301` и уводит на
  страницу артиста, где лежат топ-треки, альбомы и похожие (200+).

Редирект — не ошибка, а **другой, более полезный экран**. Приложение следует
за ним (`HttpClient` делает это сам) и сообщает UI, что показало страницу
артиста, а не выдачу поиска.

**Пагинации по-прежнему нет.** `?page=2`, `?offset=18`, `?p=3`, `/music/search/filon/2` —
все отдают ту же первую страницу.

RPC `music.search` (`/cgi-bin/my/ajax?func_name=music.search&...`) требует
`mna`/`mnb` из `data-mru-fragment="client-server"`, которые у анонима пустые
→ `["AjaxResponse","Error"]`. **Без логина поиск через RPC невозможен.**

Отсюда архитектура поиска в MMMM:
1. **Локальный индекс** — по всему, что пользователь уже видел/сохранил.
   Мгновенный, без сети, главный путь.
2. **Сетевой поиск** — HTML-страница; число результатов не гарантировано,
   поэтому UI пишет «показано N», а не «найдено N».
3. **Поиск по жанру** — `tag/{keyword}` с полной пагинацией: у жанров
   каталог огромный, это лучший способ «копать» музыку без логина.

Парсинг HTML (проверено): треки лежат в
`<script class="data-song" type="text/plain">{...}</script>`, поля — те же,
что в JSON, но **все значения строками** (`"durationInSeconds": "155"`,
`"trackId": "50206511"`). Парсер обязан приводить типы, декодировать
HTML-сущности (`&quot;`, `&#039;`, `&amp;` — иначе в названиях приезжает
`STING &quot;SHAPE...&quot;`) и не падать на `"isHQ": 0`.

В проверке `lofi beats` от 26.12.2026 все 100 блоков `data-song` содержали
поле `file` с 32 шестнадцатеричными символами. Параметры URL, включая `k2`,
нельзя считать идентификаторами трека. Граница каждого блока — закрывающий
`</script>`: битый JSON в одном блоке не должен скрывать следующий трек.

## 8. Коды ответов, встреченные на практике

| Код | Когда | Что делать |
|---|---|---|
| 200 | норма | разбирать |
| 206 | `Range` на mp3 | продолжать |
| 301 | `/music/playlists/...` без `urlId` | следовать за `Location` |
| 401 | `top_listeners`, `auto_playlist` | не использовать без логина |
| 404 | нет маршрута / нет файла | показать «не найдено», не ретраить |
| 405 | `HEAD` на mp3 | использовать `Range: bytes=0-0` |
| 500 | `artist/{id}/playlists/` | не использовать |
| 502 | `/cgi-bin/my/ajax` с неверными параметрами | не использовать |

## 9. Ограничения и вежливость

* `extra.total` у жанров = 10000 (потолок, не реальность).
* Размер страницы поиска ~330 КБ HTML, каталога жанра ~550 КБ — не тянуть
  их в цикле без нужды.
* Между запросами каталога держать паузу не менее 150 мс при массовом
  обходе (импорт жанра целиком), иначе mail.ru начинает отдавать 5xx.
* Кэш каталога: 10–15 минут для списков, 24 часа для метаданных трека
  (название/длительность не меняются, `playCount` — меняется).
* `User-Agent` — честный, вида `MMMM/0.1 (+https://github.com/...)`. Не
  притворяться браузером без нужды; на JSON-эндпоинтах это не требуется.

## 10. Что проверено, а что нет

**Проверено запросами:** все эндпоинты §3, модель §4–5, файлы §6, поиск §7,
коды §8.

**Не проверено (использовать осторожно):**
* Поведение при очень больших `offset` (например `offset=9990` у жанра) —
  вероятен пустой ответ, обрабатывать как конец.
* Стабильность `//moosic...?k2=` во времени — поэтому k2 не кэшировать.
* `artist/{id}/albums/` — вернул пусто на двух артистах; считать ненадёжным.
* Rate-limit: точный порог неизвестен, эмпирическое правило — 150 мс.
