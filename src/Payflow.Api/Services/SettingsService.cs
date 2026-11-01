using Microsoft.EntityFrameworkCore;
using Payflow.Api.Data;
using Payflow.Core;

namespace Payflow.Api.Services;

/// <summary>
/// Настройки приложения (режим округления и т. п.).
/// Хранятся в SQLite (таблица Settings), восстанавливаются при следующем
/// открытии приложения.
/// </summary>
public sealed class SettingsService
{
    public const string RoundingModeKey = "rounding_mode";

    private readonly PayflowDbContext _db;

    public SettingsService(PayflowDbContext db)
    {
        _db = db;
    }

    public RoundingMode GetRoundingMode()
    {
        var raw = _db.Settings.AsNoTracking()
            .FirstOrDefault(s => s.Key == RoundingModeKey)?.Value;

        if (raw is null || !RoundingModeInfo.TryParseWire(raw, out var mode))
        {
            return RoundingModeInfo.Default;
        }

        return mode;
    }

    public RoundingMode SetRoundingMode(string? wireName)
    {
        if (string.IsNullOrWhiteSpace(wireName) || !RoundingModeInfo.TryParseWire(wireName, out var mode))
        {
            var allowed = string.Join(", ", RoundingModeInfo.All.Select(RoundingModeInfo.ToWire));
            throw new ValidationException(
                $"Неизвестный режим округления «{wireName}». Допустимые: {allowed}.");
        }

        var setting = _db.Settings.FirstOrDefault(s => s.Key == RoundingModeKey);
        if (setting is null)
        {
            setting = new AppSetting { Key = RoundingModeKey, Value = RoundingModeInfo.ToWire(mode) };
            _db.Settings.Add(setting);
        }
        else
        {
            setting.Value = RoundingModeInfo.ToWire(mode);
        }

        _db.SaveChanges();
        return mode;
    }
}
