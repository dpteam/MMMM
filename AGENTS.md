# AGENTS.md — правила для агентов и людей

Проект: **MMMM — My Mir Mail Music**. Клиент Музыки Mail.Ru для Windows и
Android на .NET: каталог с жанрами, списками и поиском, кэш файлов,
скачивание и локальная библиотека.

* Разбор API (единственный источник правды по сети):
  [`docs/research/mailru-music-api.md`](docs/research/mailru-music-api.md)
* Архитектура: [`docs/architecture.md`](docs/architecture.md)
* Грабли, добытые кровью: [`docs/pitfalls.md`](docs/pitfalls.md)

---

## Жёсткие ограничения

1. **Три проекта, одна логика.**
   * `src/MMMM.Core` — `net10.0`, без UI, без платформенных API.
   * `src/MMMM.Desktop` — `net10.0-windows`, WinForms только как хост окна.
   * `src/MMMM.Android` — `net10.0-android`, Activity только как хост WebView.
   Любая логика про музыку живёт **только** в Core. Если в UI-проекте
   появился `HttpClient` к mail.ru — это ошибка, а не оптимизация.

2. **Один UI на всех.** `web/` — общий HTML/CSS/JS. Платформа отличается
   только мостом:
   * Windows: `chrome.webview.postMessage`;
   * Android: `WebView.addJavascriptInterface`.
   Разница спрятана в `web/js/bridge.js` за двумя функциями
   (`send`/`onMessage`). UI не знает, где он запущен.

3. **Никакого NuGet, кроме явно перечисленного.**
   * Desktop: `Microsoft.Web.WebView2` — единственный пакет.
   * Android: только то, что даёт SDK из коробки.
   * Core: **только BCL**. Ни SQLite, ни Newtonsoft — `System.Text.Json` и
     собственное файловое хранилище.
   Причина: чем меньше зависимостей, тем меньше «на телефоне не собирается».

4. **Авторизации нет и не будет.** Всё работает анонимно:
   каталог — JSON `/+/music/*`, файлы — `moosic.my.mail.ru`, поиск — HTML
   (18 треков, честно помечать). Не писать код логина, куки и OAuth.

5. **Не выдумывать поля API.** Поля берутся из разбора API. Нет поля — сначала
   `curl`, потом код, потом дописать разбор.

6. **`HEAD` к mp3 запрещён** (405). Размер — из JSON или через
   `Range: bytes=0-0`.

7. **Воспроизведение — только через локальный сервер.** `<audio src="https://moosic...">`
   запрещён: без своего сервера нет ни кэша, ни офлайна.

8. **Потоки именуются**, `IsBackground = true`, I/O — `async` с
   `CancellationToken`. UI-поток не блокировать никогда.

9. **Каждый ответ моста — ровно один и всегда.** Обработчик не имеет права
   выйти, не отправив ни `ok`, ни `error`: иначе кнопка навсегда остаётся
   в состоянии «…» (грабля AutoZapret, стоившая часа диагностики).

10. **Не коммитить сгенерированное.** `bin/`, `obj/`, `assets/icon/*.png`,
    скачанный WebView2 SDK — в `.gitignore`. В репозитории — только исходники
    и скрипты, которые это восстанавливают.

---

## Структура

```
MMMM/
├── assets/              иконки, логотип, жанры, переводы
├── docs/                архитектура, API, грабли
├── src/
│   ├── MMMM.Core/       модели, API-клиент, кэш, скачивание, библиотека
│   ├── MMMM.Desktop/    WinForms + WebView2
│   └── MMMM.Android/    Activity + WebView
├── web/                 общий UI (html, css, js, i18n)
├── tools/               сборка, иконки, проверки
└── MMMM.sln
```

---

## Протокол моста

Полный контракт — `src/MMMM.Core/Ipc/BridgeContract.cs`. Кратко:

```
запрос : { cmd: "catalog.genre.tracks", id: "42", keyword: "rock", offset: 0, limit: 50 }
ответ  : { id: "42", ok: true,  data: {...} }
       | { id: "42", ok: false, error: { code: "network", message: "..." } }
событие: { event: "download.progress", data: {...} }
```

* Имена команд — только строчные, через точку.
* Новая команда = новая константа в `BridgeContract.Commands` **и** ветка
  в обработчике **и** строка в `web/js/api.js`. Три места, всегда вместе.
* Коды ошибок — из `BridgeContract.ErrorCodes`, не произвольные строки.

---

## Стиль кода

* Namespace: `MMMM.Core.<Area>` (`Models`, `Api`, `Cache`, `Storage`,
  `Download`, `Server`, `Search`, `Ipc`).
* Поля публичных DTO — публичные **поля**, не свойства: сериализуются
  одинаково, а `record`/init-свойства тянут лишнюю церемонию.
* Никаких `Console.WriteLine` из Core — только `Log`.
* Логи: категория 3–6 символов (`API`, `CACHE`, `DL`, `SRV`, `LIB`).
* Комментарии — по-русски, объясняют **почему**, а не что. Комментарий
  «увеличиваем i на 1» не нужен; «k2 истекает, поэтому не кэшируем» — нужен.
* Все блокировки — `lock` на приватном объекте, без I/O внутри.

---

## Сборка

```bat
build.cmd                    :: Core + Desktop, быстрая сборка
publish.cmd                  :: self-contained single-file exe для Windows
tools\build-android.cmd      :: APK (нужен Android SDK)
tools\make-icons.ps1         :: PNG/ICO из assets\logo.svg
tools\check.ps1              :: проверки: сборка, кодировки, контракт моста
```

Android SDK на машине разработчика: `C:\Android\sdk` (переменная
`ANDROID_HOME` не задана, скрипт подставляет путь сам).

---

## Безопасность и вежливость к чужому серверу

* `User-Agent: MMMM/<версия>` — честный, не притворяться браузером.
* Массовый обход каталога — пауза ≥ 150 мс между запросами.
* Кэш каталога: 10–15 минут для списков, 24 часа для метаданных трека.
* Никаких параллельных «качалок» сверх `MaxParallelDownloads`.
* Путь из сети (имя файла, urlId) не попадает в путь на диске без
  нормализации: иначе `..` и `:` ломают и Windows, и Android.
* Ничего не пишем в чужие каталоги: только свой кэш и выбранный пользователем
  каталог экспорта.