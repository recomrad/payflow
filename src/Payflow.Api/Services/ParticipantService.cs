using Microsoft.EntityFrameworkCore;
using Payflow.Api.Data;
using Payflow.Api.Models;
using Payflow.Core;

namespace Payflow.Api.Services;

/// <summary>
/// CRUD участников мероприятия. Все проверки — на сервере:
/// лимит 100 участников, имя 1..100 символов, сумма 0..999_999_999 ₽,
/// целые рубли. Одинаковые имена разрешены: ключ — внутренний Id.
/// </summary>
public sealed class ParticipantService
{
    private readonly PayflowDbContext _db;

    public ParticipantService(PayflowDbContext db)
    {
        _db = db;
    }

    /// <summary>Список участников в порядке отображения.</summary>
    public IReadOnlyList<EventParticipant> List(Guid eventId)
    {
        return _db.EventParticipants.AsNoTracking()
            .Where(p => p.EventId == eventId)
            .OrderBy(p => p.Position)
            .ToList();
    }

    public EventParticipant Create(IAppScope scope, CreateParticipantPayload payload)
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

        int count = _db.EventParticipants.Count(p => p.EventId == scope.Event.Id);
        if (count >= ParticipantInput.MaxParticipants)
        {
            throw new ValidationException(
                $"Слишком много участников: максимум {ParticipantInput.MaxParticipants}.");
        }

        int maxPosition = _db.EventParticipants
            .Where(p => p.EventId == scope.Event.Id)
            .Max(p => (int?)p.Position) ?? -1;

        var p = new EventParticipant
        {
            Name = name,
            PaidAmount = amount,
            NoShare = payload.NoShare,
            Position = maxPosition + 1,
            EventId = scope.Event.Id,
        };

        _db.EventParticipants.Add(p);
        _db.SaveChanges();
        return p;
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

        _db.SaveChanges();
        return p;
    }

    public void Delete(Guid eventId, Guid participantId)
    {
        var p = Find(eventId, participantId);
        _db.EventParticipants.Remove(p);
        _db.SaveChanges();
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
