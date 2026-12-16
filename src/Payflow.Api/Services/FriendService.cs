using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using Payflow.Api.Data;
using Payflow.Api.Models;

namespace Payflow.Api.Services;

/// <summary>
/// Друзья и запросы дружбы.
/// Дружба хранится одной каноничной строкой (UserId меньше FriendUserId) —
/// направление запроса не важно после принятия.
/// Запросы: одна строка на направленная пару (FromUserId, ToUserId); статусы
/// pending/accepted/declined; pending блокирует повторный запрос в любую
/// сторону; declined в свою сторону перезаписывается новым pending
/// (отказ не вечен), отклонённый чужой запрос направлению не мешает.
/// Всё в 400/404: доступ к чужим данным не раскрывается (см. эндпоинты).
/// </summary>
public sealed class FriendService
{
    public const int MaxFriends = 200;

    private readonly PayflowDbContext _db;

    public FriendService(PayflowDbContext db)
    {
        _db = db;
    }

    /// <summary>Друзья пользователя: пары (кто не я — тот и имя).</summary>
    public IReadOnlyList<FriendDto> Friends(Guid userId)
    {
        var rows = _db.Friends
            .Where(f => f.UserId == userId || f.FriendUserId == userId)
            .AsNoTracking()
            .ToList();
        var ids = rows.Select(f => f.UserId == userId ? f.FriendUserId : f.UserId).Distinct().ToList();
        var names = _db.Users
            .Where(u => ids.Contains(u.Id))
            .ToDictionary(u => u.Id, u => u.DisplayName);

        return rows
            .Select(f => f.UserId == userId ? f.FriendUserId : f.UserId)
            .Distinct()
            .Select(id => new FriendDto(id, names.TryGetValue(id, out var n) ? n : "Пользователь"))
            .OrderBy(f => f.DisplayName)
            .ToList();
    }

    /// <summary>Входящие запросы (кто зовёт меня), статус только pending.</summary>
    public IReadOnlyList<FriendRequestDto> IncomingRequests(Guid userId)
    {
        return Requests(userId, incoming: true);
    }

    /// <summary>Исходящие запросы (кого зову я), статус только pending.</summary>
    public IReadOnlyList<FriendRequestDto> OutgoingRequests(Guid userId)
    {
        return Requests(userId, incoming: false);
    }

    public FriendsResponse List(Guid userId)
    {
        return new FriendsResponse
        {
            Friends = Friends(userId).ToList(),
            Incoming = IncomingRequests(userId).ToList(),
            Outgoing = OutgoingRequests(userId).ToList(),
        };
    }

    /// <summary>Отправить запрос (или переоткрыть отклонённый в свою сторону).</summary>
    public FriendsResponse Request(Guid fromUserId, Guid toUserId)
    {
        if (fromUserId == toUserId)
        {
            throw new ValidationException("Нельзя добавить в друзья самого себя.");
        }

        var (lo, hi) = fromUserId < toUserId
            ? (fromUserId, toUserId)
            : (toUserId, fromUserId);
        if (_db.Friends.Any(f => f.UserId == lo && f.FriendUserId == hi))
        {
            throw new ValidationException("Вы уже друзья с этим пользователем.");
        }

        // Один pending на пару в любую сторону: повтор в ту же сторону — 400,
        // pending в обратную — тоже 400 (запрос уже есть: примите/отклоните).
        var pendingAny = _db.FriendRequests.Any(r =>
            (r.FromUserId == fromUserId && r.ToUserId == toUserId && r.Status == "pending") ||
            (r.FromUserId == toUserId && r.ToUserId == fromUserId && r.Status == "pending"));
        if (pendingAny)
        {
            throw new ValidationException("Запрос дружбы уже отправлен — примите или отклоните его во входящих.");
        }

        var existingMine = _db.FriendRequests.FirstOrDefault(r =>
            r.FromUserId == fromUserId && r.ToUserId == toUserId);
        if (existingMine is not null)
        {
            // declined в свою сторону: отказ не вечен — перезаписываем pending.
            existingMine.Status = "pending";
        }
        else
        {
            _db.FriendRequests.Add(new FriendRequest
            {
                Id = Guid.NewGuid(),
                FromUserId = fromUserId,
                ToUserId = toUserId,
                Status = "pending",
                CreatedAtUtc = DateTime.UtcNow,
            });
        }

        _db.SaveChanges();
        return List(fromUserId);
    }

    /// <summary>Принять входящий запрос: каноничная строка друзей + запрос удаляется.</summary>
    public FriendsResponse Accept(Guid userId, Guid fromUserId)
    {
        var request = _db.FriendRequests.FirstOrDefault(r =>
            r.FromUserId == fromUserId && r.ToUserId == userId && r.Status == "pending");
        if (request is null)
        {
            throw new NotFoundException("Запрос дружбы не найден.");
        }

        CheckFriendSlot(userId);
        CheckFriendSlot(fromUserId);

        var (lo, hi) = userId < fromUserId ? (userId, fromUserId) : (fromUserId, userId);
        using var tx = _db.Database.BeginTransaction();
        _db.Friends.Add(new Friend { UserId = lo, FriendUserId = hi, CreatedAtUtc = DateTime.UtcNow });
        _db.FriendRequests.Remove(request);
        _db.SaveChanges();
        tx.Commit();
        return List(userId);
    }

    /// <summary>Отклонить входящий запрос (строка остаётся declined — история).</summary>
    public FriendsResponse Decline(Guid userId, Guid fromUserId)
    {
        var request = _db.FriendRequests.FirstOrDefault(r =>
            r.FromUserId == fromUserId && r.ToUserId == userId && r.Status == "pending");
        if (request is null)
        {
            throw new NotFoundException("Запрос дружбы не найден.");
        }

        request.Status = "declined";
        _db.SaveChanges();
        return List(userId);
    }

    /// <summary>Удалить дружбу (каноничная строка; для обоих направлений).</summary>
    public FriendsResponse Remove(Guid userId, Guid otherUserId)
    {
        var (lo, hi) = userId < otherUserId ? (userId, otherUserId) : (otherUserId, userId);
        var row = _db.Friends.FirstOrDefault(f => f.UserId == lo && f.FriendUserId == hi);
        if (row is null)
        {
            throw new NotFoundException("Дружба не найдена.");
        }

        _db.Friends.Remove(row);
        _db.SaveChanges();
        return List(userId);
    }

    /// <summary>Поиск пользователей: ТОЛЬКО друзья + члены мероприятий, где я владелец.</summary>
    public IReadOnlyList<UserSearchDto> SearchUsers(Guid userId, string? query)
    {
        var q = (query ?? "").Trim();
        if (q.Length == 0)
        {
            return new List<UserSearchDto>();
        }

        var friendIds = _db.Friends
            .Where(f => f.UserId == userId || f.FriendUserId == userId)
            .Select(f => f.UserId == userId ? f.FriendUserId : f.UserId);
        // m.Event навигация не подгружается — явный join по владельцу.
        var memberIds = _db.EventMembers
            .Join(_db.ExpenseEvents, m => m.EventId, e => e.Id, (m, e) => new { m, e })
            .Where(x => x.e.OwnerUserId == userId && (x.m.Role == "viewer" || x.m.Role == "participant"))
            .Select(x => x.m.UserId);

        var candidateIds = friendIds.Union(memberIds).Distinct().ToList();

        var cands = _db.Users
            .Where(u => u.Id != userId && candidateIds.Contains(u.Id))
            .AsEnumerable()
            .Where(u => u.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderBy(u => u.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .Select(u => new UserSearchDto(u.Id, u.DisplayName, ""))
            .ToList();
        return cands;
    }

    public int FriendCount(Guid userId)
    {
        return _db.Friends.Count(f => f.UserId == userId || f.FriendUserId == userId);
    }

    private void CheckFriendSlot(Guid userId)
    {
        if (FriendCount(userId) >= MaxFriends)
        {
            throw new ValidationException($"Достигнут лимит: {MaxFriends} друзей.");
        }
    }

    private IReadOnlyList<FriendRequestDto> Requests(Guid userId, bool incoming)
    {
        var q = _db.FriendRequests.AsNoTracking().Where(r => r.Status == "pending");
        q = incoming
            ? q.Where(r => r.ToUserId == userId)
            : q.Where(r => r.FromUserId == userId);

        var rows = q.OrderBy(r => r.CreatedAtUtc).ToList();
        var ids = rows.SelectMany(r => new[] { r.FromUserId, r.ToUserId }).Distinct().ToList();
        var names = _db.Users
            .Where(u => ids.Contains(u.Id))
            .ToDictionary(u => u.Id, u => u.DisplayName);

        string NameOf(Guid id) =>
            names.TryGetValue(id, out var n) && !string.IsNullOrWhiteSpace(n) ? n : "Пользователь";

        return rows.Select(r => new FriendRequestDto(
            r.Id, r.FromUserId, NameOf(r.FromUserId), r.ToUserId, NameOf(r.ToUserId),
            r.Status, r.CreatedAtUtc)).ToList();
    }

    /// <summary>Отменить свой исходящий запрос (pending): строка удаляется,
    /// у второй стороны запрос исчезает из входящих. Принятая дружба не затрагивается.</summary>
    public FriendsResponse Cancel(Guid userId, Guid toUserId)
    {
        var request = _db.FriendRequests.FirstOrDefault(r =>
            r.FromUserId == userId && r.ToUserId == toUserId && r.Status == "pending");
        if (request is null)
        {
            throw new NotFoundException("Исходящий запрос дружбы не найден.");
        }

        _db.FriendRequests.Remove(request);
        _db.SaveChanges();
        return List(userId);
    }
}