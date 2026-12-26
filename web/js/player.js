/* =====================================================================
   player.js — один <audio>, очередь, shuffle/repeat, прогресс, Media Session.

   Воспроизведение идёт ТОЛЬКО через локальный сервер (player.mediaUrl):
   он же кэш и офлайн. Прямой src на moosic.my.mail.ru запрещён.
   ===================================================================== */

(function (global) {
  'use strict';

  var api = global.api;
  var AppState = global.AppState;

  var audio = null;
  var els = {};

  var queue = [];
  var index = -1;
  var currentTrack = null;

  var shuffle = false;
  var shuffleOrder = [];
  var shufflePos = 0;
  var repeat = 'off';

  var loadToken = 0;
  // Какому loadToken принадлежит текущий audio.src. 0 — источника нет:
  // запоздавшие error/timeupdate от старого src не должны трогать новый трек.
  var srcToken = 0;
  var failStreak = 0;
  var restrictedSkips = 0;
  var currentAuto = false;
  var seeking = false;
  var pendingAutoplay = false;
  var errorHandledFor = 0;

  var T = function (key, fallback) { return fallback != null ? fallback : key; };
  var toast = function () {};
  var saveSettings = function () {};
  var onTrack = function () {};
  var onQueueClick = function () {};
  var onMore = function () {};
  var onSaved = function () {};
  var demoMode = false;

  // Защита от двойного клика: второй запрос к мосту, пока первый не ответил,
  // создаёт в библиотеке дубль, а в очереди загрузок — две задачи на один файл.
  var saveBusy = false;
  var downloadBusy = false;

  /* -------------------------------------------------------------------
     Утилиты
     ------------------------------------------------------------------- */

  function fmtTime(sec) {
    sec = Math.max(0, Math.floor(sec || 0));
    var m = Math.floor(sec / 60);
    var s = sec % 60;
    return m + ':' + (s < 10 ? '0' : '') + s;
  }

  function setRangeFill(el, percent) {
    if (!el) return;
    var p = Math.max(0, Math.min(100, percent));
    el.style.setProperty('--val', p.toFixed(2) + '%');
  }

  /* Эквалайзер живёт в AudioContext, который создан до первого клика и
     стартует «спящим». Будим его синхронно внутри жеста (клик, кнопка,
     выбор трека), не полагаясь на событие play: оно приходит уже после
     жеста, и на Android WebView resume() оттуда может не сработать. */
  function resumeEqualizer() {
    if (global.Equalizer && typeof global.Equalizer.resume === 'function') {
      try { global.Equalizer.resume(); } catch (e) { /* звук важнее эквалайзера */ }
    }
  }

  /* Остановить звук и отцепить старый источник. Нужно ДО await mediaUrl:
     пока мост отвечает, старый трек не должен играть и присылать события. */
  function stopSource() {
    srcToken = 0;
    try {
      audio.pause();
      audio.removeAttribute('src');
      audio.load();
    } catch (e) { /* ничего не поделать */ }
  }

  function setPlayingUI(playing, stopped) {
    if (els.player) els.player.classList.toggle('is-playing', !!playing);
    if (els.play) {
      els.play.setAttribute('aria-label', playing ? T('track.pause') : T('track.play'));
    }
    syncActions();
    onTrack(currentTrack, !!playing);
    try {
      if (global.navigator && 'mediaSession' in navigator) {
        navigator.mediaSession.playbackState = playing ? 'playing' : 'paused';
      }
    } catch (e) { /* старый WebView — молча живём дальше */ }

    // Android: поднять foreground-сервис, пока играет музыка.
    //
    // Без него система выгружает процесс через несколько минут после
    // свёртывания, и звук обрывается — при том что «плеер работает».
    // На Windows команда ничего не делает.
    //
    // Ошибку глотаем осознанно: если сервис не стартовал (нет разрешения),
    // музыка всё равно играет, пока приложение на экране. Падать из-за
    // этого нельзя.
    try {
      if (global.api && typeof api.setPlaying === 'function') {
        var cur = stopped ? null : currentTrack;

        api.setPlaying(!!playing, {
          title: cur ? (cur.title || '') : '',
          artist: cur ? (cur.artist || '') : '',
          coverUrl: cur ? (cur.coverUrl || '') : '',
          durationMs: (audio && isFinite(audio.duration)) ? Math.round(audio.duration * 1000) : 0,
          positionMs: audio ? Math.round(audio.currentTime * 1000) : 0
        }).catch(function () { /* не критично */ });
      }
    } catch (e) { /* старый мост — молча живём дальше */ }
  }

  /* -------------------------------------------------------------------
     Очередь
     ------------------------------------------------------------------- */

  function buildShuffle() {
    shuffleOrder = [];
    for (var i = 0; i < queue.length; i++) shuffleOrder.push(i);
    for (var j = shuffleOrder.length - 1; j > 0; j--) {
      var k = Math.floor(Math.random() * (j + 1));
      var tmp = shuffleOrder[j];
      shuffleOrder[j] = shuffleOrder[k];
      shuffleOrder[k] = tmp;
    }
    // Текущий трек ставим первым: следующий «вперёд» не должен быть им же.
    var pos = shuffleOrder.indexOf(index);
    if (pos > 0) {
      shuffleOrder.splice(pos, 1);
      shuffleOrder.unshift(index);
    }
    shufflePos = 0;
  }

  function syncQueueState() {
    AppState.set({
      queue: queue.slice(),
      currentIndex: index
    });
  }

  function setQueue(tracks, startIndex) {
    queue = (tracks || []).slice();
    index = Number.isInteger(startIndex) && startIndex >= 0 && startIndex < queue.length
      ? startIndex : (queue.length ? 0 : -1);
    failStreak = 0;
    restrictedSkips = 0;
    pendingAutoplay = false;
    buildShuffle();
    syncQueueState();
    if (queue.length) {
      load(queue[index], false, false);
    } else {
      currentTrack = null;
      renderNow(null);
      stop();
    }
  }

  function goTo(i, auto, chain) {
    if (!Number.isInteger(i) || i < 0 || i >= queue.length) return;
    index = i;

    // Синхронизируем позицию в перемешанном порядке.
    //
    // Без этого next()/prev() двигались от старой позиции: выбрал в списке
    // трек №15 при включённом shuffle — «следующий» играл элемент по
    // устаревшему указателю, часто тот же самый или уже сыгранный.
    if (shuffle && shuffleOrder.length === queue.length) {
      var pos = shuffleOrder.indexOf(i);
      if (pos >= 0) shufflePos = pos;
    }

    syncQueueState();
    load(queue[index], !!auto, !!chain);
  }

  /* -------------------------------------------------------------------
     Загрузка трека
     ------------------------------------------------------------------- */

  function renderNow(track) {
    syncActions();

    if (!track) {
      els.title.textContent = '—';
      els.artist.textContent = '';
      els.coverImg.hidden = true;
      els.coverImg.removeAttribute('src');
      els.cover.classList.remove('is-broken');
      els.dur.textContent = '0:00';
      els.cur.textContent = '0:00';
      els.seek.value = 0;
      setRangeFill(els.seek, 0);
      return;
    }

    els.title.textContent = track.title || '';
    els.artist.textContent = track.artist || T('track.unknownArtist');
    els.dur.textContent = track.durationText || fmtTime(track.durationSeconds);

    // Время и полоса сбрасываются при смене трека.
    //
    // Раньше они обновлялись только событием timeupdate, которого может не
    // быть вовсе: автоплей заблокирован, трек недоступен, ошибка сети. Тогда
    // новый трек показывался со временем и позицией предыдущего — «2:34» и
    // полоса на 60 % у трека, который ещё не начинался.
    if (!demoMode && els.seek) {
      els.cur.textContent = '0:00';
      els.seek.value = 0;
      setRangeFill(els.seek, 0);
    }

    // Демо: полоса заполнена на треть, чтобы было видно, как она выглядит.
    if (demoMode && els.seek) {
      els.seek.value = 320;
      setRangeFill(els.seek, 32);
      els.cur.textContent = fmtTime((track.durationSeconds || 200) * 0.32);
    }

    var url = safeImage(track.coverUrl);
    if (url) {
      els.coverImg.src = url;
      els.coverImg.hidden = false;
      els.cover.classList.remove('is-broken');
    } else {
      els.coverImg.hidden = true;
      els.coverImg.removeAttribute('src');
    }

    updateMediaSession(track);
  }

  function safeImage(url) {
    if (!url) return '';
    var s = String(url);
    if (/^https?:\/\//i.test(s)) return s;
    return '';
  }

  async function load(track, auto, chain) {
    var token = ++loadToken;
    currentTrack = track;
    currentAuto = !!auto;
    errorHandledFor = 0;
    pendingAutoplay = false;

    // Ручной выбор трека (клик в списке, кнопка next/prev) начинает новую
    // цепочку: счётчики прошлых ошибок к нему не относятся. Цепочка skip
    // (chain) и автопереход сохраняют failStreak/restrictedSkips.
    if (!auto && !chain) {
      failStreak = 0;
      restrictedSkips = 0;
    }

    // Не показываем в шторке каждую пропущенную строку длинной очереди.
    if (!demoMode && track && (track.isRestricted || !track.fileId)) {
      skipRestricted(token);
      return;
    }
    renderNow(track);
    AppState.set({ playing: false });
    setPlayingUI(false);

    // Жест пользователя жив только здесь, до первого await: будим
    // AudioContext синхронно, пока браузер ещё считает это жестом.
    resumeEqualizer();

    // Старый трек глушим сразу, не дожидаясь ответа моста: иначе он
    // продолжает играть и присылать ended/error, пока грузится новый.
    stopSource();

    if (!track) return;

    if (demoMode) {
      // В демо нет локального сервера: показываем «сейчас играет», чтобы
      // можно было оценить вёрстку, но звука не будет.
      AppState.set({ playing: true });
      setPlayingUI(true);
      return;
    }

    try {
      var res = await api.mediaUrl(track.fileId);
      if (token !== loadToken) return;

      var url = typeof res === 'string' ? res : (res && (res.url || res.Url)) || '';
      if (!url) throw { code: 'not_found', message: '' };

      audio.src = url;
      srcToken = token;
      audio.load();

      try {
        await audio.play();
      } catch (err) {
        if (token !== loadToken) return;
        // Событие error уже обработало этот же сбой — не пропускаем дважды.
        if (errorHandledFor === token) return;
        if (err && err.name === 'NotAllowedError') {
          // Автоплей запрещён политикой WebView — не падаем, просим нажать play.
          pendingAutoplay = true;
          toast(T('player.autoplayBlocked'), 'warn');
          return;
        }
        if (err && err.name === 'AbortError') {
          // Это не запрет автозапуска: так play() отменяется при нашем же
          // pause()/переключении трека. Молчим и не сбиваем состояние.
          return;
        }
        failLoad(token, err);
        return;
      }
      if (token !== loadToken) return;
      pendingAutoplay = false;
      resumeEqualizer();
    } catch (e) {
      if (token !== loadToken) return;
      failLoad(token, e);
    }
  }

  function failLoad(token, e) {
    if (token !== loadToken) return;
    if (errorHandledFor === token) return;
    errorHandledFor = token;

    var code = (e && typeof e.code === 'string' && e.code) ? e.code : '';
    if (!code) code = (e && e.name === 'NotSupportedError') ? 'unavailable' : 'unknown';

    // При серии одинаковых ошибок не сыпем одинаковыми тостами.
    if (failStreak === 0) toast(T('error.' + code, T('error.unknown')), 'error');
    skipAfterError();
  }

  /// Ограниченный трек — не ошибка сети: просто переходим дальше, не
  /// тратя лимит failStreak. Но если вся очередь из ограниченных, после
  /// полного круга останавливаемся, а не крутимся вечно.
  function skipRestricted(token) {
    if (token !== loadToken) return;
    restrictedSkips++;
    if (restrictedSkips === 1) toast(T('track.restricted'), 'warn');
    if (queue.length <= 1 || restrictedSkips >= queue.length) {
      restrictedSkips = 0;
      stop();
      return;
    }
    // Предотвращаем переполнение стека при длинной цепочке пропусков.
    if (queue.length > 100) {
      Promise.resolve().then(function () { if (token === loadToken) next(currentAuto, true, true); });
    } else next(currentAuto, true, true);
  }

  /* Один битый трек не должен останавливать очередь, но и перебор всех
     подряд битых тоже не нужен: на плейлисте из недоступных треков это
     превращается в полсотни запросов и полсотни тостов. После трёх
     неудач подряд честно останавливаемся и говорим один раз. */
  var MAX_FAIL_STREAK = 3;

  function skipAfterError() {
    failStreak++;
    if (queue.length <= 1 || failStreak >= MAX_FAIL_STREAK || failStreak >= queue.length) {
      if (failStreak > 1) toast(T('player.queueUnavailable'), 'warn');
      failStreak = 0;
      stop();
      return;
    }
    next(currentAuto, true, true);
  }

  function stop() {
    // Увеличиваем токен: ответ mediaUrl для остановленного трека не должен
    // запустить его после stop().
    loadToken++;
    pendingAutoplay = false;
    errorHandledFor = 0;
    restrictedSkips = 0;
    stopSource();
    if (currentTrack && (currentTrack.isRestricted || !currentTrack.fileId)) {
      var playable = queue.findIndex(function (t) { return t && !t.isRestricted && t.fileId; });
      index = playable;
      currentTrack = queue[playable] || null;
      syncQueueState();
      renderNow(currentTrack);
    }
    AppState.set({ playing: false });
    setPlayingUI(false, true);
  }

  /* -------------------------------------------------------------------
     Управление
     ------------------------------------------------------------------- */

  /* Запуск/докрутка уже загруженного источника по жесту. Все отказы
     разбираем по имени: AbortError — не ошибка (нас прервали), NotAllowed —
     автозапуск заблокирован, NotSupported — битый источник/404. */
  function playWithFeedback() {
    var token = loadToken;
    resumeEqualizer();
    return audio.play().then(function () {
      if (token !== loadToken) return;
      pendingAutoplay = false;
      resumeEqualizer();
    }).catch(function (e) {
      if (token !== loadToken) return;
      var name = e && e.name;
      if (name === 'AbortError') return;
      if (name === 'NotAllowedError') {
        pendingAutoplay = true;
        toast(T('player.autoplayBlocked'), 'warn');
        return;
      }
      if (name === 'NotSupportedError') {
        if (!currentTrack) return;
        if (errorHandledFor === token) return;
        errorHandledFor = token;
        toast(T('player.unavailable'), 'error');
        skipAfterError();
        return;
      }
      toast(T('player.autoplayBlocked'), 'warn');
    });
  }

  function toggle() {
    if (!currentTrack) {
      toast(T('player.noTrack'), 'info');
      return;
    }
    if (demoMode) {
      var nextState = !AppState.get().playing;
      AppState.set({ playing: nextState });
      setPlayingUI(nextState);
      return;
    }

    // Будим эквалайзер прямо в жесте: обработчик play сработает уже вне
    // пользовательского активационного окна.
    resumeEqualizer();

    // После stop() источника нет: audio.play() отклонится с
    // NotSupportedError, и пользователь увидит «Автозапуск запрещён» —
    // хотя нажал play. Правильно — перезагрузить текущий трек.
    var hasSource = !!(audio.src || audio.currentSrc);

    if (pendingAutoplay) {
      pendingAutoplay = false;
      if (!hasSource) {
        load(currentTrack, false, false);
        return;
      }
      playWithFeedback();
      return;
    }
    if (audio.paused) {
      if (!hasSource) {
        load(currentTrack, false, false);
        return;
      }
      playWithFeedback();
    } else {
      audio.pause();
    }
  }

  /* force — пропустить ветку repeat=one (после ошибки/ограниченного трека),
     chain — продолжение цепочки skip, не сбрасывать её счётчики. */
  function next(auto, force, chain) {
    if (!queue.length) return;

    if (auto && repeat === 'one' && !force) {
      // Повтор одного трека НЕ должен применяться к треку, который только
      // что упал: он упадёт снова, и плеер замолчит навсегда — ни следующего
      // трека, ни остановки с сообщением. При ошибке идём обычным путём.
      if (failStreak === 0 && restrictedSkips === 0) {
        audio.currentTime = 0;
        playWithFeedback();
        return;
      }
    }

    var target = -1;

    if (shuffle && shuffleOrder.length === queue.length) {
      shufflePos++;
      if (shufflePos >= shuffleOrder.length) {
        if (repeat === 'all' || !auto) {
          buildShuffle();
          shufflePos = shuffleOrder.length > 1 ? 1 : 0;
        } else {
          stop();
          return;
        }
      }
      target = shuffleOrder[shufflePos];
    } else {
      target = index + 1;
      if (target >= queue.length) {
        if (repeat === 'all' || !auto) {
          target = 0;
        } else {
          stop();
          return;
        }
      }
    }

    goTo(target, !!auto, !!chain);
  }

  function prev() {
    if (!queue.length) return;

    // «Предыдущий» в первые секунды трека — это предыдущий трек,
    // позже — перемотка в начало. Так ведёт себя любой плеер.
    if (audio.currentTime > 3 && !audio.paused) {
      audio.currentTime = 0;
      return;
    }

    var target;
    if (shuffle && shuffleOrder.length === queue.length) {
      shufflePos--;
      if (shufflePos < 0) {
        buildShuffle();
        shufflePos = shuffleOrder.length - 1;
      }
      target = shuffleOrder[shufflePos];
    } else {
      target = index - 1;
      if (target < 0) target = queue.length - 1;
    }

    goTo(target, false, false);
  }

  function seekRatio(ratio) {
    if (!audio.duration || !isFinite(audio.duration)) return;
    audio.currentTime = Math.max(0, Math.min(audio.duration, audio.duration * ratio));
  }

  function setVolume(v, persist) {
    v = Math.max(0, Math.min(1, Number(v) || 0));
    audio.volume = v;
    if (els.vol) {
      els.vol.value = Math.round(v * 100);
      setRangeFill(els.vol, v * 100);
    }
    AppState.set({ volume: v });
    if (persist !== false) {
      saveSettings({ volume: v });
    }
  }

  function setShuffle(on) {
    shuffle = !!on;
    if (shuffle) buildShuffle();
    if (els.shuffle) {
      els.shuffle.classList.toggle('is-on', shuffle);
      els.shuffle.setAttribute('aria-pressed', shuffle ? 'true' : 'false');
    }
    AppState.set({ shuffle: shuffle });
  }

  function applyRepeat(mode) {
    repeat = mode === 'all' || mode === 'one' ? mode : 'off';
    if (els.repeat) {
      els.repeat.classList.toggle('is-on', repeat !== 'off');
      els.repeat.setAttribute('aria-pressed', repeat !== 'off' ? 'true' : 'false');
      els.repeat.setAttribute(
        'aria-label',
        repeat === 'one' ? T('player.repeat.one')
          : repeat === 'all' ? T('player.repeat.all') : T('player.repeat.off')
      );
    }
    if (els.repeatOne) els.repeatOne.hidden = repeat !== 'one';
    AppState.set({ repeat: repeat });
  }

  function cycleRepeat() {
    applyRepeat(repeat === 'off' ? 'all' : repeat === 'all' ? 'one' : 'off');
  }

  /* -------------------------------------------------------------------
     Действия с текущим треком: сердце, загрузка, «…»
     ------------------------------------------------------------------- */

  function findInQueue(fileId) {
    for (var i = 0; i < queue.length; i++) {
      if (queue[i] && queue[i].fileId === fileId) return queue[i];
    }
    return null;
  }

  /* Кнопки в плеере — не только действие, но и индикатор: залитое сердце
     значит «трек в библиотеке», галочка — «файл уже в кэше». Показываем
     ровно то, что известно о текущем треке. Без трека кнопки гасим:
     нажимать в пустоту нечего, а «сохранить неизвестно что» — тем более. */
  function syncActions() {
    var track = currentTrack;

    if (els.save) {
      var saved = !!(track && track.isSaved);
      els.save.classList.toggle('is-on', saved);
      els.save.setAttribute('aria-pressed', saved ? 'true' : 'false');
      // Подпись для скринридера — по состоянию: «В библиотеку» / «В библиотеке».
      els.save.setAttribute('aria-label', saved ? T('track.saved') : T('player.save'));
      els.save.disabled = !track;
    }

    if (els.download) {
      var cached = !!(track && track.isCached);
      els.download.classList.toggle('is-on', cached);
      els.download.setAttribute('aria-pressed', cached ? 'true' : 'false');
      els.download.disabled = !track;
    }

    if (els.more) els.more.disabled = !track;
  }

  async function toggleSaveCurrent() {
    var track = currentTrack;
    if (!track || !track.fileId || saveBusy) return;

    var nextSaved = !track.isSaved;
    saveBusy = true;
    try {
      if (!demoMode) {
        if (nextSaved) await api.libraryAdd(track);
        else await api.libraryRemove(track.fileId);
      }
    } catch (e) {
      toast(T('error.' + ((e && e.code) || 'unknown'), T('error.unknown')), 'error');
      return;
    } finally {
      saveBusy = false;
    }

    track.isSaved = nextSaved;
    // Тот же трек живёт в очереди отдельным объектом только теоретически,
    // но если разъедется — при переключении трека сердце «мигнёт» обратно.
    var copy = findInQueue(track.fileId);
    if (copy && copy !== track) copy.isSaved = nextSaved;

    syncActions();
    toast(nextSaved ? T('toast.addedToLibrary') : T('toast.removedFromLibrary'),
      nextSaved ? 'success' : 'info');

    // Список на экране хранит свою копию трека — пусть app.js её поправит.
    onSaved(track, nextSaved);
  }

  async function downloadCurrent() {
    var track = currentTrack;
    if (!track || !track.fileId || downloadBusy) return;

    if (track.isRestricted) {
      toast(T('track.restricted'), 'warn');
      return;
    }

    downloadBusy = true;
    var accepted = true;
    try {
      if (!demoMode) {
        var result = await api.downloadEnqueue([track]);
        accepted = !!(result && result.accepted);
      }
    } catch (e) {
      toast(T('error.' + ((e && e.code) || 'unknown'), T('error.unknown')), 'error');
      return;
    } finally {
      downloadBusy = false;
    }

    // Повторный экспорт из кэша разрешён. Галочку зажигает download.done.
    toast(accepted ? T('toast.downloadQueued') : T('toast.nothingToDownload'),
      accepted ? 'success' : 'info');
  }

  function openCurrentMenu() {
    if (!currentTrack) return;
    onMore(currentTrack);
  }

  /* -------------------------------------------------------------------
     Media Session (может отсутствовать на старом Android WebView)
     ------------------------------------------------------------------- */

  function updateMediaSession(track) {
    try {
      if (!('mediaSession' in navigator)) return;

      if (typeof global.MediaMetadata === 'function') {
        var art = [];
        var cover = safeImage(track && track.coverUrl);
        if (cover) art.push({ src: cover, sizes: '300x300', type: 'image/jpeg' });
        navigator.mediaSession.metadata = new global.MediaMetadata({
          title: (track && track.title) || '',
          artist: (track && track.artist) || '',
          album: (track && track.album) || '',
          artwork: art
        });
      }

      var actions = {
        play: function () {
          if (!currentTrack) return;
          resumeEqualizer();
          if (audio.paused || pendingAutoplay) toggle();
        },
        pause: function () { audio.pause(); },
        previoustrack: prev,
        nexttrack: function () { next(false); },
        seekbackward: function () { audio.currentTime = Math.max(0, audio.currentTime - 10); },
        seekforward: function () { audio.currentTime = Math.min(audio.duration || 0, audio.currentTime + 10); }
      };

      for (var name in actions) {
        if (!Object.prototype.hasOwnProperty.call(actions, name)) continue;
        try {
          navigator.mediaSession.setActionHandler(name, actions[name]);
        } catch (e) {
          // Не все действия поддерживаются — пропускаем по одному.
        }
      }
    } catch (e) {
      /* Media Session — необязательная роскошь */
    }
  }

  /* -------------------------------------------------------------------
     Инициализация
     ------------------------------------------------------------------- */

  function init(opts) {
    opts = opts || {};
    T = opts.t || T;
    toast = opts.toast || toast;
    saveSettings = opts.saveSettings || saveSettings;
    onTrack = opts.onTrack || onTrack;
    onQueueClick = opts.onQueue || onQueueClick;
    onMore = opts.onMore || onMore;
    onSaved = opts.onSaved || onSaved;
    demoMode = !!opts.demo;

    els.player = document.getElementById('player');
    els.cover = document.getElementById('pl-cover');
    els.coverImg = document.getElementById('pl-cover-img');
    els.title = document.getElementById('pl-title');
    els.artist = document.getElementById('pl-artist');
    els.shuffle = document.getElementById('pl-shuffle');
    els.prev = document.getElementById('pl-prev');
    els.play = document.getElementById('pl-play');
    els.next = document.getElementById('pl-next');
    els.repeat = document.getElementById('pl-repeat');
    els.repeatOne = document.getElementById('pl-repeat-one');
    els.seek = document.getElementById('pl-seek');
    els.cur = document.getElementById('pl-cur');
    els.dur = document.getElementById('pl-dur');
    els.vol = document.getElementById('pl-vol');
    els.queueBtn = document.getElementById('pl-queue');
    els.save = document.getElementById('pl-save');
    els.download = document.getElementById('pl-download');
    els.more = document.getElementById('pl-more');

    // Обложка с чужого CDN может не загрузиться — не показываем битую.
    if (els.coverImg) {
      els.coverImg.addEventListener('error', function () {
        els.coverImg.hidden = true;
        els.cover.classList.add('is-broken');
      });
    }

    // Один-единственный <audio>, создаётся здесь, а не в разметке.
    audio = new Audio();
    audio.preload = 'metadata';

    // Эквалайзер подключается ДО первого src: createMediaElementSource
    // запоминает «чистоту» элемента на момент подключения, а crossOrigin
    // должен стоять раньше загрузки потока.
    if (global.Equalizer) {
      global.Equalizer.attach(audio);
    }

    var startVolume = typeof opts.volume === 'number' ? opts.volume : 0.8;
    audio.volume = Math.max(0, Math.min(1, startVolume));
    if (els.vol) {
      els.vol.value = Math.round(audio.volume * 100);
      setRangeFill(els.vol, audio.volume * 100);
    }

    /* --- кнопки --- */
    els.play.addEventListener('click', toggle);
    els.prev.addEventListener('click', prev);
    els.next.addEventListener('click', function () { next(false); });
    els.shuffle.addEventListener('click', function () { setShuffle(!shuffle); });
    els.repeat.addEventListener('click', cycleRepeat);
    if (els.queueBtn) els.queueBtn.addEventListener('click', function () { onQueueClick(); });

    // Сердце не должно мешать воспроизведению: клик по нему не трогает <audio>
    // и не останавливает текущий трек — только сохраняет/убирает из библиотеки.
    if (els.save) els.save.addEventListener('click', function () { toggleSaveCurrent(); });
    if (els.download) els.download.addEventListener('click', function () { downloadCurrent(); });
    if (els.more) els.more.addEventListener('click', openCurrentMenu);

    // До первого трека кнопки должны быть погашены, а не притворяться живыми.
    syncActions();

    els.seek.addEventListener('input', function () {
      seeking = true;
      var ratio = Number(els.seek.value) / 1000;
      setRangeFill(els.seek, ratio * 100);
      if (audio.duration && isFinite(audio.duration)) {
        els.cur.textContent = fmtTime(audio.duration * ratio);
      }
    });

    els.seek.addEventListener('change', function () {
      var ratio = Number(els.seek.value) / 1000;
      seekRatio(ratio);
      seeking = false;
    });

    els.vol.addEventListener('input', function () {
      setVolume(Number(els.vol.value) / 100, true);
    });

    /* --- события audio --- */
    audio.addEventListener('play', function () {
      // Запоздавшее событие от старого src или уже поставленного на паузу
      // элемента не должно включать UI «играет» поверх нового трека.
      if (srcToken !== loadToken || audio.paused) return;
      pendingAutoplay = false;
      AppState.set({ playing: true });
      setPlayingUI(true);
      resumeEqualizer();
    });

    // play приходит даже для ответа 404. Серия сбоев завершается только
    // после начала фактического воспроизведения.
    audio.addEventListener('playing', function () {
      if (srcToken !== loadToken || audio.paused) return;
      failStreak = 0;
      restrictedSkips = 0;
    });

    audio.addEventListener('pause', function () {
      // Если новый трек уже успел стартовать, старое pause-событие не наше.
      if (srcToken !== loadToken || !audio.paused) return;
      AppState.set({ playing: false });
      setPlayingUI(false);
    });

    audio.addEventListener('timeupdate', function () {
      if (srcToken !== loadToken) return;
      if (seeking) return;
      var dur = audio.duration;
      if (!dur || !isFinite(dur)) return;
      var ratio = audio.currentTime / dur;
      els.seek.value = Math.round(ratio * 1000);
      setRangeFill(els.seek, ratio * 100);
      els.cur.textContent = fmtTime(audio.currentTime);
    });

    audio.addEventListener('loadedmetadata', function () {
      if (srcToken !== loadToken) return;
      if (audio.duration && isFinite(audio.duration)) {
        els.dur.textContent = fmtTime(audio.duration);
      }
    });

    audio.addEventListener('ended', function () {
      if (srcToken !== loadToken) return;
      next(true, false, false);
    });

    audio.addEventListener('error', function () {
      if (!currentTrack) return;
      // Ошибка старого источника (после переключения/stop) не должна
      // пропускать новый трек: обрабатываем только текущий src.
      if (srcToken !== loadToken) return;
      // Пустой/сброшенный элемент (removeAttribute('src') + load()) в
      // некоторых WebView тоже шлёт error, но без MediaError — это не сбой.
      if (!audio.error) return;
      if (errorHandledFor === loadToken) return;
      errorHandledFor = loadToken;
      if (!failStreak) toast(T('player.unavailable'), 'error');
      skipAfterError();
    });

    // Пересобрать порядок при смене очереди из UI (кнопка «очередь»).
    applyRepeat(repeat);
    setShuffle(shuffle);

    return { audio: audio };
  }

  global.Player = {
    init: init,
    setQueue: setQueue,
    playIndex: goTo,
    play: function (track) {
      if (!track) return;
      var at = -1;
      for (var i = 0; i < queue.length; i++) {
        if (queue[i] && queue[i].fileId === track.fileId) { at = i; break; }
      }
      if (at >= 0) {
        goTo(at, false, false);
      } else {
        setQueue([track], 0);
      }
    },
    toggle: toggle,
    next: next,
    prev: prev,
    stop: stop,
    setShuffle: setShuffle,
    setRepeat: applyRepeat,
    cycleRepeat: cycleRepeat,
    setVolume: setVolume,
    getQueue: function () { return queue.slice(); },
    getIndex: function () { return index; },
    getCurrent: function () { return currentTrack; },
    /* Пересобрать состояние кнопок «сердце»/«скачано». Нужна снаружи:
       app.js узнаёт о завершении загрузки из события download.done и
       только он знает, что галочку пора зажечь. */
    refreshActions: syncActions,
    setLabels: function (fn) {
      T = fn;
      applyRepeat(repeat);
      if (audio) setPlayingUI(!audio.paused);
    },
    isPlaying: function () { return !!(audio && !audio.paused); }
  };
})(window);
