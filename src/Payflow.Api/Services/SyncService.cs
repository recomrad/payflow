using Microsoft.EntityFrameworkCore;
using Payflow.Api.Data;
using Payflow.Api.Models;
using Payflow.Core;

namespace Payflow.Api.Services;

/// <summary>
/// Синхронизация локальных данных клиента (JSON из localStorage) с базой.
/// Вызывается при авторизации пользователя: сервер ЗАМЕНЯЕТ все мероприятия
/// пользователя событиями из снапшота (смысл — «перенос», а не
/// «добавление») — вместе с их участниками и настройками.
///
/// Валидация выполняется полностью ДО записи: при ошибке база не меняется.
/// Правила — те же, что у CRUD: лимит 100 участников на мероприятие,
/// имя 1..100 символов, сумма 0..999_999_999 ₽, лимит мероприятий;
/// одинаковые имена участников разрешены (ключ — внутренний Id).
/// </summary>
public sealed class SyncService
{
    private readonly PayflowDbContext _db;
    private readonly SettingsService _settings;

    public SyncService(PayflowDbContext db, SettingsService settings)
    {
        _db = db;
        _settings = settings;
    }

    public SyncResponse Import(IAppScope scope, SyncRequest payload)
    {
        var events = payload.Events ?? new List<SyncEventPayload>();
        if (events.Count > EventService.MaxEvents)
        {
            throw new ValidationException(
                $"Слишком много мероприятий: максимум {EventService.MaxEvents}.");
        }

        // 1) Полная валидация всего снапшота до изменения базы.
        var validated = new List<(string Name, List<(string Name, long Amount, bool NoShare)> Parts, string? RoundingMode)>(events.Count);
        foreach (var ev in events)
        {
            var name = (ev.Name ?? string.Empty).Trim();
            if (name.Length > 100)
            {
                throw new ValidationException("Название слишком длинное: максимум 100 символов.");
            }

            var list = ev.Participants ?? new List<SnapshotParticipant>();
            if (list.Count > ParticipantInput.MaxParticipants)
            {
                throw new ValidationException(
                    $"Слишком много участников: максимум {ParticipantInput.MaxParticipants}.");
            }

            var parts = new List<(string, long, bool)>(list.Count);
            foreach (var p in list)
            {
                var pname = (p.Name ?? string.Empty).Trim();
                if (!ParticipantInput.TryValidateName(pname, out var nameError))
                {
                    throw new ValidationException(nameError);
                }

                long amount = p.PaidAmount ?? 0;
                if (!ParticipantInput.TryValidateAmount(amount, out var amountError))
                {
                    throw new ValidationException(amountError);
                }

                parts.Add((pname, amount, p.NoShare));
            }

            string? roundingMode = null;
            if (ev.Settings is not null && !string.IsNullOrWhiteSpace(ev.Settings.RoundingMode))
            {
                // Проверяем режим заранее — до записи.
                _settings.ValidateRoundingMode(ev.Settings.RoundingMode);
                roundingMode = ev.Settings.RoundingMode;
            }

            validated.Add((name, parts, roundingMode));
        }

        // 2) Замена всех мероприятий пользователя снапшотом (порядок сохранён).
        var userId = scope.User.Id;
        var now = DateTime.UtcNow;

        var existing = _db.ExpenseEvents
            .Where(e => e.OwnerUserId == userId)
            .ToList();
        _db.ExpenseEvents.RemoveRange(existing);

        var created = new List<SyncedEventDto>(validated.Count);
        foreach (var (name, parts, roundingMode) in validated)
        {
            var ev = new ExpenseEvent
            {
                Name = string.IsNullOrWhiteSpace(name) ? "Мероприятие" : name,
                OwnerUserId = userId,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
            };

            _db.ExpenseEvents.Add(ev);
            _db.SaveChanges(); // фиксируем Id до создания участников

            var participants = new List<ParticipantDto>(parts.Count);
            var position = 0;
            foreach (var (pname, amount, noShare) in parts)
            {
                var p = new EventParticipant
                {
                    Name = pname,
                    PaidAmount = amount,
                    NoShare = noShare,
                    Position = position++,
                    EventId = ev.Id,
                };

                _db.EventParticipants.Add(p);
                _db.SaveChanges();
                participants.Add(new ParticipantDto(p.Id, p.Name, p.PaidAmount, p.NoShare, p.Position));
            }

            if (roundingMode is not null)
            {
                _settings.SetRoundingMode(ev.Id, roundingMode);
            }

            created.Add(new SyncedEventDto
            {
                Id = ev.Id,
                Name = ev.Name,
                Participants = participants,
                Settings = new SettingsDto { RoundingMode = _settings.GetRoundingMode(ev.Id) },
            });
        }

        _db.SaveChanges();

        return new SyncResponse { Events = created };
    }
}
