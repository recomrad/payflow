using System.Globalization;

namespace Payflow.Core;

/// <summary>
/// Точная денежная сумма в рублях, представленная правильной дробью
/// <c>Нумератор / Знаменатель</c>. Используется, когда справедливая доля
/// не делится нацело (например, 100 ₽ / 3 участника).
/// </summary>
public readonly record struct ExactAmount(long Numerator, long Denominator)
{
    /// <summary>Создаёт сумму с проверкой знаменателя.</summary>
    public static ExactAmount Create(long numerator, long denominator)
    {
        if (denominator <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(denominator));
        }

        return new ExactAmount(numerator, denominator);
    }

    /// <summary>Целое число рублей.</summary>
    public static ExactAmount Whole(long rubles) => new(rubles, 1);

    /// <summary>Значение в рублях (десятичное, для отображения/отладки).</summary>
    public decimal ToDecimal() => (decimal)Numerator / Denominator;

    /// <summary>Строковое представление: целые без хвоста, дробные — до 4 знаков.</summary>
    public string ToDisplayString()
    {
        if (Denominator == 1)
        {
            return Numerator.ToString(CultureInfo.InvariantCulture);
        }

        decimal d = ToDecimal();
        return d.ToString("0.####", CultureInfo.InvariantCulture).Replace('.', ',');
    }
}
