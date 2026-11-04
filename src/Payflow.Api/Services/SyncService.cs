using Microsoft.EntityFrameworkCore;
using Payflow.Api.Data;
using Payflow.Api.Models;
using Payflow.Core;

namespace Payflow.Api.Services;

/// <summary>
/// Синхронизация локальных данных клиента (JSON из localStorage) с базой.
/// Вызывается при авторизации пользователя: сервер ЗАМЕНЯЕТ сохранённых
/// участников мероприятия снапшотом из запроса (смысл — «перенос», а не
/// «добавление») и применяет настройки из снапшота.
///
/// Валидация выполняется полностью ДО записи: при ошибке база не меняется.
/// Правила — те же, что у CRUD: лимит 100 участников, имя 1..100 символов,
/// сумма 0..999_999_999 ₽; одинаковые имена разрешены (ключ — внутренний Id).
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
        var list = payload.Participants ?? new List<SnapshotParticipant>();
        if (list.Count > ParticipantInput.MaxParticipants)
        {
            throw new ValidationException(
                $"Слишком много участников: максимум {ParticipantInput.MaxParticipants}.");
        }

        // 1) Полная валидация до изменения базы.
        var validated = new List<(string Name, long Amount, bool NoShare)>(list.Count);
        foreach (var p in list)
        {
            var name = (p.Name ?? string.Empty).Trim();
            if (!ParticipantInput.TryValidateName(name, out var nameError))
            {
                throw new ValidationException(nameError);
            }

            long amount = p.PaidAmount ?? 0;
            if (!ParticipantInput.TryValidateAmount(amount, out var amountError))
            {
                throw new ValidationException(amountError);
            }

            validated.Add((name, amount, p.NoShare));
        }

        // 2) Заменяем состав участников мероприятия (порядок снапшота сохраняется).
        var eventId = scope.Event.Id;
        var existing = _db.EventParticipants.Where(p => p.EventId == eventId).ToList();
        _db.EventParticipants.RemoveRange(existing);

        int position = 0;
        var created = new List<Data.EventParticipant>(validated.Count);
        foreach (var (name, amount, noShare) in validated)
        {
            var p = new Data.EventParticipant
            {
                Name = name,
                PaidAmount = amount,
                NoShare = noShare,
                Position = position++,
                EventId = eventId,
            };

            _db.EventParticipants.Add(p);
            created.Add(p);
        }

        // 3) Настройки из снапшота (режим округления) — в настройки пользователя.
        if (payload.Settings is not null)
        {
            _settings.SetRoundingMode(scope.User.Id, payload.Settings.RoundingMode);
        }

        _db.SaveChanges();

        return new SyncResponse
        {
            Participants = created
                .Select(p => new ParticipantDto(p.Id, p.Name, p.PaidAmount, p.NoShare, p.Position))
                .ToList(),
            Settings = new SettingsDto { RoundingMode = _settings.GetRoundingMode(scope.User.Id) },
        };
    }
}
