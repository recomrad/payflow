using Microsoft.EntityFrameworkCore;
using Payflow.Api.Data;
using Payflow.Api.Models;
using Payflow.Core;

namespace Payflow.Api.Services;

/// <summary>
/// CRUD участников конкретного мероприятия (операции получают eventId;
/// права владельца на мероприятие проверяет <see cref="EventService"/>).
/// Все проверки — на сервере: лимит 100 участников, имя 1..100 символов,
/// сумма 0..999_999_999 ₽, целые рубли. Одинаковые имена разрешены:
/// ключ — внутренний Id. Изменение состава обновляет «время изменения»
/// мероприятия (сортировка списка).
/// </summary>
public sealed class ParticipantService
{
    private readonly PayflowDbContext _db;
    private readonly EventService _events;

    public ParticipantService(PayflowDbContext db, EventService events)
    {
        _db = db;
        _events = events;
    }

    /// <summary>Список участников в порядке отображения.</summary>
    public IReadOnlyList<EventParticipant> List(Guid eventId)
    {
        return _db.EventParticipants.AsNoTracking()
            .Where(p => p.EventId == eventId)
            .OrderBy(p => p.Position)
            .ToList();
    }

    /// <summary>Добавить участника. Если передан <paramref name="targetUserId"/> —
    /// строка привязывается к аккаунту (только друг или пользователь с доступом к
    /// мероприятию), имя берётся снимком из профиля, а пользователю отправляется
    /// приглашение (pending-членство); принятому членству приглашение не нужно.
    /// Возвращает строку и признак «приглашение отправлено».</summary>
    public (EventParticipant Participant, bool Invited) Create(
        Guid eventId, CreateParticipantPayload payload, Guid actorUserId, Guid? targetUserId = null)
    {
        var name = (payload.Name ?? string.Empty).Trim();
        if (!ParticipantInput.TryValidateName(name, out var nameError))
        {
            throw new ValidationException(nameError);
        }

        long amount = payload.PaidAmount ?? 0;
        if (!ParticipantInput.TryValidateAmount(amount, out var amountError))
        {
            throw new ValidationException(amountError);
        }

        int count = _db.EventParticipants.Count(p => p.EventId == eventId);
        if (count >= ParticipantInput.MaxParticipants)
        {
            throw new ValidationException(
                $"Слишком много участников: максимум {ParticipantInput.MaxParticipants}.");
        }

        Guid? linkedUserId = null;
        bool invited = false;

        if (targetUserId.HasValue)
        {
            var target = _db.Users.Find(targetUserId.Value);
            if (target is null)
            {
                throw new ValidationException("Пользователь не найден.");
            }

            // Себя привязать можно (кнопка «Добавить себя»): доступ есть у самого
            // действия, проверку «друг/член» для себя пропускаем.
            if (targetUserId.Value != actorUserId)
            {
                var hasAccess = _db.Friends.Any(f => (f.UserId == actorUserId && f.FriendUserId == targetUserId.Value) ||
                                                    (f.UserId == targetUserId.Value && f.FriendUserId == actorUserId)) ||
                                _db.EventMembers.Any(m => m.EventId == eventId && m.UserId == targetUserId.Value);
                if (!hasAccess)
                {
                    throw new ValidationException(
                        "Привязать участника можно только другу или пользователю с доступом к мероприятию.");
                }
            }

            if (_db.EventParticipants.Any(p => p.EventId == eventId && p.UserId == targetUserId.Value))
            {
                throw new ValidationException("Этот пользователь уже добавлен в мероприятие.");
            }

            // Имя — снимок из профиля: привязанная строка должна совпадать с аккаунтом.
            var profileName = target.DisplayName.Trim();
            name = profileName.Length >= 1 ? profileName : "Пользователь";
            linkedUserId = targetUserId.Value;

            var defaultRole = _db.ExpenseEvents.Where(e => e.Id == eventId)
                .Select(e => e.DefaultParticipantRole).FirstOrDefault();
            // Себя приглашать не нужно: доступ уже есть (иначе владелец получил бы
            // приглашение в собственное мероприятие).
            invited = targetUserId.Value == actorUserId
                ? false
                : _events.EnsurePendingInvite(eventId, targetUserId.Value,
                      payload.InviteRole ?? defaultRole).Invited;
        }

        int maxPosition = _db.EventParticipants
            .Where(p => p.EventId == eventId)
            .Max(p => (int?)p.Position) ?? -1;

        var normRole = (payload.Role ?? "participant").ToLowerInvariant() is "viewer" ? "viewer" : "participant";
        var p = new EventParticipant
        {
            Name = name,
            PaidAmount = amount,
            NoShare = payload.NoShare,
            Role = normRole,
            Position = maxPosition + 1,
            EventId = eventId,
            UserId = linkedUserId,
        };

        _db.EventParticipants.Add(p);
        _db.SaveChanges();
        _events.Touch(eventId);
        return (p, invited);
    }

    public EventParticipant Update(Guid eventId, Guid participantId, UpdateParticipantPayload payload)
    {
        var p = Find(eventId, participantId);

        if (payload.Name is not null && !string.Equals(payload.Name, p.Name, StringComparison.Ordinal))
        {
            if (!ParticipantInput.TryValidateName(payload.Name, out var nameError))
            {
                throw new ValidationException(nameError);
            }

            p.Name = payload.Name.Trim();
        }

        if (payload.PaidAmount.HasValue && payload.PaidAmount.Value != p.PaidAmount)
        {
            if (!ParticipantInput.TryValidateAmount(payload.PaidAmount.Value, out var amountError))
            {
                throw new ValidationException(amountError);
            }

            p.PaidAmount = payload.PaidAmount.Value;
        }

        if (payload.NoShare.HasValue && payload.NoShare.Value != p.NoShare)
        {
            p.NoShare = payload.NoShare.Value;
        }

        if (payload.Role is not null)
        {
            var nr = payload.Role.Trim().ToLowerInvariant() is "viewer" ? "viewer" : "participant";
            if (nr != p.Role) p.Role = nr;
        }

        _db.SaveChanges();
        _events.Touch(eventId);
        return p;
    }

    public void Delete(Guid eventId, Guid participantId)
    {
        var p = Find(eventId, participantId);
        _db.EventParticipants.Remove(p);
        _db.SaveChanges();
        _events.Touch(eventId);
    }

    private EventParticipant Find(Guid eventId, Guid participantId)
    {
        var p = _db.EventParticipants.FirstOrDefault(x => x.Id == participantId && x.EventId == eventId);
        if (p is null)
        {
            throw new NotFoundException("Участник не найден.");
        }

        return p;
    }
}

/// <summary>Ошибки входа/валидации → HTTP 400. Тексты предназначены для пользователя.</summary>
public sealed class ValidationException : Exception
{
    public ValidationException(string message) : base(message)
    {
    }
}

/// <summary>Объект не найден → HTTP 404.</summary>
public sealed class NotFoundException : Exception
{
    public NotFoundException(string message) : base(message)
    {
    }
}
