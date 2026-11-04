using Payflow.Core;

namespace Payflow.Api.Models;

/// <summary>Участник в ответах API (ключ — Id, имя только для отображения).</summary>
public sealed record ParticipantDto(
    Guid Id,
    string Name,
    long PaidAmount,
    bool NoShare,
    int Position);

/// <summary>Создание участника. Все поля проверяются на сервере.</summary>
public sealed record CreateParticipantPayload
{
    public string? Name { get; init; }
    public long? PaidAmount { get; init; }
    public bool NoShare { get; init; }
}

/// <summary>Обновление участника: задаются только переданные поля.</summary>
public sealed record UpdateParticipantPayload
{
    public string? Name { get; init; }
    public long? PaidAmount { get; init; }
    public bool? NoShare { get; init; }
}

/// <summary>
/// Запрос расчёта: режим округления (опционально — бюджет точного поиска, мс).
/// Если передан <see cref="Participants"/> — расчёт выполняется для этого явного
/// списка БЕЗ сохранения в базу (локальный режим неавторизованного клиента);
/// если нет — для сохранённых участников мероприятия.
/// </summary>
public sealed record SplitRequest
{
    public string? RoundingMode { get; init; }
    public int? ExactBudgetMs { get; init; }
    public List<SnapshotParticipant>? Participants { get; init; }
}

/// <summary>Участник в явном списке для расчёта и в снапшоте синхронизации.</summary>
public sealed record SnapshotParticipant
{
    public string? Name { get; init; }
    public long? PaidAmount { get; init; }
    public bool NoShare { get; init; }
}

/// <summary>
/// Снапшот локальных данных клиента (JSON из localStorage браузера).
/// При авторизации фронтенд отправляет его на <c>POST /api/sync</c> —
/// сервер заменяет сохранённые данные пользователя этим снапшотом.
/// </summary>
public sealed record SyncRequest
{
    public List<SnapshotParticipant>? Participants { get; init; }
    public UpdateSettingsPayload? Settings { get; init; }
}

/// <summary>Ответ синхронизации: созданные участники (с Id) и настройки.</summary>
public sealed record SyncResponse
{
    public required List<ParticipantDto> Participants { get; init; }
    public required SettingsDto Settings { get; init; }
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
