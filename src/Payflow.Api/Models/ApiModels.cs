using Payflow.Core;

namespace Payflow.Api.Models;

/// <summary>Участник мероприятия в ответах API (ключ — Id, имя только для отображения).
/// UserId — привязка к аккаунту («участник-друг»); Invited — было ли отправлено
/// приглашение (pending-членство) при добавлении.</summary>
public sealed record ParticipantDto(
    Guid Id,
    string Name,
    long PaidAmount,
    bool NoShare,
    int Position,
    string Role = "participant",
    Guid? UserId = null,
    bool Invited = false);

/// <summary>Мероприятие (расчёт) в ответах API.</summary>
public sealed record EventDto(
    Guid Id,
    string Name,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    int ParticipantCount,
    // Моя роль в мероприятии: owner (хозяин) | editor | viewer (гость).
    string MyRole = "viewer");

/// <summary>Создание мероприятия. Пустое название — стандартное «Мероприятие».</summary>
/// <summary>Член мероприятия (доступ шаринга): роль, владелец, время вступления.</summary>
public sealed record EventMemberDto(
    Guid UserId,
    string DisplayName,
    string Role,
    bool IsOwner,
    DateTime JoinedAtUtc,
    bool Pending = false);

public sealed record ShareEventPayload(string? Email, string? Role);

public sealed record UserLookup(Guid Id, string DisplayName);

public sealed record AddEventMemberPayload
{
    public Guid? UserId { get; init; }
    public string? Role { get; init; }
}

public sealed record ParticipantFromUserPayload
{
    public Guid? UserId { get; init; }
}

public sealed record CreateEventPayload
{
    public string? Name { get; init; }
    /// <summary>Роль новых участников по умолчанию: participant | viewer.</summary>
    public string? DefaultParticipantRole { get; init; }
}

/// <summary>Переименование мероприятия (1..100 символов, проверяется на сервере).</summary>
public sealed record RenameEventPayload
{
    public string? Name { get; init; }
}

/// <summary>Создание участника. Все поля проверяются на сервере.</summary>
public sealed record CreateParticipantPayload
{
    public string? Name { get; init; }
    public long? PaidAmount { get; init; }
    public bool NoShare { get; init; }
    public string? Role { get; init; }
    /// <summary>Привязать участника к аккаунту (друг): строка появляется у добавившего
    /// сразу, а пользователю отправляется приглашение (pending-членство).</summary>
    public Guid? UserId { get; init; }
    /// <summary>Роль приглашения (viewer|editor); по умолчанию — роль мероприятия
    /// (DefaultParticipantRole) или viewer.</summary>
    public string? InviteRole { get; init; }
}

/// <summary>Обновление участника: задаются только переданные поля.</summary>
public sealed record UpdateParticipantPayload
{
    public string? Name { get; init; }
    public long? PaidAmount { get; init; }
    public bool? NoShare { get; init; }
    public string? Role { get; init; }
}

/// <summary>
/// Запрос расчёта: режим округления (опционально — бюджет точного поиска, мс).
/// Если передан <see cref="Participants"/> — расчёт выполняется для этого явного
/// списка БЕЗ сохранения в базу (локальный режим неавторизованного клиента);
/// если нет — для сохранённых участников мероприятия.
/// </summary>
public sealed record SplitRequest
{
    public List<SnapshotParticipant>? Participants { get; init; }
    /// <summary>
    /// Id мероприятия (авторизованный режим: участники берутся из базы).
    /// В локальном режиме вместо него — явный список <see cref="Participants"/>.
    /// </summary>
    public Guid? EventId { get; init; }
    public string? RoundingMode { get; init; }
    public int? ExactBudgetMs { get; init; }
}

/// <summary>Участник в явном списке для расчёта и в снапшоте синхронизации.</summary>
public sealed record SnapshotParticipant
{
    public string? Name { get; init; }
    public long? PaidAmount { get; init; }
    public bool NoShare { get; init; }
}

/// <summary>Одно мероприятие в снапшоте синхронизации (локальный режим).</summary>
public sealed record SyncEventPayload
{
    public string? Name { get; init; }
    public List<SnapshotParticipant>? Participants { get; init; }
    public UpdateSettingsPayload? Settings { get; init; }
}

/// <summary>
/// Снапшот локальных данных клиента (JSON из localStorage браузера).
/// При авторизации фронтенд отправляет его на <c>POST /api/sync</c> —
/// сервер заменяет все мероприятия пользователя этим снапшотом
/// (смысл — «перенос», а не «добавление»).
/// </summary>
/// <summary>Полезная нагрузка переименования (фаза 2 frontend).</summary>
public sealed record DisplayNamePayload { public string? Name { get; init; } }

public sealed record SyncRequest
{
    public List<SyncEventPayload>? Events { get; init; }
}

/// <summary>Мероприятие, созданное при синхронизации (с Id и участниками).</summary>
public sealed record SyncedEventDto
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required List<ParticipantDto> Participants { get; init; }
    public required SettingsDto Settings { get; init; }
}

/// <summary>Ответ синхронизации: созданные мероприятия (с Id) и их настройки.</summary>
public sealed record SyncResponse
{
    public required List<SyncedEventDto> Events { get; init; }
}

/// <summary>
/// Состояние сессии для клиента.
/// <c>Authenticated = false</c> — локальный режим: данные хранит сам клиент
/// (localStorage браузера), сервер выступает только расчётным движком.
/// <c>Authenticated = true</c> — данные хранятся на сервере в базе данных.
/// </summary>
public sealed record SessionInfo
{
    public required bool Authenticated { get; init; }
    /// <summary>"local" — нет сессии; "auth" — внешняя OAuth-сессия.</summary>
    public required string Mode { get; init; }
    public Guid? UserId { get; init; }
    public string? UserName { get; init; }
    /// <summary>Настроена ли авторизация на сервере (clientId/secret заданы).</summary>
    public required bool AuthConfigured { get; init; }
}

/// <summary>Статус минимизации переводов для клиента.</summary>
public static class Optimality
{
    public const string Proven = "proven";
    public const string Heuristic = "heuristic";
}

/// <summary>
/// Результат расчёта: доли, балансы и переводы.
/// Суммы для отображения округлены выбранным режимом (целые рубли, ≥ 1).
/// </summary>
public sealed record SplitResponse
{
    public required bool SplitPossible { get; init; }
    public string? Error { get; init; }
    public required long TotalPaid { get; init; }
    public required int ShareableCount { get; init; }
    public required RoundingMode RoundingMode { get; init; }
    public required List<ParticipantSplitDto> Participants { get; init; }
    public required List<TransferDto> Transfers { get; init; }
    /// <summary>"proven" — доказанная минимальность числа переводов; "heuristic" — эвристика.</summary>
    public required string Optimality { get; init; }
    public required long LowerBoundTransfers { get; init; }
    public required long ElapsedMs { get; init; }
    public required long NodesVisited { get; init; }
}

public sealed record ParticipantSplitDto(
    Guid Id,
    string Name,
    long PaidAmount,
    bool NoShare,
    long FairShareRub,
    long BalanceRub);

public sealed record TransferDto(
    Guid FromId,
    string FromName,
    Guid ToId,
    string ToName,
    long AmountRub);

/// <summary>Настройки приложения, доступные клиенту.</summary>
public sealed record SettingsDto
{
    public required RoundingMode RoundingMode { get; init; }
}

public sealed record UpdateSettingsPayload
{
    public string? RoundingMode { get; init; }
}

// ---------- Друзья и совместные мероприятия (фаза 2+: друзья) ----------

/// <summary>Пользователь в ответе поиска: совпадение по имени или email среди
/// зарегистрированных пользователей (кандидаты ограничены SearchCandidateLimit),
/// приоритет — совпадение с начала строки, затем друзья; не более 10.</summary>
public sealed record UserSearchDto(Guid UserId, string DisplayName, string? Email);

/// <summary>Запрос дружбы в списках входящих/исходящих: имена с обеих сторон
/// (исходящие показывают, кого я позвал; входящие — кто позвал меня).</summary>
public sealed record FriendRequestDto(
    Guid Id, Guid FromUserId, string FromDisplayName, Guid ToUserId, string ToDisplayName,
    string Status, DateTime CreatedAtUtc);

/// <summary>Подтверждённый друг (каноничная пара — направление не важно).</summary>
public sealed record FriendDto(Guid OtherUserId, string DisplayName);

/// <summary>Добавление в друзья: целевой пользователь.</summary>
public sealed record AddFriendPayload
{
    public Guid? ToUserId { get; init; }
    public string? Email { get; init; }
}

/// <summary>Ответ GET /api/friends: друзья + входящие + исходящие запросы.</summary>
public sealed record FriendsResponse
{
    public required List<FriendDto> Friends { get; init; }
    public required List<FriendRequestDto> Incoming { get; init; }
    public required List<FriendRequestDto> Outgoing { get; init; }
}
