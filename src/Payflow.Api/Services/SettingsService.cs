using Microsoft.EntityFrameworkCore;
using Payflow.Api.Data;
using Payflow.Core;

namespace Payflow.Api.Services;

/// <summary>
/// Настройки мероприятия (режим округления и т. п.).
/// Пер-мероприятие (ключ — EventId + Key), хранятся в SQLite
/// (таблица Settings), живут и удаляются вместе с мероприятием.
/// </summary>
public sealed class SettingsService
{
    public const string RoundingModeKey = "rounding_mode";

    private readonly PayflowDbContext _db;
    private readonly EventService _events;

    public SettingsService(PayflowDbContext db, EventService events)
    {
        _db = db;
        _events = events;
    }

    public RoundingMode GetRoundingMode(Guid eventId)
    {
        var raw = _db.Settings.AsNoTracking()
            .FirstOrDefault(s => s.EventId == eventId && s.Key == RoundingModeKey)?.Value;

        if (raw is null || !RoundingModeInfo.TryParseWire(raw, out var mode))
        {
            return RoundingModeInfo.Default;
        }

        return mode;
    }

    /// <summary>Валидация режима без записи (для предпроверки в синхронизации).</summary>
    public void ValidateRoundingMode(string? wireName)
    {
        if (string.IsNullOrWhiteSpace(wireName) || !RoundingModeInfo.TryParseWire(wireName, out _))
        {
            var allowed = string.Join(", ", RoundingModeInfo.All.Select(RoundingModeInfo.ToWire));
            throw new ValidationException(
                $"Неизвестный режим округления «{wireName}». Допустимые: {allowed}.");
        }
    }

    public RoundingMode SetRoundingMode(Guid eventId, string? wireName)
    {
        ValidateRoundingMode(wireName);
        RoundingModeInfo.TryParseWire(wireName, out var mode);

        var setting = _db.Settings.FirstOrDefault(s => s.EventId == eventId && s.Key == RoundingModeKey);
        if (setting is null)
        {
            setting = new AppSetting { EventId = eventId, Key = RoundingModeKey, Value = RoundingModeInfo.ToWire(mode) };
            _db.Settings.Add(setting);
        }
        else
        {
            setting.Value = RoundingModeInfo.ToWire(mode);
        }

        _db.SaveChanges();
        _events.Touch(eventId);
        return mode;
    }
}
