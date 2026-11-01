namespace Payflow.Core;

/// <summary>
/// Округление точных сумм транзакций для ОТОБРАЖЕНИЯ.
/// Балансы, исходные данные и точные суммы округлением не изменяются.
/// </summary>
public static class DisplayRounding
{
    /// <summary>
    /// Округляет положительную точную сумму (num/den рублей) по выбранному режиму.
    /// Гарантирует результат ≥ 1 рубля: округлённая сумма не становится
    /// нулевой или отрицательной.
    /// Для режима <see cref="RoundingMode.NoRounding"/> возвращает целую часть;
    /// точное значение суммы — в <see cref="ExactAmount"/>.
    /// </summary>
    public static long Round(long num, long den, RoundingMode mode)
    {
        if (num <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(num), "Округляется только положительная сумма.");
        }

        if (den <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(den));
        }

        return mode switch
        {
            RoundingMode.NoRounding => num / den,
            RoundingMode.UpTo1Rouble => CeilDiv(num, den),
            // «До ближайшего целого рубля»: округление с половинкой вверх;
            // если получилось 0 (сумма < 0,5 ₽) — поднимаем до 1 ₽.
            RoundingMode.Nearest1Rouble => Math.Max(1, (2 * num + den) / (2 * den)),
            RoundingMode.UpTo10Roubles => CeilDiv(num, den * 10) * 10,
            RoundingMode.UpTo100Roubles => CeilDiv(num, den * 100) * 100,
            _ => throw new ArgumentOutOfRangeException(nameof(mode)),
        };
    }

    /// <summary>Целочисленное деление с округлением вверх (a, b > 0).</summary>
    private static long CeilDiv(long a, long b) => (a + b - 1) / b;
}
