namespace Payflow.Core;

/// <summary>Статус оптимальности полученного набора транзакций.</summary>
public enum OptimalityStatus
{
    /// <summary>Транзакции не требуются (все балансы нулевые).</summary>
    NoTransfersNeeded,

    /// <summary>Количество транзакций доказанно минимально (полный поиск завершён
    /// либо достигнут независимый верхний предел).</summary>
    ProvenOptimal,

    /// <summary>Решение найдено эвристикой/ограниченным поиском: корректно и не хуже
    /// нижней границы, но глобальная минимальность не доказана.</summary>
    Heuristic,
}

/// <summary>
/// Транзакция в «единицах баланса»: сумма = AmountUnits / Denominator рублей.
/// Индексы ссылаются на список участников, переданный в расчёт.
/// </summary>
public sealed record RawTransfer(int FromIndex, int ToIndex, long AmountUnits)
{
    /// <summary>Создаёт транзакцию с проверкой: разные участники, положительная сумма.</summary>
    public static RawTransfer Create(int fromIndex, int toIndex, long amountUnits)
    {
        if (fromIndex == toIndex)
        {
            throw new ArgumentException("Отправитель и получатель не могут совпадать.", nameof(fromIndex));
        }

        if (amountUnits <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(amountUnits), "Сумма должна быть положительной.");
        }

        return new RawTransfer(fromIndex, toIndex, amountUnits);
    }
}

/// <summary>Результат минимизации числа переводов для набора ненулевых балансов.</summary>
public sealed record MinimizeResult(
    IReadOnlyList<RawTransfer> Transfers,
    OptimalityStatus Optimality,
    long LowerBoundTransfers,
    long NodesVisited,
    double ElapsedMs,
    bool ExactSearchCompleted)
{
    /// <summary>Готовое решение без транзакций.</summary>
    public static MinimizeResult NoTransfers { get; } = new(
        Array.Empty<RawTransfer>(),
        OptimalityStatus.NoTransfersNeeded,
        0,
        0,
        0,
        true);
}
