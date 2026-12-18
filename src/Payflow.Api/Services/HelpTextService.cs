namespace Payflow.Api.Services;

/// <summary>
/// Текст помощи для модального окна «Помощь».
///
/// Отдаётся через GET /api/help, а не зашит в JS: правку текста не нужно
/// разворачивать вместе с фронтом (без сборки, без ?v=, без перезапуска).
///
/// Приоритет источников:
///   1. help.txt рядом с базой данных (в проде — /var/lib/payflow/help.txt):
///      обычный файл, деплой wwwroot и dll его не перезаписывает;
///   2. встроенный текст <see cref="Default"/> — есть всегда, поэтому
///      отсутствие файла не оставляет пользователя без помощи.
///
/// Файл читается на каждый запрос: правка видна сразу, кэша нет.
/// </summary>
public static class HelpTextService
{
    /// <summary>Имя файла-переопределения рядом с базой данных.</summary>
    public const string OverrideFileName = "help.txt";

    public static string Load(IConfiguration config)
    {
        var dir = DataDirectory(config);
        if (dir is not null)
        {
            var fromFile = ReadIfExists(Path.Combine(dir, OverrideFileName));
            if (fromFile is not null) return fromFile;
        }

        return Default;
    }

    private static string? ReadIfExists(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path);
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Каталог файла базы из строки подключения. Для относительного пути
    /// («Data Source=payflow.db») каталога нет — null, и берётся встроенный текст.
    /// </summary>
    private static string? DataDirectory(IConfiguration config)
    {
        var connectionString = config.GetConnectionString("Payflow");
        if (string.IsNullOrWhiteSpace(connectionString)) return null;

        foreach (var part in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length != 2) continue;
            if (!kv[0].Trim().Replace(" ", "").Equals("datasource", StringComparison.OrdinalIgnoreCase)) continue;

            var dir = Path.GetDirectoryName(kv[1].Trim());
            return string.IsNullOrEmpty(dir) ? null : dir;
        }

        return null;
    }

    /// <summary>Текст помощи по умолчанию (когда файла-переопределения нет).</summary>
    public const string Default = """
        Payflow — учёт совместных расходов на мероприятие: кто, кому и сколько должен, чтобы баланс вложений стал справедливым при минимальном количестве переводов.

        Мероприятия
        • «Новое» создаёт мероприятие: вы сразу становитесь его автором и первым участником.
        • Название меняется через «Переименовать» — доступно автору и редактору.
        • Удаление мероприятия необратимо: вместе с ним удаляются участники и приглашения.

        Участники
        • «Внёс» — сколько человек уже положил в общий котёл.
        • Галочка «не скидывается» — вклад не участвует в расчёте, переводы такому участнику не назначаются.
        • Имя из подсказки привязывает участника к аккаунту: тогда он получает приглашение и видит мероприятие.
        • «Изменить» и «Удалить» доступны автору и редактору мероприятия.

        Друзья и приглашения
        • В панели «Друзья» найдите человека по имени и отправьте запрос; принявший становится другом.
        • «Пригласить на мероприятие» приглашает друга в те мероприятия, где он ещё не участник, с ролью «зритель» (только смотрит) или «редактор» (может менять состав).
        • Приняв приглашение, друг появляется в списке участников; отклонив — доступ не получает, но в вашем мероприятии остаётся.

        Расчёт
        • «Пересчитать» строит минимальный набор переводов: кто — кому — сколько.
        • «Округление» в блоке «Расчёт» задаёт разряд округления: вверх до рубля, до ближайшего рубля, до 10 ₽, до 100 ₽ или без округления.

        Данные
        • С входом данные хранятся на сервере и доступны с любого устройства; без входа расчёт живёт только в браузере.

        Cookie и персональные данные
        • Технические cookie: payflow.session (вход в аккаунт, 30 дней) и payflow.oauth.state (защита формы входа через Яндекс ID, 10 минут). Обе — HttpOnly, SameSite=Lax.
        • Аналитические, рекламные и трекинг-cookie не используются; сторонние трекеры не подключены.
        • Обработка персональных данных — в соответствии с Федеральным законом № 152-ФЗ «О персональных данных».
        • Без входа (локальный режим) данные расчёта остаются в браузере (localStorage) и на сервер не отправляются.
        """;
}