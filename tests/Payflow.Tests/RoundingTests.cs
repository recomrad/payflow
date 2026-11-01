using Payflow.Core;

namespace Payflow.Tests;

/// <summary>Режимы округления сумм транзакций для отображения.</summary>
public class RoundingTests
{
    [Theory]
    [InlineData(1, 1, RoundingMode.UpTo1Rouble, 1)]
    [InlineData(1, 3, RoundingMode.UpTo1Rouble, 1)]   // 0,333 → вверх до 1
    [InlineData(2, 3, RoundingMode.UpTo1Rouble, 1)]   // 0,666 → 1
    [InlineData(3, 1, RoundingMode.UpTo1Rouble, 3)]
    [InlineData(7, 1, RoundingMode.UpTo1Rouble, 7)]
    [InlineData(1, 1, RoundingMode.Nearest1Rouble, 1)]
    [InlineData(1, 4, RoundingMode.Nearest1Rouble, 1)] // 0,25 → 0, но минимум 1
    [InlineData(1, 2, RoundingMode.Nearest1Rouble, 1)] // 0,5 → 1 (half up)
    [InlineData(1, 3, RoundingMode.Nearest1Rouble, 1)] // 0,333 → 0 → минимум 1
    [InlineData(2, 3, RoundingMode.Nearest1Rouble, 1)] // 0,666 → 1
    [InlineData(19, 10, RoundingMode.Nearest1Rouble, 2)] // 1,9 → 2
    [InlineData(1, 1, RoundingMode.UpTo10Roubles, 10)]
    [InlineData(1, 2, RoundingMode.UpTo10Roubles, 10)]
    [InlineData(11, 1, RoundingMode.UpTo10Roubles, 20)]
    [InlineData(20, 1, RoundingMode.UpTo10Roubles, 20)]
    [InlineData(1, 1, RoundingMode.UpTo100Roubles, 100)]
    [InlineData(99, 1, RoundingMode.UpTo100Roubles, 100)]
    [InlineData(101, 1, RoundingMode.UpTo100Roubles, 200)]
    public void Round_ProducesExpectedValue(long num, long den, RoundingMode mode, long expected)
    {
        Assert.Equal(expected, DisplayRounding.Round(num, den, mode));
    }

    [Theory]
    [InlineData(RoundingMode.UpTo1Rouble)]
    [InlineData(RoundingMode.Nearest1Rouble)]
    [InlineData(RoundingMode.UpTo10Roubles)]
    [InlineData(RoundingMode.UpTo100Roubles)]
    public void Round_RoundingModes_NeverZeroOrNegative_ForPositiveAmount(RoundingMode mode)
    {
        long[] nums = { 1, 5, 17, 999_999_999 };
        long[] dens = { 1, 3, 7, 100 };
        foreach (long n in nums)
        {
            foreach (long d in dens)
            {
                Assert.True(DisplayRounding.Round(n, d, mode) >= 1, $"mode={mode} {n}/{d}");
            }
        }
    }

    [Fact]
    public void Round_NoRounding_KeepsExactFraction()
    {
        // В режиме без округления целая часть может быть 0 — точное значение
        // суммы (1/3 ₽) остаётся положительным и показывается дробью.
        Assert.Equal(0, DisplayRounding.Round(1, 3, RoundingMode.NoRounding));
        Assert.Equal(3, DisplayRounding.Round(3, 1, RoundingMode.NoRounding));
    }

    [Fact]
    public void Round_UpModes_NeverBelowOriginal()
    {
        // «Вверх»-режимы дают переплату, но никогда не снижают сумму.
        for (long num = 1; num <= 500; num++)
        {
            for (long den = 1; den <= 10; den++)
            {
                decimal original = (decimal)num / den;
                Assert.True(DisplayRounding.Round(num, den, RoundingMode.UpTo1Rouble) >= original);
                Assert.True(DisplayRounding.Round(num, den, RoundingMode.UpTo10Roubles) >= original);
                Assert.True(DisplayRounding.Round(num, den, RoundingMode.UpTo100Roubles) >= original);
            }
        }
    }

    [Fact]
    public void Round_UpTo10_MultipleOfTen_UpTo100_MultipleOfHundred()
    {
        for (long num = 1; num <= 1000; num++)
        {
            long r10 = DisplayRounding.Round(num, 1, RoundingMode.UpTo10Roubles);
            Assert.Equal(0, r10 % 10);

            long r100 = DisplayRounding.Round(num, 1, RoundingMode.UpTo100Roubles);
            Assert.Equal(0, r100 % 100);
        }
    }

    [Fact]
    public void RoundingModeInfo_WireNames_Roundtrip()
    {
        foreach (var mode in RoundingModeInfo.All)
        {
            string wire = RoundingModeInfo.ToWire(mode);
            Assert.True(RoundingModeInfo.TryParseWire(wire, out var parsed));
            Assert.Equal(mode, parsed);
            // Нечувствительность к регистру.
            Assert.True(RoundingModeInfo.TryParseWire(wire.ToUpperInvariant(), out var parsed2));
            Assert.Equal(mode, parsed2);
        }

        Assert.False(RoundingModeInfo.TryParseWire("bogus", out _));
        Assert.False(RoundingModeInfo.TryParseWire(null, out _));
        Assert.False(RoundingModeInfo.TryParseWire(string.Empty, out _));
    }

    [Fact]
    public void RoundingModeInfo_Default_IsUpTo1()
    {
        Assert.Equal(RoundingMode.UpTo1Rouble, RoundingModeInfo.Default);
    }
}
