using Payflow.Api.Models;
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

        /// <summary>Поиск людей для панели «Друзья»: все зарегистрированные (имя/ник/email), кроме себя; друзья первыми.</summary>
    public async Task<IReadOnlyList<UserSearchDto>> SearchPeopleAsync(string? q, Guid excludeUserId)
    {
        var normalized = (q ?? string.Empty).Trim();
        if (normalized.Length < 1 || normalized.Length > 100)
        {
            return Array.Empty<UserSearchDto>();
        }

        var like = "%" + normalized.Replace("[", "[[]") + "%";
        var candidates = await _db.Users
            .Where(u => u.Id != excludeUserId)
            .Where(u => EF.Functions.Like(u.DisplayName, like))
            .Take(20)
            .ToListAsync();

        var friendIds = new HashSet<Guid>(
            _db.Friends.Where(f => f.UserId == excludeUserId || f.FriendUserId == excludeUserId)
                .Select(f => f.UserId == excludeUserId ? f.FriendUserId : f.UserId));

        return candidates
            .OrderByDescending(u => friendIds.Contains(u.Id))
            .ThenBy(u => u.DisplayName)
            .Take(10)
            .Select(u => new UserSearchDto(u.Id, u.DisplayName, ""))
            .ToList();
    }

    /// <summary>Найти пользователя по email (запрос дружбы по email). null — не найден или это я.</summary>
    /// <summary>Найти id пользователя по тексту (email/имя) для запроса дружбы. null — не найден/это я.</summary>
    public async Task<Guid?> FindUserIdByTextAsync(string? text, Guid excludeUserId)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 200)
        {
            return null;
        }

        var trimmed = text.Trim();
        var exact = await _db.Users
            .Where(u => u.Id != excludeUserId && u.DisplayName == trimmed)
            .Select(u => (Guid?)u.Id)
            .FirstOrDefaultAsync();
        if (exact is not null)
        {
            return exact;
        }

        return await _db.Users
            .Where(u => u.Id != excludeUserId && u.DisplayName.Contains(trimmed))
            .Select(u => (Guid?)u.Id)
            .FirstOrDefaultAsync();
    }

    /// <summary>Найти пользователя по subject/provider «yandex» (login_subject) или отображаемому имени/id; null если не найден.</summary>
    public UserLookup? GetByEmailOrDisplay(string query)
    {
        var q = (query ?? string.Empty).Trim();
        if (q.Length == 0) return null;
        var lower = q.ToLowerInvariant();
        Guid gid = Guid.Empty;
        var isGuid = Guid.TryParse(q, out gid);
        var byName = _db.Users
            .Where(u => u.DisplayName.ToLower() == lower || (isGuid && u.Id == gid))
            .Select(u => new UserLookup(u.Id, u.DisplayName)).FirstOrDefault();
        if (byName is not null) return byName;
        var login = _db.ExternalLogins.Where(l => l.ProviderUserId == q).FirstOrDefault();
        if (login is not null)
        {
            var owner = _db.Users.Find(login.UserId);
            if (owner is not null) return new UserLookup(owner.Id, owner.DisplayName);
        }
        return null;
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