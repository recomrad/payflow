using Microsoft.EntityFrameworkCore;
using Payflow.Api.Data;
using Payflow.Api.Models;
using Payflow.Core;
using System.Linq;

namespace Payflow.Api.Services;

/// <summary>
/// Мероприятия (расчёты) пользователя: список, создание, переименование,
/// удаление. Все операции привязаны к владельцу — чужое мероприятие
/// возвращается как «не найдено» (404), а не «запрещено» (без раскрытия
/// существования).
///
/// Правила: название 1..100 символов (повторы разрешены — ключ — Id);
/// не более <see cref="MaxEvents"/> мероприятий на пользователя.
/// Удаление мероприятия — явное действие пользователя: вместе с ним
/// удаляются только его участники и настройки (каскад); пользователь и
/// другие мероприятия не затрагиваются.
/// </summary>
public sealed class EventService
{
    /// <summary>Верхний предел мероприятий на пользователя (защита от мусора).</summary>
    public const int MaxEvents = 50;

    private readonly PayflowDbContext _db;

    public EventService(PayflowDbContext db)
    {
        _db = db;
    }

    /// <summary>Мероприятия пользователя в порядке создания, со счётчиком участников
    /// и моей ролью в нём: owner (хозяин) | editor | viewer (гость).</summary>
    public IReadOnlyList<EventDto> List(Guid userId)
    {
        var memberRows = _db.EventMembers.Where(m => m.UserId == userId).ToList();
        var roleByEvent = new Dictionary<Guid, string>();
        foreach (var m in memberRows)
        {
            roleByEvent[m.EventId] = SharingRole(m.Role);
        }
        var acceptedIds = memberRows.Where(m => !m.Pending).Select(m => m.EventId).Distinct().ToList();

        var events = _db.ExpenseEvents.AsNoTracking()
            .Where(e => e.OwnerUserId == userId || acceptedIds.Contains(e.Id))
            .OrderBy(e => e.CreatedAtUtc)
            .ThenBy(e => e.Name)
            .ToList();

        var ids = events.Select(e => e.Id).ToList();
        var counts = _db.EventParticipants
            .Where(p => ids.Contains(p.EventId))
            .GroupBy(p => p.EventId)
            .Select(g => new { EventId = g.Key, Count = g.Count() })
            .ToList()
            .ToDictionary(x => x.EventId, x => x.Count);

        return events.Select(e =>
        {
            counts.TryGetValue(e.Id, out var count);
            var role = e.OwnerUserId == userId ? "owner"
                : roleByEvent.TryGetValue(e.Id, out var r) ? r : "viewer";
            return new EventDto(e.Id, e.Name, e.CreatedAtUtc, e.UpdatedAtUtc, count, role);
        }).ToList();
    }

    /// <summary>Роль членства для клиента: owner | editor | viewer.</summary>
    private static string SharingRole(string? role)
    {
        var r = (role ?? "viewer").Trim().ToLowerInvariant();
        return r is "owner" or "editor" ? r : "viewer";
    }

    /// <summary>
    /// Мероприятия, куда можно пригласить пользователя: у меня есть право
    /// редактирования (владелец или член-редактор), а у него ещё нет строки
    /// участника. Гостевые мероприятия, где я зритель, не предлагаются —
    /// состав там менять нельзя. Список для окна «Пригласить на мероприятие».
    /// </summary>
    public IReadOnlyList<EventDto> Invitable(Guid userId, Guid targetUserId)
    {
        var ownedIds = _db.ExpenseEvents.Where(e => e.OwnerUserId == userId).Select(e => e.Id).ToList();
        var editorIds = _db.EventMembers
            .Where(m => m.UserId == userId && m.Role == "editor" && !m.Pending)
            .Select(m => m.EventId)
            .ToList();

        var candidateIds = ownedIds.Concat(editorIds).Distinct().ToList();
        if (candidateIds.Count == 0)
        {
            return Array.Empty<EventDto>();
        }

        // У кого из кандидатов уже есть строка участника — тех не предлагаем.
        var takenIds = new HashSet<Guid>(_db.EventParticipants
            .Where(p => candidateIds.Contains(p.EventId) && p.UserId == targetUserId)
            .Select(p => p.EventId));

        var counts = _db.EventParticipants
            .Where(p => candidateIds.Contains(p.EventId))
            .GroupBy(p => p.EventId)
            .Select(g => new { EventId = g.Key, Count = g.Count() })
            .ToList()
            .ToDictionary(x => x.EventId, x => x.Count);

        var ownedSet = new HashSet<Guid>(ownedIds);
        var events = _db.ExpenseEvents.AsNoTracking()
            .Where(e => candidateIds.Contains(e.Id))
            .ToList();

        return events
            .Where(e => !takenIds.Contains(e.Id))
            .OrderBy(e => e.CreatedAtUtc)
            .ThenBy(e => e.Name)
            .Select(e => new EventDto(
                e.Id,
                e.Name,
                e.CreatedAtUtc,
                e.UpdatedAtUtc,
                counts.TryGetValue(e.Id, out var c) ? c : 0,
                ownedSet.Contains(e.Id) ? "owner" : "editor"))
            .ToList();
    }

    /// <summary>
    /// Мероприятие по id; бросает <see cref="NotFoundException"/> (404), если
    /// его нет или оно принадлежит другому пользователю.
    /// </summary>
    /// <summary>Может МЕНЯТЬ состав/доли/расходы: владелец или член-редактор. Зритель — нет.</summary>
    public bool CanEdit(Guid userId, Guid eventId)
    {
        if (_db.ExpenseEvents.Any(e => e.Id == eventId && e.OwnerUserId == userId))
        {
            return true;
        }

        return _db.EventMembers.Any(m => m.EventId == eventId && m.UserId == userId && m.Role == "editor");
    }

    public ExpenseEvent GetOwned(Guid userId, Guid eventId)
    {
        var ev = _db.ExpenseEvents.FirstOrDefault(e => e.Id == eventId && e.OwnerUserId == userId);
        if (ev is null)
        {
            throw new NotFoundException("Мероприятие не найдено.");
        }

        return ev;
    }

    public EventDto Create(Guid userId, string? name, string? defaultParticipantRole = null)
    {
        var count = _db.ExpenseEvents.Count(e => e.OwnerUserId == userId);
        if (count >= MaxEvents)
        {
            throw new ValidationException(
                $"Слишком много мероприятий: максимум {MaxEvents}.");
        }

        var now = DateTime.UtcNow;
        var ev = new ExpenseEvent
        {
            Name = NormalizeName(name),
            OwnerUserId = userId,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            DefaultParticipantRole = (defaultParticipantRole ?? "participant").ToLowerInvariant() is "viewer" ? "viewer" : "participant",
        };

        _db.ExpenseEvents.Add(ev);
        _db.SaveChanges();

        // Владелец — член мероприятия с ролью owner (ровно одна строка на
        // мероприятие; создаётся вместе с мероприятием).
        _db.EventMembers.Add(new EventMember { EventId = ev.Id, UserId = userId, Role = "owner", JoinedAtUtc = now });
        _db.SaveChanges();

        // Автор сразу попадает в список участников расчёта: иначе новое
        // мероприятие выглядит пустым, и чтобы внести свой взнос, автору
        // нужен лишний шаг. Удалить свою строку он может в любой момент.
        EnsureParticipantRow(userId, ev.Id);

        var participantCount = _db.EventParticipants.Count(p => p.EventId == ev.Id);

        // MyRole передаём явно: у EventDto по умолчанию "viewer", и фронт
        // подписывал только что созданное мероприятие как «участник».
        return new EventDto(ev.Id, ev.Name, ev.CreatedAtUtc, ev.UpdatedAtUtc, participantCount, "owner");
    }

    public EventDto Rename(Guid userId, Guid eventId, string? name)
    {
        var ev = GetOwned(userId, eventId);
        ev.Name = NormalizeName(name);
        ev.UpdatedAtUtc = DateTime.UtcNow;
        _db.SaveChanges();
        var count = _db.EventParticipants.Count(p => p.EventId == ev.Id);
        // Переименование доступно только автору — роль в ответе тоже owner.
        return new EventDto(ev.Id, ev.Name, ev.CreatedAtUtc, ev.UpdatedAtUtc, count, "owner");
    }

    /// <summary>
    /// Удаление мероприятия вместе с его участниками и настройками (каскад).
    /// </summary>
    public void Delete(Guid userId, Guid eventId)
    {
        var ev = GetOwned(userId, eventId);
        _db.ExpenseEvents.Remove(ev);
        _db.SaveChanges();
    }

    // ---------- Шаринг (фаза 4): члены мероприятия ----------

    /// <summary>Роль пользователя в мероприятии, если он владелец или член; иначе null.</summary>
    public string? MemberRoleOrNull(Guid userId, Guid eventId)
    {
        if (_db.ExpenseEvents.Any(e => e.Id == eventId && e.OwnerUserId == userId))
        {
            return "owner";
        }

        return _db.EventMembers
            .Where(m => m.EventId == eventId && m.UserId == userId)
            .Select(m => (string?)m.Role)
            .FirstOrDefault();
    }

    /// <summary>Мероприятие доступно пользователю (владелец или член).</summary>
    public bool ExistsForUser(Guid userId, Guid eventId)
    {
        return _db.ExpenseEvents.Any(e => e.Id == eventId && e.OwnerUserId == userId) ||
               _db.EventMembers.Any(m => m.EventId == eventId && m.UserId == userId && !m.Pending);
    }

    /// <summary>Список членов (владелец первым, затем по роли/вступлению).</summary>
    public IReadOnlyList<EventMemberDto> ListMembers(Guid userId, Guid eventId)
    {
        if (!ExistsForUser(userId, eventId))
        {
            throw new ValidationException("Мероприятие не найдено.");
        }

        var evInfo = _db.ExpenseEvents.Where(e => e.Id == eventId)
            .Select(e => new { e.OwnerUserId, e.CreatedAtUtc })
            .First();
        var ownerId = evInfo.OwnerUserId;
        var isOwner = evInfo.OwnerUserId == userId;
        var rows = _db.EventMembers
            .Where(m => m.EventId == eventId && (isOwner || m.UserId == userId || !m.Pending))
            .OrderBy(m => m.Role == "owner" ? 0 : m.Role == "editor" ? 1 : 2)
            .ThenBy(m => m.JoinedAtUtc)
            .ToList();
        var names = _db.Users
            .Where(u => rows.Select(m => m.UserId).Contains(u.Id))
            .ToDictionary(u => u.Id, u => u.DisplayName);
        var ownerName = _db.Users.Where(u => u.Id == ownerId).Select(u => u.DisplayName).FirstOrDefault();
        var list = new List<EventMemberDto>();
        list.Add(new EventMemberDto(ownerId, ownerName ?? "Пользователь", "owner", true, evInfo.CreatedAtUtc));
        foreach (var m in rows.Where(m => m.UserId != ownerId))
        {
            list.Add(new EventMemberDto(m.UserId, names.TryGetValue(m.UserId, out var n) ? n : "Пользователь", m.Role, false, m.JoinedAtUtc, m.Pending));
        }
        return list;
    }

    /// <summary>
    /// Добавить/сменить роль члена (только владелец; owner-роль чужим не выдаётся,
    /// sole-owner не снимается). Возвращает итоговую роль.
    /// </summary>
    public string AddOrUpdateMember(Guid ownerUserId, Guid eventId, Guid targetUserId, string? role)
    {
        var ev = GetOwned(ownerUserId, eventId);
        var normalized = (role ?? "viewer").ToLowerInvariant() is "editor" ? "editor" : "viewer";
        var target = _db.Users.Find(targetUserId);
        if (target is null)
        {
            throw new ValidationException("Пользователь не найден.");
        }

        if (targetUserId == ev.OwnerUserId)
        {
            throw new ValidationException("Владелец мероприятия уже имеет роль owner.");
        }

        var existing = _db.EventMembers.FirstOrDefault(m => m.EventId == eventId && m.UserId == targetUserId);
        if (existing is not null)
        {
            existing.Role = normalized;
            existing.Pending = false;
        }
        else
        {
            _db.EventMembers.Add(new EventMember { EventId = eventId, UserId = targetUserId, Role = normalized, JoinedAtUtc = DateTime.UtcNow, Pending = false });
        }

        _db.SaveChanges();
        return normalized;
    }

    /// <summary>Отозвать доступ (только владелец; sole-owner себя снять нельзя).</summary>
    public void RemoveMember(Guid ownerUserId, Guid eventId, Guid targetUserId)
    {
        var ev = GetOwned(ownerUserId, eventId);
        if (targetUserId == ev.OwnerUserId)
        {
            var otherOwners = _db.EventMembers.Count(m => m.EventId == eventId && m.Role == "owner" && m.UserId != targetUserId);
            if (otherOwners == 0)
            {
                throw new ValidationException("Нельзя отозвать единственного владельца мероприятия.");
            }
        }

        var row = _db.EventMembers.FirstOrDefault(m => m.EventId == eventId && m.UserId == targetUserId);
        if (row is not null)
        {
            _db.EventMembers.Remove(row);
            _db.SaveChanges();
        }
    }

    /// <summary>
    /// Добавить друга (или уже имеющего доступ пользователя) участником мероприятия:
    /// строка EventParticipants со снимком UserId и ролью по умолчанию мероприятия.
    /// </summary>
    public Guid AddParticipantFromUser(Guid ownerUserId, Guid eventId, Guid targetUserId)
    {
        var ev = GetOwned(ownerUserId, eventId);
        var target = _db.Users.Find(targetUserId);
        if (target is null)
        {
            throw new ValidationException("Пользователь не найден.");
        }

        var hasAccess = _db.Friends.Any(f => (f.UserId == ownerUserId && f.FriendUserId == targetUserId) ||
                                             (f.UserId == targetUserId && f.FriendUserId == ownerUserId)) ||
                        _db.EventMembers.Any(m => m.EventId == eventId && m.UserId == targetUserId);
        if (!hasAccess)
        {
            throw new ValidationException("Добавлять участниками можно только друзей или пользователей с доступом к мероприятию.");
        }

        if (_db.EventParticipants.Any(p => p.EventId == eventId && p.UserId == targetUserId))
        {
            var existingId = _db.EventParticipants.Where(p => p.EventId == eventId && p.UserId == targetUserId).Select(p => p.Id).First();
            return existingId;
        }

        var role = (ev.DefaultParticipantRole ?? "participant").ToLowerInvariant() is "viewer" ? "viewer" : "participant";
        var maxPosition = _db.EventParticipants.Where(p => p.EventId == eventId).Max(p => (int?)p.Position) ?? -1;
        var p = new EventParticipant
        {
            Name = target.DisplayName.Trim().Length >= 1 ? target.DisplayName : "Пользователь",
            PaidAmount = 0,
            NoShare = false,
            Role = role,
            UserId = targetUserId,
            Position = maxPosition + 1,
            EventId = eventId,
        };
        _db.EventParticipants.Add(p);
        _db.SaveChanges();
        Touch(eventId);
        return p.Id;
    }

    // Tri-state guard: null = разрешено; (404) = посторонний (существование скрываем);
    // (403) = участник-зритель (видит страницу, не меняет состав/доли).
    public (int Code, string Message)? RequireEditAccess(Guid userId, Guid eventId)
    {
        var ev = GetOwnedOrMember(userId, eventId);
        if (ev == null) return (404, "Мероприятие не найдено.");
        var role = GetEffectiveRole(eventId, ev.OwnerUserId, userId);
        if (string.Equals(role, "viewer", StringComparison.OrdinalIgnoreCase)) return (403, "Роль зрителя не позволяет менять мероприятие.");
        return null;
    }

    public ExpenseEvent? GetOwnedOrMember(Guid userId, Guid eventId)
    {
        return _db.ExpenseEvents
            .FirstOrDefault(e => e.Id == eventId && (e.OwnerUserId == userId || _db.EventMembers.Any(m => m.EventId == eventId && m.UserId == userId && !m.Pending)));
    }

    public string? GetEffectiveRole(Guid eventId, Guid ownerId, Guid userId)
    {
        if (ownerId == userId) return "owner";
        return _db.EventMembers.Where(m => m.EventId == eventId && m.UserId == userId).Select(m => (string?)m.Role).FirstOrDefault();
    }

    /// <summary>Приглашение в друзья с копией строки участника («из друга — в участники», данные снимка).</summary>
    public void InviteShare(Guid ownerUserId, Guid eventId, Guid targetUserId, string? role)
    {
        var ev = GetOwned(ownerUserId, eventId);
        var normalized = (role ?? "viewer").ToLowerInvariant() is "editor" ? "editor" : "viewer";
        if (string.Equals(normalized, "owner", StringComparison.OrdinalIgnoreCase)) normalized = "viewer";
        if (!_db.Users.Any(u => u.Id == targetUserId)) throw new ValidationException("Пользователь не найден.");
        if (targetUserId == ev.OwnerUserId) throw new ValidationException("Владелец мероприятия уже имеет роль owner.");
        var existing = _db.EventMembers.FirstOrDefault(m => m.EventId == eventId && m.UserId == targetUserId);
        if (existing is not null)
        {
            existing.Role = normalized;
            existing.Pending = true;
        }
        else
        {
            _db.EventMembers.Add(new EventMember { EventId = eventId, UserId = targetUserId, Role = normalized, JoinedAtUtc = DateTime.UtcNow, Pending = true });
        }
        _db.SaveChanges();
    }

    /// <summary>Гарантировать строку-приглашение (pending) для пользователя.
    /// Если членство уже принято (Pending=false) — приглашение не нужно, доступ есть.
    /// Возвращает нормализованную роль и признак «приглашение отправлено/обновлено».</summary>
    public (string Role, bool Invited) EnsurePendingInvite(Guid eventId, Guid targetUserId, string? role)
    {
        var normalized = (role ?? "viewer").ToLowerInvariant() is "editor" ? "editor" : "viewer";
        if (string.Equals(normalized, "owner", StringComparison.OrdinalIgnoreCase)) normalized = "viewer";
        if (!_db.Users.Any(u => u.Id == targetUserId)) throw new ValidationException("Пользователь не найден.");

        var existing = _db.EventMembers.FirstOrDefault(m => m.EventId == eventId && m.UserId == targetUserId);
        if (existing is not null)
        {
            if (!existing.Pending) return (normalized, false);   // доступ уже выдан
            existing.Role = normalized;
        }
        else
        {
            _db.EventMembers.Add(new EventMember
            {
                EventId = eventId,
                UserId = targetUserId,
                Role = normalized,
                JoinedAtUtc = DateTime.UtcNow,
                Pending = true,
            });
        }

        _db.SaveChanges();
        return (normalized, true);
    }

    /// <summary>Принять приглашение в мероприятие (вступление по токену инвайта).</summary>
    public void AcceptShare(Guid targetUserId, Guid eventId)
    {
        var row = _db.EventMembers.FirstOrDefault(m => m.EventId == eventId && m.UserId == targetUserId);
        if (row is not null)
        {
            if (row.Pending) { row.Pending = false; _db.SaveChanges(); }
            EnsureParticipantRow(targetUserId, eventId);
            return;
        }
        _db.EventMembers.Add(new EventMember { EventId = eventId, UserId = targetUserId, Role = "participant", JoinedAtUtc = DateTime.UtcNow, Pending = false });
        _db.SaveChanges();
        EnsureParticipantRow(targetUserId, eventId);
    }

    /// <summary>Принявший приглашение сам оказывается в списке участников:
    /// строка с суммой 0, имя — снимок из профиля. Дубликат не создаётся
    /// (если гостя уже добавили как участника — строка остаётся с его суммой);
    /// при лимите 100 участников строка не добавляется — доступ есть, состав не растёт.</summary>
    private void EnsureParticipantRow(Guid userId, Guid eventId)
    {
        if (_db.EventParticipants.Any(p => p.EventId == eventId && p.UserId == userId))
        {
            return;
        }
        if (_db.EventParticipants.Count(p => p.EventId == eventId) >= ParticipantInput.MaxParticipants)
        {
            return;
        }

        var user = _db.Users.Find(userId);
        var name = (user?.DisplayName ?? string.Empty).Trim();
        var maxPosition = _db.EventParticipants
            .Where(p => p.EventId == eventId)
            .Max(p => (int?)p.Position) ?? -1;

        _db.EventParticipants.Add(new EventParticipant
        {
            EventId = eventId,
            UserId = userId,
            Name = name.Length >= 1 ? name : "Пользователь",
            PaidAmount = 0,
            NoShare = false,
            Role = "participant",
            Position = maxPosition + 1,
        });
        _db.SaveChanges();
        Touch(eventId);
    }

    /// <summary>Отозвать своё вступление (покинуть мероприятие); onlyPending=true — только строку-приглашение (decline не выгоняет действующего члена).</summary>
    public void RemoveShare(Guid userId, Guid eventId, bool onlyPending = false)
    {
        var row = _db.EventMembers.FirstOrDefault(m => m.EventId == eventId && m.UserId == userId && (!onlyPending || m.Pending));
        if (row is not null) { _db.EventMembers.Remove(row); _db.SaveChanges(); }
    }

    /// <summary>Ожидающие ПРИНЯТИЯ приглашения текущего пользователя: { eventId, eventName, role }.</summary>
    public IReadOnlyList<object> ListPendingFor(Guid userId)
    {
        return _db.EventMembers
            .Where(m => m.UserId == userId && m.Pending)
            .Join(_db.ExpenseEvents, m => m.EventId, e => e.Id, (m, e) => new { e.Id, e.Name, m.Role })
            .ToList<object>();
    }

    /// <summary>Моя роль (owner/editor/viewer/null).</summary>
    public string? MySharingRole(Guid userId, Guid eventId)
    {
        return MemberRoleOrNull(userId, eventId);
    }

    /// <summary>Отметка «изменено» (вызывается при смене участников/настроек).</summary>
    public void Touch(Guid eventId)
    {
        var ev = _db.ExpenseEvents.Find(eventId);
        if (ev is null)
        {
            return;
        }

        ev.UpdatedAtUtc = DateTime.UtcNow;
        _db.SaveChanges();
    }

    /// <summary>Название: 1..100 символов после trim; пусто — стандартное.</summary>
    private static string NormalizeName(string? name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return "Мероприятие";
        }

        if (trimmed.Length > 100)
        {
            throw new ValidationException("Название слишком длинное: максимум 100 символов.");
        }

        return trimmed;
    }
}
