using System.Diagnostics;
using Payflow.Core;

namespace Payflow.Tests;

/// <summary>
/// Тесты минимизации числа переводов (TransactionMinimizer).
/// Включают контрпримеры жадному алгоритму, сверку с перебором
/// (гарантированный оптимум) и поведение на 100 участниках.
/// </summary>
public class MinimizerTests
{
    /// <summary>Перебор всех разбиений на нулевые группы — эталонный оптимум.</summary>
    /// <returns>Максимальное число групп (null, если не удалось).</returns>
    private static int? BruteForceMaxGroups(long[] balances)
    {
        var nz = balances.Where(b => b != 0).ToList();
        int n = nz.Count;
        if (n == 0)
        {
            return 0;
        }

        if (n > 12)
        {
            return null;
        }

        int full = 1 << n;
        // sum[mask] — сумма балансов в маске.
        var sum = new long[full];
        var bits = new int[full];
        for (int mask = 1; mask < full; mask++)
        {
            int lsb = mask & -mask;
            int bit = System.Numerics.BitOperations.Log2((uint)lsb);
            int rest = mask ^ lsb;
            sum[mask] = sum[rest] + nz[bit];
            bits[mask] = bits[rest] + 1;
        }

        // dp[mask] — максимальное число нулевых групп в разбиении маски.
        var dp = new int[full];
        for (int mask = 1; mask < full; mask++)
        {
            if (sum[mask] != 0)
            {
                continue;
            }

            int best = 1; // сама маска — одна группа
            for (int sub = (mask - 1) & mask; sub > 0; sub = (sub - 1) & mask)
            {
                if (sum[sub] != 0 || sum[mask ^ sub] != 0)
                {
                    continue;
                }

                // Симметрия: считаем каждое разбиение один раз.
                if (sub > (mask ^ sub))
                {
                    continue;
                }

                best = Math.Max(best, dp[sub] + dp[mask ^ sub]);
            }

            dp[mask] = best;
        }

        return dp[full - 1];
    }

    private static void AssertValid(long[] balances, MinimizeResult result)
    {
        Assert.True(TransactionMinimizer.IsSettlementValid(balances, result.Transfers));
        Assert.True(result.Transfers.Count >= result.LowerBoundTransfers,
            $"Переводов {result.Transfers.Count} < нижней границы {result.LowerBoundTransfers}");
    }

    [Fact]
    public void Empty_AllZero_NoTransfers()
    {
        var result = TransactionMinimizer.Minimize(Array.Empty<long>());
        Assert.Empty(result.Transfers);
        Assert.Equal(OptimalityStatus.NoTransfersNeeded, result.Optimality);

        var zeros = TransactionMinimizer.Minimize(new long[] { 0, 0, 0 });
        Assert.Empty(zeros.Transfers);
    }

    [Fact]
    public void BalancedSumRequired()
    {
        Assert.Throws<ArgumentException>(() => TransactionMinimizer.Minimize(new[] { 1L, -2L }));
    }

    [Fact]
    public void SinglePair()
    {
        var balances = new[] { -50L, 50L };
        var result = TransactionMinimizer.Minimize(balances);
        var t = Assert.Single(result.Transfers);
        Assert.Equal(0, t.FromIndex);
        Assert.Equal(1, t.ToIndex);
        Assert.Equal(50, t.AmountUnits);
        Assert.Equal(OptimalityStatus.ProvenOptimal, result.Optimality);
    }

    /// <summary>
    /// Контрпример жадному алгоритму «максимальный должник ↔ максимальный кредитор».
    ///
    /// Балансы: −11, −9, −3 (должники) и +4, +9, +10 (кредиторы).
    /// Жадный: −11→+10 (10), −1→+9 (1), −9→+9 (8), −3→+4 (3), +1→+...
    /// — 5 переводов: жадный «съедает» +9, который в оптимуме образует
    /// точную пару {−9, +9}.
    /// Оптимум: группы {−9, +9} и {−11, −3, +4, +10} → 1 + 3 = 4 перевода.
    /// </summary>
    [Fact]
    public void GreedyCounterexample_One_OptimumFound()
    {
        var balances = new[] { -11L, -9L, -3L, 4L, 9L, 10L };
        int greedy = CountGreedy(balances);
        int optimal = balances.Count(b => b != 0) - BruteForceMaxGroups(balances).Value;

        Assert.Equal(5, greedy);   // фиксируем свойство контрпримера
        Assert.Equal(4, optimal);
        Assert.True(greedy > optimal);

        var result = TransactionMinimizer.Minimize(balances);
        AssertValid(balances, result);
        Assert.Equal(4, result.Transfers.Count);
        Assert.Equal(OptimalityStatus.ProvenOptimal, result.Optimality);
    }

    /// <summary>
    /// Ещё один контрпример: −12, −7, −4 | +5, +7, +11.
    /// Жадный — 5 переводов; оптимум: группы {−4, −7, +11} и {−12, +5, +7} → 4 перевода.
    /// </summary>
    [Fact]
    public void GreedyCounterexample_Two_OptimumFound()
    {
        var balances = new[] { -12L, -7L, -4L, 5L, 7L, 11L };
        int greedy = CountGreedy(balances);
        int optimal = balances.Count(b => b != 0) - BruteForceMaxGroups(balances).Value;

        Assert.Equal(5, greedy);
        Assert.Equal(4, optimal);

        var result = TransactionMinimizer.Minimize(balances);
        AssertValid(balances, result);
        Assert.Equal(4, result.Transfers.Count);
    }

    [Fact]
    public void ThreePairs_Exact()
    {
        var balances = new[] { -1L, -2L, -3L, 1L, 2L, 3L };
        var result = TransactionMinimizer.Minimize(balances);

        Assert.Equal(3, result.Transfers.Count);
        Assert.Equal(OptimalityStatus.ProvenOptimal, result.Optimality);
        AssertValid(balances, result);
    }

    [Fact]
    public void OneDebtorManyCreditors_MinTwoTransfers()
    {
        var balances = new[] { -10L, 3L, 3L, 4L };
        var result = TransactionMinimizer.Minimize(balances);

        Assert.Equal(3, result.Transfers.Count); // нижняя граница: max(должников, кредиторов)
        Assert.Equal(OptimalityStatus.ProvenOptimal, result.Optimality);
        AssertValid(balances, result);
    }

    /// <summary>
    /// Требование: две прямые исходящие транзакции (A→B, A→C) предпочтительнее
    /// цепочной (A→B, B→C) при равном числе переводов.
    ///
    /// Балансы: A −5, B +3, C +2 (A должен и B, и C).
    /// Старая схема «звезда с хабом» давала цепочку: A→B 5, B→C 2
    /// (B — одновременно и получатель, и отправитель).
    /// Верный выбор: A→B 3, A→C 2 — те же два перевода, без «реле».
    /// </summary>
    [Fact]
    public void Preference_DirectOverChain_NoRelayParticipants()
    {
        var balances = new[] { -5L, 3L, 2L };
        var result = TransactionMinimizer.Minimize(balances);

        Assert.Equal(2, result.Transfers.Count);
        Assert.Equal(OptimalityStatus.ProvenOptimal, result.Optimality);
        AssertValid(balances, result);

        // Ни один участник не является одновременно отправителем и получателем.
        var senders = result.Transfers.Select(t => t.FromIndex).ToHashSet();
        var receivers = result.Transfers.Select(t => t.ToIndex).ToHashSet();
        Assert.Empty(senders.Intersect(receivers));

        // Конкретно: A (индекс 0) платит напрямую и B, и C.
        Assert.Equal(
            new HashSet<int> { 1, 2 },
            result.Transfers.Where(t => t.FromIndex == 0).Select(t => t.ToIndex).ToHashSet());
    }

    /// <summary>
    /// Один должник и несколько кредиторов: должник — единственный отправитель,
    /// цепочек «должник → кредитор → кредитор» нет.
    /// </summary>
    [Fact]
    public void Preference_DirectOverChain_OneDebtorManyCreditors()
    {
        var balances = new[] { -10L, 3L, 3L, 4L };
        var result = TransactionMinimizer.Minimize(balances);

        Assert.Equal(3, result.Transfers.Count);
        Assert.Equal(OptimalityStatus.ProvenOptimal, result.Optimality);
        AssertValid(balances, result);

        var senders = result.Transfers.Select(t => t.FromIndex).ToHashSet();
        var receivers = result.Transfers.Select(t => t.ToIndex).ToHashSet();
        Assert.Empty(senders.Intersect(receivers));

        // Единственный отправитель — должник (индекс 0).
        Assert.Equal(0, result.Transfers.Select(t => t.FromIndex).Distinct().Single());
    }

    /// <summary>
    /// Случайная проверка инварианта «без реле»: в любой сгенерированной
    /// задаче ни один участник не должен одновременно отправлять и получать.
    /// </summary>
    [Fact]
    public void RandomSweep_NoRelayParticipants()
    {
        var rng = new Random(20261102);
        int checkedCases = 0;

        for (int iter = 0; iter < 500; iter++)
        {
            int n = rng.Next(3, 10);
            var values = new List<long>();
            long sum = 0;
            for (int i = 0; i < n - 1; i++)
            {
                long v = rng.Next(1, 50) * (rng.Next(2) == 0 ? -1 : 1);
                values.Add(v);
                sum += v;
            }

            values.Add(-sum); // замыкаем сумму в ноль
            var balances = values.Where(v => v != 0).ToArray();
            if (balances.Length < 3)
            {
                continue;
            }

            var result = TransactionMinimizer.Minimize(balances);
            AssertValid(balances, result);

            var senders = result.Transfers.Select(t => t.FromIndex).ToHashSet();
            var receivers = result.Transfers.Select(t => t.ToIndex).ToHashSet();
            Assert.Empty(senders.Intersect(receivers));
            checkedCases++;
        }

        Assert.True(checkedCases > 100, "Слишком мало итераций проверки");
    }

    /// <summary>
    /// Нулевой баланс среди участников: группа содержит «пропущенные» глобальные
    /// индексы. Проверка, что урегулирование строится по глобальным индексам
    /// (регрессия: позиционная индексация остатков давала выход за границы
    /// или неверные суммы).
    /// </summary>
    [Fact]
    public void ZeroBalanceParticipant_GroupWithSkippedIndexes_SettlesDirectly()
    {
        var balances = new[] { -5L, 0L, 3L, 2L };
        var result = TransactionMinimizer.Minimize(balances);

        Assert.Equal(2, result.Transfers.Count);
        Assert.Equal(OptimalityStatus.ProvenOptimal, result.Optimality);
        AssertValid(balances, result);

        // Должник (индекс 0) платит напрямую кредиторам (индексы 2 и 3).
        var senders = result.Transfers.Select(t => t.FromIndex).ToHashSet();
        var receivers = result.Transfers.Select(t => t.ToIndex).ToHashSet();
        Assert.Empty(senders.Intersect(receivers));
        Assert.Equal(new HashSet<int> { 2, 3 },
            result.Transfers.Where(t => t.FromIndex == 0).Select(t => t.ToIndex).ToHashSet());
    }

    [Fact]
    public void RandomSweep_MatchesBruteForceOptimum_AndBeatsOrEqualsGreedy()
    {
        var rng = new Random(20261101);
        int failures = 0;
        int greedyWorseCases = 0;

        for (int iter = 0; iter < 300 && failures < 5; iter++)
        {
            int n = rng.Next(3, 9);
            var values = new List<long>();
            long sum = 0;
            for (int i = 0; i < n - 1; i++)
            {
                long v = rng.Next(1, 40) * (rng.Next(2) == 0 ? -1 : 1);
                values.Add(v);
                sum += v;
            }

            values.Add(-sum); // замыкаем сумму в ноль
            var balances = values.Where(v => v != 0).ToArray();
            if (balances.Length < 3)
            {
                continue;
            }

            int optimalGroups = BruteForceMaxGroups(balances).Value;
            int optimalTransfers = balances.Length - optimalGroups;

            var result = TransactionMinimizer.Minimize(balances);
            AssertValid(balances, result);

            if (result.Transfers.Count != optimalTransfers)
            {
                failures++;
                Assert.Fail(
                    $"iter={iter} balances=[{string.Join(",", balances)}] " +
                    $"получено={result.Transfers.Count} оптимум={optimalTransfers} " +
                    $"статус={result.Optimality}");
            }
        }

        // Отдельно фиксируем случаи, где жадный алгоритм даёт БОЛЬШЕ, чем оптимум
        // (требование ТЗ: тесты для таких случаев).
        for (int iter = 0; iter < 2000; iter++)
        {
            int n = rng.Next(4, 8);
            var values = new List<long>();
            long sum = 0;
            for (int i = 0; i < n - 1; i++)
            {
                long v = rng.Next(1, 15) * (rng.Next(2) == 0 ? -1 : 1);
                values.Add(v);
                sum += v;
            }

            values.Add(-sum);
            var balances = values.Where(v => v != 0).ToArray();
            if (balances.Length < 4)
            {
                continue;
            }

            int optimalGroups = BruteForceMaxGroups(balances).Value;
            int optimalTransfers = balances.Length - optimalGroups;

            // Жадный расчёт (референсная реализация «макс ↔ макс»).
            int greedyTransfers = CountGreedy(balances);
            if (greedyTransfers > optimalTransfers)
            {
                greedyWorseCases++;
                var result = TransactionMinimizer.Minimize(balances);
                Assert.True(result.Transfers.Count <= optimalTransfers);
            }
        }

        // В случайных малых примерах такие случаи обязаны встречаться —
        // иначе тест бессмысленен.
        Assert.True(greedyWorseCases > 0, "Контрпримеры жадному алгоритму не найдены — тест невалиден");
    }

    private static int CountGreedy(long[] balances)
    {
        var d = balances.Where(b => b < 0).Select(b => -b).OrderByDescending(x => x).ToList();
        var c = balances.Where(b => b > 0).ToList().OrderByDescending(x => x).ToList();
        int di = 0, ci = 0, count = 0;
        long dRem = di < d.Count ? d[0] : 0, cRem = ci < c.Count ? c[0] : 0;
        while (di < d.Count && ci < c.Count)
        {
            long amt = Math.Min(dRem, cRem);
            if (amt > 0) count++;
            dRem -= amt;
            cRem -= amt;
            if (dRem == 0) { di++; dRem = di < d.Count ? d[di] : 0; }
            if (cRem == 0) { ci++; cRem = ci < c.Count ? c[ci] : 0; }
        }

        return count;
    }

    [Fact]
    public void HundredParticipants_RunsFast_AndIsCorrect()
    {
        var rng = new Random(7);
        var balances = new long[100];
        long sum = 0;
        for (int i = 0; i < 99; i++)
        {
            long v = rng.Next(1, 10_000) * (rng.Next(2) == 0 ? -1 : 1);
            balances[i] = v;
            sum += v;
        }

        balances[99] = -sum;

        var sw = Stopwatch.StartNew();
        var result = TransactionMinimizer.Minimize(balances, TimeSpan.FromMilliseconds(500));
        sw.Stop();

        Assert.True(TransactionMinimizer.IsSettlementValid(balances, result.Transfers));
        int nz = balances.Count(b => b != 0);
        Assert.True(result.Transfers.Count <= nz - 1,
            $"Жадный даёт не более n−1: {result.Transfers.Count} ≤ {nz - 1}");
        Assert.True(result.Transfers.Count >= result.LowerBoundTransfers);
        // Бюджет ограничен: общее время (эвристика + точный поиск) должно быть умеренным.
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"слишком долго: {sw.Elapsed}");
    }

    [Fact]
    public void HundredParticipants_AllEqualPairs_Minimal()
    {
        // 100 участников: 50 пар (−X, +X) — оптимум 50 переводов.
        var balances = new long[100];
        for (int i = 0; i < 50; i++)
        {
            balances[2 * i] = -1000 - i;
            balances[2 * i + 1] = 1000 + i;
        }

        var result = TransactionMinimizer.Minimize(balances);
        Assert.Equal(50, result.Transfers.Count);
        Assert.Equal(OptimalityStatus.ProvenOptimal, result.Optimality);
        Assert.True(TransactionMinimizer.IsSettlementValid(balances, result.Transfers));
    }

    [Fact]
    public void LargeValues_NoOverflow()
    {
        var balances = new[] { -1_000_000_000L, 999_999_999L, 1L };
        var result = TransactionMinimizer.Minimize(balances);
        AssertValid(balances, result);
        Assert.Equal(2, result.Transfers.Count);
    }

    [Fact]
    public void BudgetRespected_TinyBudget()
    {
        // Мелкий бюджет: поиск обязан остановиться в пределах разумного,
        // решение при этом остаётся корректным (не хуже эвристики).
        var rng = new Random(3);
        var balances = new List<long>();
        long sum = 0;
        for (int i = 0; i < 15; i++)
        {
            long v = rng.Next(1, 50) * (rng.Next(2) == 0 ? -1 : 1);
            balances.Add(v);
            sum += v;
        }

        balances.Add(-sum);

        var sw = Stopwatch.StartNew();
        var result = TransactionMinimizer.Minimize(balances.ToArray(), TimeSpan.FromMilliseconds(1));
        sw.Stop();

        Assert.True(TransactionMinimizer.IsSettlementValid(balances.ToArray(), result.Transfers));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void ResultIsDeterministic()
    {
        var balances = new[] { -4L, -1L, -1L, 1L, 2L, 3L, -7L, 7L };
        var r1 = TransactionMinimizer.Minimize(balances);
        var r2 = TransactionMinimizer.Minimize(balances);
        Assert.Equal(r1.Transfers.Count, r2.Transfers.Count);
        Assert.Equal(r1.Optimality, r2.Optimality);
    }
}
