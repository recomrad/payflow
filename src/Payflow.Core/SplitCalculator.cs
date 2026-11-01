namespace Payflow.Core;

/// <summary>
/// Расчёт распределения расходов мероприятия.
///
/// Правила:
/// * общий бюджет T — сумма всех взносов;
/// * участники без флага «Не скидывается» несут долю T/n каждый (n — их число);
/// * участник с флагом «Не скидывается» доли не несёт (справедливая доля 0),
///   его взнос полностью компенсируется: баланс = +взнос (он может только
///   получать деньги, никогда не должен);
/// * если n = 0 — деление на ноль не выполняется, расчёт невозможен
///   (возвращается понятное сообщение);
/// * все вычисления — целочисленные: баланс в «единицах» B_i = n·p_i − доля_n,
///   где доля_n = T для скидывающихся и 0 для «не скидывающихся»;
///   сумма B_i = 0, что позволяет использовать точную минимизацию переводов.
/// </summary>
public static class SplitCalculator
{
    /// <summary>Бюджет точного поиска по умолчанию (общий, включая эвристику).</summary>
    public static readonly TimeSpan DefaultBudget = TimeSpan.FromMilliseconds(300);

    /// <summary>Выполняет полный расчёт: доли, балансы, транзакции.</summary>
    public static SplitCalculation Compute(
        IReadOnlyList<ParticipantInput> participants,
        RoundingMode mode = RoundingModeInfo.Default,
        TimeSpan? exactBudget = null)
    {
        if (participants is null)
        {
            throw new ArgumentNullException(nameof(participants));
        }

        if (participants.Count == 0)
        {
            return SplitCalculation.NoParticipants;
        }

        if (participants.Count > ParticipantInput.MaxParticipants)
        {
            throw new ArgumentException(
                $"Слишком много участников: максимум {ParticipantInput.MaxParticipants}.",
                nameof(participants));
        }

        long total = 0;
        foreach (var p in participants)
        {
            if (p.PaidAmount < 0)
            {
                throw new ArgumentException("Сумма взноса не может быть отрицательной.", nameof(participants));
            }

            if (total > long.MaxValue - p.PaidAmount)
            {
                throw new OverflowException("Сумма взносов выходит за допустимый диапазон.");
            }

            total += p.PaidAmount;
        }

        int n = 0;
        foreach (var p in participants)
        {
            if (!p.NoShare)
            {
                n++;
            }
        }

        var per = new List<SplitCalculation.ParticipantSplitInfo>(participants.Count);

        if (n == 0)
        {
            // Деление на ноль исключено: сообщаем, что расчёт невозможен.
            foreach (var p in participants)
            {
                per.Add(new SplitCalculation.ParticipantSplitInfo(
                    p.Id,
                    p.PaidAmount,
                    ExactAmount.Whole(0),
                    ExactAmount.Whole(p.PaidAmount)));
            }

            return new SplitCalculation
            {
                TotalPaid = total,
                ShareableCount = 0,
                Participants = per,
                SplitPossible = false,
                Error = "Нельзя рассчитать: нет участников, которые скидываются. " +
                        "Снимите флаг «Не скидывается» хотя бы у одного участника.",
                Transactions = Array.Empty<SplitCalculation.SplitTransaction>(),
                Minimization = MinimizeResult.NoTransfers,
            };
        }

        var balances = new long[participants.Count];
        for (int i = 0; i < participants.Count; i++)
        {
            var p = participants[i];
            long shareNumerator = p.NoShare ? 0 : total; // доля = shareNumerator / n
            // B_i = n·(p_i − share) = n·p_i − shareNumerator
            long b = CheckedMultiply(n, p.PaidAmount) - shareNumerator;
            balances[i] = b;

            per.Add(new SplitCalculation.ParticipantSplitInfo(
                p.Id,
                p.PaidAmount,
                ExactAmount.Create(shareNumerator, n),
                ExactAmount.Create(b, n)));
        }

        var minimization = TransactionMinimizer.Minimize(balances, exactBudget ?? DefaultBudget);

        var transactions = new List<SplitCalculation.SplitTransaction>(minimization.Transfers.Count);
        foreach (var t in minimization.Transfers)
        {
            transactions.Add(new SplitCalculation.SplitTransaction(
                participants[t.FromIndex].Id,
                participants[t.ToIndex].Id,
                ExactAmount.Create(t.AmountUnits, n)));
        }

        return new SplitCalculation
        {
            TotalPaid = total,
            ShareableCount = n,
            Participants = per,
            SplitPossible = true,
            Error = null,
            Transactions = transactions,
            Minimization = minimization,
        };
    }

    private static long CheckedMultiply(int a, long b)
    {
        if (a > 0 && b > long.MaxValue / a)
        {
            throw new OverflowException("Переполнение при расчёте балансов.");
        }

        return a * b;
    }
}
