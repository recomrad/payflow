using Microsoft.EntityFrameworkCore;
using Payflow.Api.Data;
using Payflow.Api.Models;
using Payflow.Core;

namespace Payflow.Api.Services;

/// <summary>
/// Мероприятия (расчёты) пользователя: список, создание, переименование,
/// удаление. Все операции привязаны к владельцу — чужое мероприятие
/// возвращается как «не найдено» (404), а не «запрещено» (без раскрытия
/// существования).
///
/// Правила: название 1..100 символов (повторы разрешены — ключ — Id);
/// не более <see cref="MaxEvents"/> мероприятий на пользователя.
/// Удаление мероприятия — явное действие пользователя: вместе с ним
/// удаляются только его участники и настройки (каскад); пользователь и
/// другие мероприятия не затрагиваются.
/// </summary>
public sealed class EventService
{
    /// <summary>Верхний предел мероприятий на пользователя (защита от мусора).</summary>
    public const int MaxEvents = 50;

    private readonly PayflowDbContext _db;

    public EventService(PayflowDbContext db)
    {
        _db = db;
    }

    /// <summary>Мероприятия владельца в порядке создания, со счётчиком участников.</summary>
    public IReadOnlyList<EventDto> List(Guid userId)
    {
        return _db.ExpenseEvents.AsNoTracking()
            .Where(e => e.OwnerUserId == userId)
            .OrderBy(e => e.CreatedAtUtc)
            .ThenBy(e => e.Name)
            .Select(e => new EventDto(
                e.Id,
                e.Name,
                e.CreatedAtUtc,
                e.UpdatedAtUtc,
                e.Participants.Count()))
            .ToList();
    }

    /// <summary>
    /// Мероприятие по id; бросает <see cref="NotFoundException"/> (404), если
    /// его нет или оно принадлежит другому пользователю.
    /// </summary>
    public ExpenseEvent GetOwned(Guid userId, Guid eventId)
    {
        var ev = _db.ExpenseEvents.FirstOrDefault(e => e.Id == eventId && e.OwnerUserId == userId);
        if (ev is null)
        {
            throw new NotFoundException("Мероприятие не найдено.");
        }

        return ev;
    }

    public EventDto Create(Guid userId, string? name, string? defaultParticipantRole = null)
    {
        var count = _db.ExpenseEvents.Count(e => e.OwnerUserId == userId);
        if (count >= MaxEvents)
        {
            throw new ValidationException(
                $"Слишком много мероприятий: максимум {MaxEvents}.");
        }

        var now = DateTime.UtcNow;
        var ev = new ExpenseEvent
        {
            Name = NormalizeName(name),
            OwnerUserId = userId,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            DefaultParticipantRole = (defaultParticipantRole ?? "participant").ToLowerInvariant() is "viewer" ? "viewer" : "participant",
        };

        _db.ExpenseEvents.Add(ev);
        _db.SaveChanges();

        // Владелец — член мероприятия с ролью owner (ровно одна строка на
        // мероприятие; создаётся вместе с мероприятием).
        _db.EventMembers.Add(new EventMember { EventId = ev.Id, UserId = userId, Role = "owner", JoinedAtUtc = now });
        _db.SaveChanges();

        return new EventDto(ev.Id, ev.Name, ev.CreatedAtUtc, ev.UpdatedAtUtc, 0);
    }

    public EventDto Rename(Guid userId, Guid eventId, string? name)
    {
        var ev = GetOwned(userId, eventId);
        ev.Name = NormalizeName(name);
        ev.UpdatedAtUtc = DateTime.UtcNow;
        _db.SaveChanges();
        var count = _db.EventParticipants.Count(p => p.EventId == ev.Id);
        return new EventDto(ev.Id, ev.Name, ev.CreatedAtUtc, ev.UpdatedAtUtc, count);
    }

    /// <summary>
    /// Удаление мероприятия вместе с его участниками и настройками (каскад).
    /// </summary>
    public void Delete(Guid userId, Guid eventId)
    {
        var ev = GetOwned(userId, eventId);
        _db.ExpenseEvents.Remove(ev);
        _db.SaveChanges();
    }

    /// <summary>Отметка «изменено» (вызывается при смене участников/настроек).</summary>
    public void Touch(Guid eventId)
    {
        var ev = _db.ExpenseEvents.Find(eventId);
        if (ev is null)
        {
            return;
        }

        ev.UpdatedAtUtc = DateTime.UtcNow;
        _db.SaveChanges();
    }

    /// <summary>Название: 1..100 символов после trim; пусто — стандартное.</summary>
    private static string NormalizeName(string? name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return "Мероприятие";
        }

        if (trimmed.Length > 100)
        {
            throw new ValidationException("Название слишком длинное: максимум 100 символов.");
        }

        return trimmed;
    }
}
