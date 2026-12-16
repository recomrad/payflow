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

    /// <summary>
    /// Кандидаты поиска. SQLite-овский LOWER()/LIKE регистронезависимы только для ASCII,
    /// поэтому кириллица («Иван» vs «иван») сравнивается в памяти — OrdinalIgnoreCase.
    /// Лимит ограничен, чтобы не тянуть всю таблицу при большом числе пользователей.
    /// </summary>
    private const int SearchCandidateLimit = 5000;

    private async Task<List<UserCandidate>> CandidatesAsync(Guid excludeUserId)
    {
        var rows = await _db.Users
            .Where(u => u.Id != excludeUserId)
            .OrderBy(u => u.Id)
            .Take(SearchCandidateLimit)
            .Select(u => new { u.Id, u.DisplayName, u.Email })
            .ToListAsync();
        return rows.Select(r => new UserCandidate(r.Id, r.DisplayName, r.Email ?? "")).ToList();
    }

    private sealed record UserCandidate(Guid Id, string DisplayName, string Email);

    /// <summary>Поиск людей для панели «Друзья»: все зарегистрированные по имени или email
    /// (без учёта регистра), кроме себя; сначала совпадения с начала, затем друзья, затем имя.</summary>
    public async Task<IReadOnlyList<UserSearchDto>> SearchPeopleAsync(string? q, Guid excludeUserId)
    {
        var normalized = (q ?? string.Empty).Trim();
        if (normalized.Length < 1 || normalized.Length > 100)
        {
            return Array.Empty<UserSearchDto>();
        }

        var candidates = await CandidatesAsync(excludeUserId);
        var matches = candidates
            .Where(u => u.DisplayName.Contains(normalized, StringComparison.OrdinalIgnoreCase)
                        || (!string.IsNullOrEmpty(u.Email) && u.Email.Contains(normalized, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var friendIds = new HashSet<Guid>(
            _db.Friends.Where(f => f.UserId == excludeUserId || f.FriendUserId == excludeUserId)
                .Select(f => f.UserId == excludeUserId ? f.FriendUserId : f.UserId));

        return matches
            .OrderByDescending(u => u.DisplayName.StartsWith(normalized, StringComparison.OrdinalIgnoreCase)
                                    || u.Email.StartsWith(normalized, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(u => friendIds.Contains(u.Id))
            .ThenBy(u => u.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .Select(u => new UserSearchDto(u.Id, u.DisplayName, u.Email))
            .ToList();
    }

    /// <summary>Найти id пользователя по тексту (email или имя, без учёта регистра) для запроса
    /// дружбы. null — не найден/это я. Приоритет: точный email → точное имя → с начала → подстрока.</summary>
    public async Task<Guid?> FindUserIdByTextAsync(string? text, Guid excludeUserId)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 200)
        {
            return null;
        }

        var trimmed = text.Trim();
        var candidates = await CandidatesAsync(excludeUserId);

        var byEmail = candidates.FirstOrDefault(u =>
            !string.IsNullOrEmpty(u.Email) && string.Equals(u.Email, trimmed, StringComparison.OrdinalIgnoreCase));
        if (byEmail is not null)
        {
            return byEmail.Id;
        }

        var exact = candidates.FirstOrDefault(u => string.Equals(u.DisplayName, trimmed, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact.Id;
        }

        var prefix = candidates.FirstOrDefault(u =>
            u.DisplayName.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrEmpty(u.Email) && u.Email.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase)));
        if (prefix is not null)
        {
            return prefix.Id;
        }

        var contains = candidates.FirstOrDefault(u =>
            u.DisplayName.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrEmpty(u.Email) && u.Email.Contains(trimmed, StringComparison.OrdinalIgnoreCase)));
        return contains?.Id;
    }

    /// <summary>Найти пользователя по email или имени (без учёта регистра), provider-id или GUID;
    /// null если не найден. Email берётся из Users.Email (заполняется при входе через провайдера).</summary>
    public UserLookup? GetByEmailOrDisplay(string query)
    {
        var q = (query ?? string.Empty).Trim();
        if (q.Length == 0) return null;

        Guid gid = Guid.Empty;
        var isGuid = Guid.TryParse(q, out gid);

        var users = _db.Users
            .OrderBy(u => u.Id)
            .Take(SearchCandidateLimit)
            .Select(u => new { u.Id, u.DisplayName, u.Email })
            .ToList();

        var byEmail = users.FirstOrDefault(u =>
            !string.IsNullOrEmpty(u.Email) && string.Equals(u.Email, q, StringComparison.OrdinalIgnoreCase));
        if (byEmail is not null) return new UserLookup(byEmail.Id, byEmail.DisplayName);

        var byName = users.FirstOrDefault(u =>
            string.Equals(u.DisplayName, q, StringComparison.OrdinalIgnoreCase) || (isGuid && u.Id == gid));
        if (byName is not null) return new UserLookup(byName.Id, byName.DisplayName);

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