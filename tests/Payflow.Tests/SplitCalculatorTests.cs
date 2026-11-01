using Payflow.Core;

namespace Payflow.Tests;

/// <summary>Сценарии расчёта долей и балансов (SplitCalculator).</summary>
public class SplitCalculatorTests
{
    private static ParticipantInput P(string name, long paid, bool noShare = false) =>
        new(Guid.NewGuid(), name, paid, noShare);

    [Fact]
    public void EmptyParticipants_ReturnsNoParticipantsState()
    {
        var result = SplitCalculator.Compute(Array.Empty<ParticipantInput>());

        Assert.False(result.SplitPossible);
        Assert.Empty(result.Transactions);
        Assert.NotNull(result.Error);
        Assert.Contains("нет", result.Error);
    }

    [Fact]
    public void SingleParticipant_NoTransfers()
    {
        var a = P("Аня", 1000);
        var result = SplitCalculator.Compute(new[] { a });

        Assert.True(result.SplitPossible);
        Assert.Empty(result.Transactions);
        var info = result.Participants.Single();
        Assert.Equal(0m, info.Balance.ToDecimal());
        Assert.Equal(1000m, info.FairShare.ToDecimal());
    }

    [Fact]
    public void TwoParticipantsEqualPayments_NoTransfers()
    {
        var a = P("Аня", 500);
        var b = P("Боря", 500);
        var result = SplitCalculator.Compute(new[] { a, b });

        Assert.True(result.SplitPossible);
        Assert.Empty(result.Transactions);
    }

    [Fact]
    public void TwoParticipantsUnequal_SingleTransfer_LargerOwes()
    {
        var a = P("Аня", 0);
        var b = P("Боря", 100);
        var result = SplitCalculator.Compute(new[] { a, b });

        var t = Assert.Single(result.Transactions);
        // Аня (0 ₽) — должник, Боря (100 ₽) — кредитор.
        Assert.Equal(a.Id, t.FromParticipantId);
        Assert.Equal(b.Id, t.ToParticipantId);
        Assert.Equal(50m, t.Amount.ToDecimal());
    }

    [Fact]
    public void DuplicateNames_AreIndependentById()
    {
        var a = P("Иван", 0);
        var b = P("Иван", 100);
        var c = P("Иван", 100);
        var result = SplitCalculator.Compute(new[] { a, b, c });

        // Трое «Иванов»: бюджет 200, доля 200/3.
        // «Иван» a должен получить 200/3, b и c — по 100/3.
        var infoA = result.Participants.Single(x => x.ParticipantId == a.Id);
        var infoB = result.Participants.Single(x => x.ParticipantId == b.Id);
        // Аня вложила 0 и несёт долю 200/3 — она должник.
        Assert.Equal(-200m / 3, infoA.Balance.ToDecimal());
        // Боря внёс 100, его доля 200/3 — он кредитор.
        Assert.Equal(100m / 3, infoB.Balance.ToDecimal());

        // Все переводы только между разными идентификаторами.
        foreach (var t in result.Transactions)
        {
            Assert.NotEqual(t.FromParticipantId, t.ToParticipantId);
        }

        // Корректность сходимости балансов по ID, а не по имени.
        var net = new Dictionary<Guid, decimal>();
        foreach (var t in result.Transactions)
        {
            net[t.FromParticipantId] = net.GetValueOrDefault(t.FromParticipantId) - t.Amount.ToDecimal();
            net[t.ToParticipantId] = net.GetValueOrDefault(t.ToParticipantId) + t.Amount.ToDecimal();
        }

        foreach (var p in new[] { a, b, c })
        {
            decimal expected = p.PaidAmount - 200m / 3;
            Assert.Equal(expected, net.GetValueOrDefault(p.Id), 6);
        }
    }

    [Fact]
    public void NoShareParticipant_NeverDebtor_OnlyReceives()
    {
        // Аня скидывается и внесла 0; Боря не скидывается, но внёс 100.
        // Бюджет 100, доля Ани 100. Боря должен вернуть 100 Ане.
        var a = P("Аня", 0);
        var b = P("Боря", 100, noShare: true);
        var result = SplitCalculator.Compute(new[] { a, b });

        var infoB = result.Participants.Single(x => x.ParticipantId == b.Id);
        Assert.True(infoB.Balance.ToDecimal() > 0); // только кредитор
        Assert.Equal(0m, infoB.FairShare.ToDecimal()); // долю не несёт

        Assert.Single(result.Transactions);
        Assert.Equal(a.Id, result.Transactions[0].FromParticipantId);
        Assert.Equal(100m, result.Transactions[0].Amount.ToDecimal());
    }

    [Fact]
    public void AllParticipantsNoShare_SplitImpossible()
    {
        var a = P("Аня", 100, noShare: true);
        var b = P("Боря", 200, noShare: true);
        var result = SplitCalculator.Compute(new[] { a, b });

        Assert.False(result.SplitPossible);
        Assert.Empty(result.Transactions);
        Assert.Contains("Нельзя рассчитать", result.Error);
    }

    [Fact]
    public void NoShareZeroPayment_DoesNotBreakSplit()
    {
        // Вера не скидывается и ничего не внесла — её не должно быть в расчёте
        // и она не должна влиять на доли остальных.
        var a = P("Аня", 100);
        var b = P("Боря", 100);
        var v = P("Вера", 0, noShare: true);
        var result = SplitCalculator.Compute(new[] { a, b, v });

        Assert.True(result.SplitPossible);
        Assert.Empty(result.Transactions);
        var infoV = result.Participants.Single(x => x.ParticipantId == v.Id);
        Assert.Equal(0m, infoV.Balance.ToDecimal());
    }

    [Fact]
    public void ThreeParticipantsUnequal_CorrectBalances()
    {
        var a = P("Аня", 0);
        var b = P("Боря", 10);
        var c = P("Вера", 50);
        var result = SplitCalculator.Compute(new[] { a, b, c });

        // Бюджет 60, доля 20.
        // Аня: -20, Боря: -10, Вера: +30.
        var infoA = result.Participants.Single(x => x.ParticipantId == a.Id);
        var infoB = result.Participants.Single(x => x.ParticipantId == b.Id);
        var infoC = result.Participants.Single(x => x.ParticipantId == c.Id);
        Assert.Equal(-20m, infoA.Balance.ToDecimal());
        Assert.Equal(-10m, infoB.Balance.ToDecimal());
        Assert.Equal(30m, infoC.Balance.ToDecimal());

        // Оптимально 2 перевода (Вера → Аня 20, Вера → Боря 10).
        Assert.Equal(2, result.Transactions.Count);
        Assert.Equal(2, result.Minimization.LowerBoundTransfers);
        Assert.Equal(OptimalityStatus.ProvenOptimal, result.Minimization.Optimality);
    }

    [Fact]
    public void ZeroPayments_NoTransfers()
    {
        var a = P("Аня", 0);
        var b = P("Боря", 0);
        var result = SplitCalculator.Compute(new[] { a, b });

        Assert.True(result.SplitPossible);
        Assert.Empty(result.Transactions);
    }

    [Theory]
    [InlineData(-1)]
    public void NegativePayment_Rejected(long amount)
    {
        var p = new ParticipantInput(Guid.NewGuid(), "Аня", amount, false);
        Assert.Throws<ArgumentException>(() => SplitCalculator.Compute(new[] { p }));
    }

    [Fact]
    public void MoreThan100Participants_Rejected()
    {
        var list = new List<ParticipantInput>();
        for (int i = 0; i < 101; i++)
        {
            list.Add(new ParticipantInput(Guid.NewGuid(), $"П{i}", 10, false));
        }

        Assert.Throws<ArgumentException>(() => SplitCalculator.Compute(list));
    }
}
