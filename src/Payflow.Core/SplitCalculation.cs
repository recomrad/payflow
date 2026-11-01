namespace Payflow.Core;

/// <summary>
/// Результат расчёта распределения расходов для одного мероприятия.
/// Все идентификаторы — идентификаторы участников из входного списка
/// (имена нигде не используются как ключи).
/// </summary>
public sealed record SplitCalculation
{
    /// <summary>Общий бюджет: сумма всех взносов (целые рубли).</summary>
    public required long TotalPaid { get; init; }

    /// <summary>Число участников, несущих долю расходов (без флага «Не скидывается»).</summary>
    public required int ShareableCount { get; init; }

    /// <summary>Взносы, справедливые доли и балансы каждого участника.</summary>
    public required IReadOnlyList<ParticipantSplitInfo> Participants { get; init; }

    /// <summary>False, если расчёт невозможен (нет ни одного участника, несущего долю).</summary>
    public required bool SplitPossible { get; init; }

    /// <summary>Текст ошибки (при SplitPossible = false) либо null.</summary>
    public string? Error { get; init; }

    /// <summary>Точный набор транзакций (может быть пустым).</summary>
    public required IReadOnlyList<SplitTransaction> Transactions { get; init; }

    /// <summary>Сведения о минимизации: статус оптимальности, нижняя граница, время поиска.</summary>
    public required MinimizeResult Minimization { get; init; }

    /// <summary>
    /// Округлённая (по режиму) сумма транзакции в целых рублях, ≥ 1.
    /// Для режима без округления возвращает целую часть — точное значение
    /// смотрите в <see cref="SplitTransaction.Amount"/>.
    /// </summary>
    public static long RoundedAmount(SplitTransaction t, RoundingMode mode) =>
        DisplayRounding.Round(t.Amount.Numerator, t.Amount.Denominator, mode);

    public sealed record ParticipantSplitInfo(
        Guid ParticipantId,
        long PaidAmount,
        ExactAmount FairShare,
        ExactAmount Balance)
    {
        /// <summary>Положительный баланс — участник должен получить; отрицательный — должен передать.</summary>
    }

    public sealed record SplitTransaction(
        Guid Id,
        Guid FromParticipantId,
        Guid ToParticipantId,
        ExactAmount Amount)
    {
        public SplitTransaction(Guid fromParticipantId, Guid toParticipantId, ExactAmount amount)
            : this(Guid.NewGuid(), fromParticipantId, toParticipantId, amount)
        {
        }
    }

    /// <summary>Состояние «участников нет».</summary>
    public static SplitCalculation NoParticipants { get; } = new()
    {
        TotalPaid = 0,
        ShareableCount = 0,
        Participants = Array.Empty<ParticipantSplitInfo>(),
        SplitPossible = false,
        Error = "Участников пока нет. Добавьте первого участника.",
        Transactions = Array.Empty<SplitTransaction>(),
        Minimization = MinimizeResult.NoTransfers,
    };
}
