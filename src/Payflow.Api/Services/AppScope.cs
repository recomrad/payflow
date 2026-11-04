using Microsoft.AspNetCore.Http;
using Payflow.Api.Data;

namespace Payflow.Api.Services;

/// <summary>
/// Доступ к данным: текущий пользователь (из cookie-сессии).
/// Конкретное мероприятие определяется явным id в запросе; права на него
/// проверяет <see cref="EventService"/> (GetOwned).
/// Сервер хранит данные только авторизованных пользователей.
/// </summary>
public interface IAppScope
{
    User User { get; }
}

/// <summary>
/// Нет активной сессии: эндпоинты данных отвечают HTTP 401 «требуется вход».
/// Обрабатывается общим обработчиком ошибок (см. Program).
/// </summary>
public sealed class SessionRequiredException : Exception
{
    public SessionRequiredException() : base("Требуется вход в аккаунт.")
    {
    }
}

/// <summary>
/// Пользователь берётся из cookie сессии (payflow.session). Локального
/// «демо-пользователя» в проде нет: без входа данные-эндпоинты не работают
/// (кроме /api/split с явным списком — чистый расчёт без базы).
/// Мероприятие здесь не резолвится: их у пользователя может быть несколько,
/// активное выбирает клиент (GET /api/events + маршруты /api/events/{id}/…).
/// </summary>
public sealed class SessionAppScope : IAppScope
{
    private readonly PayflowDbContext _db;

    public User User { get; }

    public SessionAppScope(IHttpContextAccessor accessor, PayflowDbContext db)
    {
        _db = db;

        var user = OAuthSessionService.FindUser(_db, accessor.HttpContext);
        if (user is null)
        {
            throw new SessionRequiredException();
        }

        User = user;
    }
}
