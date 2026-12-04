using System;
using Android.Webkit;
using Log = MMMM.Core.Storage.Log;

namespace MMMM.Droid
{
    /// <summary>
    /// Chrome-клиент, который перекладывает консоль WebView в наш журнал.
    ///
    /// Зачем: без этого любая ошибка JS (опечатка, 404 на ресурс, отказ
    /// разбора) видна только в отладчике, которого на телефоне нет. Снаружи
    /// это выглядит как «чёрный экран», и причину приходится угадывать.
    /// С этим клиентом `adb logcat -s MMMM` показывает ровно то, что
    /// написала страница.
    ///
    /// Используется строковый перегруз OnConsoleMessage: в объектном
    /// варианте свойство MessageLevel называется так же, как его тип
    /// (ConsoleMessage.MessageLevel), и обращение к нему в C# не
    /// компилируется. Уровень важности для журнала и так виден по тексту.
    /// </summary>
    public sealed class ConsoleChromeClient : WebChromeClient
    {
        [Obsolete("Устаревший перегруз, но объектный вариант не компилируется из-за одноимённого свойства и типа. См. комментарий класса.")]
        public override void OnConsoleMessage(string message, int lineNumber, string sourceID)
        {
            try
            {
                string text = message ?? "";
                string source = sourceID ?? "";

                string where = source.Length == 0
                    ? ""
                    : " (" + source + ":" + lineNumber + ")";

                // Ошибки ищем по тексту: Chromium не помечает уровень в
                // строковом перегрузе, а молча писать всё в Debug — значит
                // потерять именно то, ради чего это заведено.
                string lowered = text.ToLowerInvariant();

                if (lowered.StartsWith("uncaught") || lowered.Contains("error") || lowered.Contains("failed"))
                {
                    Log.Error("WEB", text + where);
                }
                else
                {
                    Log.Debug("WEB", text + where);
                }
            }
            catch (Exception)
            {
                // Консоль — диагностика, а не бизнес-логика.
            }
        }
    }
}