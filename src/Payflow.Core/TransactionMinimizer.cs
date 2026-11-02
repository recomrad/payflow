using System.Diagnostics;

namespace Payflow.Core;

/// <summary>
/// Минимизация числа переводов при взаиморасчётах.
///
/// Формализация. У каждого ненулевого участника есть баланс B_i (целое число
/// «единиц баланса»; сумма по всем B_i равна нулю). Перевод — пара
/// (отправитель, получатель, положительная сумма); после всех переводов
/// баланс каждого участника становится нулевым.
///
/// Ключевое свойство, на которое опирается алгоритм: в любом корректном
/// расчёте каждый связный компонент графа переводов (k участников)
/// (а) обязан иметь нулевую сумму балансов и (б) требует не менее k − 1
/// переводов; и, наоборот, любая нулевая группа из k участников расчётна
/// ровно за k − 1 переводов («прямое» урегулирование должник↔кредитор,
/// без «реле»-участников, которые и отправляют, и получают). Поэтому
///
///     минимум переводов = n − (максимальное число нулевых групп в разбиении),
///
/// где n — число ненулевых участников. Задача о максимальном числе
/// дизъюнктных нулевых подмножеств — NP-трудная, поэтому для 100 участников
/// глобально оптимальный ответ не всегда достижим за разумное время.
///
/// Стратегия (подробнее — в DESIGN.md):
/// 1) жадное уравнивание «максимальный должник ↔ максимальный кредитор» —
///    корректный базовый расчёт, не более n − 1 переводов; НЕ оптимален:
///    жадный способ может связать в одну цепь участников, которые в оптимальном
///    расчёте образуют несколько независимых нулевых групп;
/// 2) локальное улучшение: пока в какой-либо группе есть нулевое подмножество
///    размера 2…4, отщепляем его отдельной группой (каждое отщепление
///    сокращает число переводов на 1); поиск подмножеств — O(k²) по парным
///    суммам с хеш-таблицами;
/// 3) ограниченный точный поиск (branch-and-bound) максимизации числа групп
///    с жёстким лимитом времени и числа узлов; при исчерпании лимита
///    возвращается лучшее найденное (не хуже эвристики) с меткой Heuristic.
///
/// Гарантии:
/// * решение всегда корректно (балансы сходятся в ноль, суммы positive,
///   нет самопереводов, нет повторяющейся пары «отправитель→получатель»);
/// * число переводов не меньше нижней границы max(должников, кредиторов);
/// * статус ProvenOptimal выдаётся только при полном исчерпании дерева
///   либо при достижении независимого верхнего предела;
/// * время выполнения ограничено бюджетом по умолчанию (250 мс).
/// </summary>
public static class TransactionMinimizer
{
    /// <summary>Бюджет точного поиска по умолчанию.</summary>
    public static readonly TimeSpan DefaultExactBudget = TimeSpan.FromMilliseconds(250);

    /// <summary>Лимит узлов дерева точного поиска (защита от вырожденных случаев).</summary>
    public const long DefaultNodeBudget = 2_000_000;

    /// <summary>Находит набор переводов, сходящий все балансы в ноль.</summary>
    /// <param name="balances">Балансы участников (отрицательный — должник). Сумма обязана быть 0.</param>
    /// <param name="exactBudget">Бюджет точного поиска (время).</param>
    /// <param name="nodeBudget">Лимит узлов дерева точного поиска.</param>
    public static MinimizeResult Minimize(long[] balances, TimeSpan? exactBudget = null, long nodeBudget = DefaultNodeBudget)
    {
        if (balances is null)
        {
            throw new ArgumentNullException(nameof(balances));
        }

        if (exactBudget is not null && exactBudget.Value < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(exactBudget));
        }

        long sum = 0;
        foreach (long b in balances)
        {
            if (sum > long.MaxValue - Math.Abs(b))
            {
                throw new OverflowException("Сумма балансов выходит за диапазон long.");
            }

            sum += b;
        }

        if (sum != 0)
        {
            throw new ArgumentException("Сумма балансов должна равняться нулю.", nameof(balances));
        }

        var sw = Stopwatch.StartNew();
        var budget = exactBudget ?? DefaultExactBudget;

        // Ненулевые участники (индексы в исходном массиве).
        var nz = new List<int>(balances.Length);
        for (int i = 0; i < balances.Length; i++)
        {
            if (balances[i] != 0)
            {
                nz.Add(i);
            }
        }

        if (nz.Count == 0)
        {
            return MinimizeResult.NoTransfers;
        }

        int debtors = 0, creditors = 0;
        foreach (int i in nz)
        {
            if (balances[i] < 0) debtors++; else creditors++;
        }

        long lowerBound = Math.Max(debtors, creditors);
        int upperGroups = nz.Count - (int)lowerBound; // максимум возможного числа групп

        // Фазы 1+2: жадный расчёт + локальное улучшение разбиением на нулевые группы.
        var groups = GreedyGroups(nz, balances);
        ImproveBySplitting(groups, balances);
        int heuristicGroups = groups.Count;
        int heuristicTransfers = nz.Count - heuristicGroups;

        // Если достигнута нижняя граница — оптимум доказан без точного поиска.
        if (heuristicTransfers == lowerBound)
        {
            return new MinimizeResult(
                BuildSettlement(groups, balances),
                OptimalityStatus.ProvenOptimal,
                lowerBound,
                0,
                sw.Elapsed.TotalMilliseconds,
                true);
        }

        // Фаза 3: ограниченный точный поиск максимизации числа групп.
        var values = nz.Select(i => balances[i]).ToArray();
        var order = OrderForSearch(values);
        var exact = new ExactSearch(values, order, budget, nodeBudget, upperGroups);
        int bestGroups = exact.Search(heuristicGroups);
        bool proven = exact.Completed || bestGroups >= upperGroups;

        List<List<int>> finalGroups = groups;
        if (bestGroups > heuristicGroups)
        {
            var rebuilt = exact.ReconstructBestGroups(nz);
            if (rebuilt is not null)
            {
                finalGroups = rebuilt;
            }
            else
            {
                // Восстановление разбиения не удалось — остаёмся на эвристике.
                bestGroups = heuristicGroups;
                proven = false;
            }
        }

        return new MinimizeResult(
            BuildSettlement(finalGroups, balances),
            proven ? OptimalityStatus.ProvenOptimal : OptimalityStatus.Heuristic,
            lowerBound,
            exact.NodesVisited,
            sw.Elapsed.TotalMilliseconds,
            exact.Completed);
    }

    /// <summary>
    /// Проверка корректности набора переводов: после всех переводов
    /// чистый денежный поток каждого участника равен его балансу
    /// (positive баланс — получил ровно свою долю, negative — уплатил),
    /// суммы positive, нет самопереводов и не более одного перевода
    /// между одной упорядоченной парой.
    /// </summary>
    public static bool IsSettlementValid(long[] balances, IReadOnlyList<RawTransfer> transfers)
    {
        var settle = balances.ToArray();
        foreach (var t in transfers)
        {
            if (t.FromIndex == t.ToIndex) return false;
            if (t.AmountUnits <= 0) return false;
            // Плательщик погашает свою (отрицательную) долю,
            // получатель — свою (положительную).
            settle[t.FromIndex] += t.AmountUnits;
            settle[t.ToIndex] -= t.AmountUnits;
        }

        foreach (long b in settle)
        {
            if (b != 0) return false;
        }

        var seen = new HashSet<(int, int)>();
        foreach (var t in transfers)
        {
            if (!seen.Add((t.FromIndex, t.ToIndex))) return false;
        }

        return true;
    }

    // ------------------------------------------------------------------
    // Жадный расчёт
    // ------------------------------------------------------------------

    /// <summary>
    /// Жадное уравнивание: максимальный должник платит максимальному кредитору.
    /// Возвращает связные компоненты (группы) расчёта. Корректно, но не оптимально.
    /// </summary>
    internal static List<List<int>> GreedyGroups(IReadOnlyList<int> nz, long[] balances)
    {
        var debtors = nz.Where(i => balances[i] < 0).OrderByDescending(i => -balances[i]).ToList();
        var creditors = nz.Where(i => balances[i] > 0).OrderByDescending(i => balances[i]).ToList();

        if (debtors.Count == 0 || creditors.Count == 0)
        {
            // Сумма ненулевых балансов равна нулю, значит оба списка непусты;
            // защита от вырожденных случаев.
            return nz.Select(i => new List<int> { i }).ToList();
        }

        var adjacency = nz.ToDictionary(i => i, _ => new List<int>());
        int di = 0, ci = 0;
        long dRem = -balances[debtors[0]];
        long cRem = balances[creditors[0]];

        while (di < debtors.Count && ci < creditors.Count)
        {
            long amount = Math.Min(dRem, cRem);
            int d = debtors[di], c = creditors[ci];
            adjacency[d].Add(c);
            adjacency[c].Add(d);
            dRem -= amount;
            cRem -= amount;
            if (dRem == 0)
            {
                di++;
                if (di < debtors.Count)
                {
                    dRem = -balances[debtors[di]];
                }
            }

            if (cRem == 0)
            {
                ci++;
                if (ci < creditors.Count)
                {
                    cRem = balances[creditors[ci]];
                }
            }
        }

        return Components(nz, adjacency);
    }

    private static List<List<int>> Components(IReadOnlyList<int> nodes, Dictionary<int, List<int>> adjacency)
    {
        var result = new List<List<int>>();
        var visited = new HashSet<int>();
        foreach (int start in nodes)
        {
            if (!visited.Add(start)) continue;
            var group = new List<int> { start };
            var queue = new Queue<int>();
            queue.Enqueue(start);
            while (queue.Count > 0)
            {
                int cur = queue.Dequeue();
                foreach (int next in adjacency[cur])
                {
                    if (visited.Add(next))
                    {
                        group.Add(next);
                        queue.Enqueue(next);
                    }
                }
            }

            result.Add(group);
        }

        return result;
    }

    // ------------------------------------------------------------------
    // Локальное улучшение: отщепление нулевых подмножеств
    // ------------------------------------------------------------------

    /// <summary>
    /// Повторно ищет в группах нулевые подмножества размера 2…4 и отщепляет их
    /// отдельными группами. Каждое отщепление уменьшает число переводов на 1.
    /// </summary>
    internal static void ImproveBySplitting(List<List<int>> groups, long[] balances)
    {
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int gi = 0; gi < groups.Count; gi++)
            {
                var g = groups[gi];
                if (g.Count < 3) continue;

                int maxSize = Math.Min(4, g.Count - 1);
                var subset = FindZeroSumSubset(g, balances, maxSize);
                if (subset is null) continue;

                var rest = g.Where(i => !subset.Contains(i)).ToList();
                groups.RemoveAt(gi);
                groups.Add(subset);
                groups.Add(rest);
                changed = true;
                break;
            }
        }
    }

    /// <summary>
    /// Ищет нулевое подмножество размера 2..maxSize внутри группы.
    /// Сложность O(k²) (парные суммы + хеш-таблицы).
    /// </summary>
    internal static List<int>? FindZeroSumSubset(List<int> group, long[] balances, int maxSize)
    {
        var byValue = new Dictionary<long, List<int>>();
        foreach (int i in group)
        {
            if (!byValue.TryGetValue(balances[i], out var list))
            {
                byValue[balances[i]] = list = new List<int>();
            }

            list.Add(i);
        }

        // Размер 2: +x и −x.
        if (maxSize >= 2)
        {
            foreach (int i in group)
            {
                if (balances[i] > 0 && byValue.TryGetValue(-balances[i], out var list))
                {
                    int j = list[0];
                    if (j != i)
                    {
                        return new List<int> { i, j };
                    }
                }
            }
        }

        // Размер 3: пара + один.
        if (maxSize >= 3)
        {
            for (int a = 0; a < group.Count; a++)
            {
                for (int b = a + 1; b < group.Count; b++)
                {
                    long s2 = balances[group[a]] + balances[group[b]];
                    if (byValue.TryGetValue(-s2, out var list))
                    {
                        foreach (int c in list)
                        {
                            if (c != group[a] && c != group[b])
                            {
                                return new List<int> { group[a], group[b], c };
                            }
                        }
                    }
                }
            }
        }

        // Размер 4: две пары с суммой-комплементом.
        if (maxSize >= 4)
        {
            var pairs = new List<(int I, int J)>();
            var pairSums = new Dictionary<long, List<int>>();
            for (int a = 0; a < group.Count; a++)
            {
                for (int b = a + 1; b < group.Count; b++)
                {
                    long s = balances[group[a]] + balances[group[b]];
                    int pi = pairs.Count;
                    pairs.Add((group[a], group[b]));
                    if (!pairSums.TryGetValue(s, out var list))
                    {
                        pairSums[s] = list = new List<int>();
                    }

                    list.Add(pi);
                }
            }

            for (int a = 0; a < group.Count; a++)
            {
                for (int b = a + 1; b < group.Count; b++)
                {
                    long target = -(balances[group[a]] + balances[group[b]]);
                    if (!pairSums.TryGetValue(target, out var list)) continue;
                    foreach (int pi in list)
                    {
                        var (p, q) = pairs[pi];
                        if (p == group[a] || p == group[b] || q == group[a] || q == group[b]) continue;
                        return new List<int> { group[a], group[b], p, q };
                    }
                }
            }
        }

        return null;
    }

    // ------------------------------------------------------------------
    // Точный поиск (branch-and-bound)
    // ------------------------------------------------------------------

    /// <summary>
    /// Порядок обработки участников: сначала самые крупные по модулю —
    /// такие быстрее «закрывают» группы и сильнее сужают дерево.
    /// </summary>
    private static int[] OrderForSearch(long[] values)
    {
        var idx = values.Select((v, i) => (v: v, i: i)).ToArray();
        Array.Sort(idx, (x, y) =>
        {
            int c = Math.Abs(y.v).CompareTo(Math.Abs(x.v));
            return c != 0 ? c : x.i.CompareTo(y.i);
        });
        return idx.Select(t => t.i).ToArray();
    }

    private sealed class ExactSearch
    {
        private readonly long[] _v;            // значения в порядке обработки
        private readonly long[] _suffixGcd;    // НОД хвоста (для обрезки достижимости)
        private readonly long[] _suffixAbs;    // сумма модулей хвоста
        private readonly TimeSpan _budget;
        private readonly long _nodeBudget;
        private readonly int _upperGroups;     // независимый максимум числа групп
        private readonly Stopwatch _sw;
        private readonly int _n;
        private readonly List<long> _open;     // открытые группы (их текущие суммы)
        private readonly long[] _assignment;   // slot участника: -1 — новая группа, k — slot k
        private readonly long[] _bestAssignment;

        public long NodesVisited { get; private set; }
        public bool Completed { get; private set; }
        public bool FoundBetter { get; private set; }

        private bool _aborted; // исчерпан бюджет (время или узлы)

        public ExactSearch(long[] values, int[] order, TimeSpan budget, long nodeBudget, int upperGroups)
        {
            _v = order.Select(i => values[i]).ToArray();
            _n = _v.Length;
            _budget = budget;
            _nodeBudget = nodeBudget;
            _upperGroups = upperGroups;

            _suffixGcd = new long[_n + 1];
            _suffixAbs = new long[_n + 1];
            for (int i = _n - 1; i >= 0; i--)
            {
                _suffixGcd[i] = Gcd(_suffixGcd[i + 1], _v[i]);
                _suffixAbs[i] = _suffixAbs[i + 1] + Math.Abs(_v[i]);
            }

            _sw = Stopwatch.StartNew();
            _assignment = new long[_n];
            _bestAssignment = new long[_n];
            _open = new List<long>();
        }

        public int Search(int initialBest)
        {
            int best = initialBest;
            Dfs(0, 0, ref best);
            // Полный обход дерева (или корректные обрезки) — без прерывания
            // бюджетом — означает доказанность результата.
            Completed = !_aborted;
            return best;
        }

        private void Dfs(int idx, int closed, ref int best)
        {
            if (NodesVisited >= _nodeBudget || _sw.Elapsed >= _budget)
            {
                _aborted = true;
                return; // исчерпан лимит: Completed остаётся false
            }

            if (best >= _upperGroups)
            {
                return; // достигнут независимый максимум — лучше некуда
            }

            NodesVisited++;

            int remaining = _n - idx;

            // Верхняя оценка числа групп: закрытые + открытые + новые (по 2 участника).
            int upper = closed + _open.Count + remaining / 2;
            if (upper <= best)
            {
                return;
            }

            if (idx == _n)
            {
                int total = closed;
                foreach (long s in _open)
                {
                    if (s != 0) return; // открытая группа не закрылась — путь недействителен
                    total++;
                }

                if (total > best)
                {
                    best = total;
                    FoundBetter = true;
                    Array.Copy(_assignment, _bestAssignment, _n);
                }

                return;
            }

            // Обрезка достижимости: каждую открытую группу с суммой s нужно
            // закрыть подмножеством остатка, значит −s — сумма подмножества:
            // НОД(остаток) | s и |s| ≤ Σ|остаток|.
            long gAll = _suffixGcd[idx];
            for (int k = 0; k < _open.Count; k++)
            {
                long s = _open[k];
                if (s == 0) continue;
                if (gAll == 0 || s % gAll != 0 || Math.Abs(s) > _suffixAbs[idx])
                {
                    return;
                }
            }

            long value = _v[idx];

            // Варианты: добавить в одну из открытых групп (дедупликация равных сумм —
            // симметричные состояния) или открыть новую группу.
            // Снапшот слотов: список восстанавливается после каждого варианта,
            // чтобы «соседние» ветви видели исходное состояние.
            var snapshot = _open.ToArray();
            var triedSums = new HashSet<long>();
            for (int k = 0; k < snapshot.Length; k++)
            {
                if (!triedSums.Add(snapshot[k]))
                {
                    continue;
                }

                _assignment[idx] = k;
                long newSum = snapshot[k] + value;
                if (newSum == 0)
                {
                    // Группа закрылась: фиксируем (без потери оптимальности —
                    // любое продолжение этой группы раскладывается на нулевые подгруппы).
                    _open.RemoveAt(k);
                    Dfs(idx + 1, closed + 1, ref best);
                    _open.Insert(k, snapshot[k]);
                }
                else
                {
                    _open[k] = newSum;
                    Dfs(idx + 1, closed, ref best);
                    _open[k] = snapshot[k];
                }
            }

            _assignment[idx] = -1;
            _open.Add(value);
            Dfs(idx + 1, closed, ref best);
            _open.RemoveAt(_open.Count - 1);
        }

        /// <summary>
        /// Повторяет ходы лучшего найденного решения и возвращает его
        /// разбиение в исходных индексах (через <paramref name="nz"/>).
        /// </summary>
        public List<List<int>>? ReconstructBestGroups(List<int> nz)
        {
            if (!FoundBetter)
            {
                return null;
            }

            var open = new List<(long Sum, List<int> Positions)>();
            var closedGroups = new List<List<int>>();
            for (int idx = 0; idx < _n; idx++)
            {
                long value = _v[idx];
                long slot = _bestAssignment[idx];
                if (slot < 0)
                {
                    open.Add((value, new List<int> { idx }));
                    continue;
                }

                int k = (int)slot;
                if (k >= open.Count)
                {
                    return null; // несогласованное состояние
                }

                var (sum, positions) = open[k];
                positions.Add(idx);
                long newSum = sum + value;
                if (newSum == 0)
                {
                    closedGroups.Add(positions);
                    open.RemoveAt(k);
                }
                else
                {
                    open[k] = (newSum, positions);
                }
            }

            foreach (var (sum, positions) in open)
            {
                if (sum != 0)
                {
                    return null;
                }

                closedGroups.Add(positions);
            }

            // Позиции — индексы в упорядоченном массиве; переводим в индексы nz.
            return closedGroups.Select(g => g.Select(p => nz[p]).ToList()).ToList();
        }
    }

    // ------------------------------------------------------------------
    // Построение конкретных переводов из групп
    // ------------------------------------------------------------------

    /// <summary>
    /// Для каждой нулевой группы — «прямое» урегулирование должник↔кредитор:
    /// переводы идут только от должников к кредиторам, каждый перевод
    /// полностью закрывает хотя бы одного из пары. Ровно k − 1 перевод на
    /// группу, все суммы positive, самопереводов нет, одна упорядоченная
    /// пара — не более одного перевода.
    ///
    /// Корректность: в нулевой группе суммы долгов равны суммам кредитов;
    /// последовательное уравнивание «самый большой должник ↔ самый большой
    /// кредитор» закрывает группу без остатка. Каждый участник группы либо
    /// только отправляет (должник), либо только получает (кредитор) —
    /// «реле»-переводов вида A→B, B→C не возникает: при равном числе
    /// переводов прямое распределение предпочтительнее цепочного.
    ///
    /// Детерминизм: списки должников/кредиторов сортируются по убыванию
    /// модуля баланса, равные — по порядку индексов; порядок групп фиксирован
    /// вызывающим кодом.
    /// </summary>
    internal static List<RawTransfer> BuildSettlement(List<List<int>> groups, long[] balances)
    {
        var result = new List<RawTransfer>();
        foreach (var g in groups)
        {
            if (g.Count < 2)
            {
                continue; // одиночный участник — переводов не требует
            }

            var debtors = g.Where(i => balances[i] < 0)
                .OrderByDescending(i => -balances[i])
                .ThenBy(i => i)
                .ToList();

            var creditors = g.Where(i => balances[i] > 0)
                .OrderByDescending(i => balances[i])
                .ThenBy(i => i)
                .ToList();

            // Остатки: работаем на копии исходного массива (глобальные индексы),
            // сам массив балансов не мутируем.
            long[] remaining = (long[])balances.Clone();

            int d = 0, c = 0;
            while (d < debtors.Count && c < creditors.Count)
            {
                int from = debtors[d];
                int to = creditors[c];

                long amount = Math.Min(-remaining[from], remaining[to]);
                result.Add(RawTransfer.Create(from, to, amount));

                remaining[from] += amount; // долг погашается (отрицательный → 0)
                remaining[to] -= amount;   // кредит погашается (положительный → 0)

                if (remaining[from] == 0)
                {
                    d++;
                }

                if (remaining[to] == 0)
                {
                    c++;
                }
            }
        }

        return result;
    }

    private static long Gcd(long a, long b)
    {
        a = Math.Abs(a);
        b = Math.Abs(b);
        while (b != 0)
        {
            long t = a % b;
            a = b;
            b = t;
        }

        return a;
    }
}
