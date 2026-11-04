using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Payflow.Api.Data;

namespace Payflow.Api.Services;

/// <summary>
/// Доступ к данным: текущий пользователь и его мероприятие.
/// Сервер хранит данные только авторизованных пользователей.
/// </summary>
public interface IAppScope
{
    User User { get; }
    ExpenseEvent Event { get; }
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
/// Пользователь берётся из cookie сессии (payflow.session), мероприятие —
/// его, созданное при первой авторизации. Локального «демо-пользователя»
/// в проде нет: без входа данные-эндпоинты не работают (кроме /api/split
/// с явным списком — чистый расчёт без базы).
/// </summary>
public sealed class SessionAppScope : IAppScope
{
    private readonly PayflowDbContext _db;

    public User User { get; }
    public ExpenseEvent Event { get; }

    public SessionAppScope(IHttpContextAccessor accessor, PayflowDbContext db)
    {
        _db = db;

        var user = OAuthSessionService.FindUser(_db, accessor.HttpContext);
        if (user is null)
        {
            throw new SessionRequiredException();
        }

        var ev = _db.ExpenseEvents.FirstOrDefault(e => e.OwnerUserId == user.Id);
        if (ev is null)
        {
            // Страховка: мероприятие создаётся при регистрации, но даже если
            // его нет — создаём, а не падаем с 500.
            ev = new ExpenseEvent
            {
                Name = "Совместные расходы",
                OwnerUserId = user.Id,
            };
            _db.ExpenseEvents.Add(ev);
            _db.SaveChanges();
        }

        User = user;
        Event = ev;
    }
}
