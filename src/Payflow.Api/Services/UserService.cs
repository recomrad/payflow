using Microsoft.EntityFrameworkCore;
using Payflow.Api.Data;
using Payflow.Core;

namespace Payflow.Api.Services;

/// <summary>
/// Данные аккаунта текущего пользователя: имя (переименование). Хранится в
/// Users.DisplayName; имя «owner» зарезервировано (DB UNIQUE + явная проверка).
/// </summary>
public sealed class UserService
{
    private readonly PayflowDbContext _db;

    public UserService(PayflowDbContext db)
    {
        _db = db;
    }

    public async Task<string> SetDisplayNameAsync(Guid userId, string? desired)
    {
        var name = (desired ?? string.Empty).Trim();
        if (name.Length is < 1 or > 100)
        {
            throw new ValidationException("Имя должно быть от 1 до 100 символов.");
        }

        if (string.Equals(name, "owner", StringComparison.OrdinalIgnoreCase))
        {
            throw new ValidationException("Имя «owner» зарезервировано и недоступно для выбора.");
        }

        // UPPER() в SQLite работает только для ASCII — сравнение в памяти.
        var others = await _db.Users.Where(u => u.Id != userId).Select(u => u.DisplayName).AsAsyncEnumerable().ToListAsync();
        if (others.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ValidationException("Это имя уже занято другим пользователем.");
        }

        var user = await _db.Users.FindAsync(userId);
        if (user is null)
        {
            throw new ValidationException("Пользователь не найден.");
        }

        user.DisplayName = name;
        await _db.SaveChangesAsync();
        return name;
    }
}