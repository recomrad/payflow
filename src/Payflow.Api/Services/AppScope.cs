using Microsoft.EntityFrameworkCore;
using Payflow.Api.Data;

namespace Payflow.Api.Services;

/// <summary>
/// Текущий пользователь и его мероприятие на запрос.
/// </summary>
public sealed record AppScope(User User, ExpenseEvent Event);

/// <summary>
/// Разрешение «кто мы и какое мероприятие». Интерфейс позволяет позже
/// заменить реализацию на сессию с внешней авторизацией (Яндекс ID),
/// не трогая бизнес-логику и API: проверка прав останется в сервисе.
/// </summary>
public interface IAppScope
{
    AppScope Resolve(CancellationToken ct);
}

/// <summary>
/// Документированный режим разработки (до появления внешней авторизации):
/// один локальный пользователь, владеющий единственным мероприятием.
/// В production после включения OAuth эта реализация заменяется на
/// сессионную (см. README, раздел «Авторизация»).
/// </summary>
public sealed class LocalAppScope : IAppScope
{
    private readonly PayflowDbContext _db;

    public LocalAppScope(PayflowDbContext db)
    {
        _db = db;
    }

    public AppScope Resolve(CancellationToken ct)
    {
        var user = _db.Users.AsNoTracking().OrderBy(u => u.CreatedAtUtc).FirstOrDefault();
        if (user is null)
        {
            throw new InvalidOperationException("Пользователь не найден. Выполните seed базы данных.");
        }

        var evt = _db.ExpenseEvents.AsNoTracking()
            .Where(e => e.OwnerUserId == user.Id)
            .OrderBy(e => e.CreatedAtUtc)
            .FirstOrDefault();
        if (evt is null)
        {
            throw new InvalidOperationException("Мероприятие не найдено. Выполните seed базы данных.");
        }

        return new AppScope(user, evt);
    }
}
