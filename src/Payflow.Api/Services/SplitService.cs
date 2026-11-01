using Microsoft.EntityFrameworkCore;
using Payflow.Api.Data;
using Payflow.Api.Models;
using Payflow.Core;

namespace Payflow.Api.Services;

/// <summary>
/// Расчёт распределения: строит вход из участников мероприятия и вызывает
/// бизнес-ядро (Payflow.Core), затем округляет суммы для отображения.
/// Бизнес-правила — в ядре, здесь только маппинг и DTO.
/// </summary>
public sealed class SplitService
{
    private readonly PayflowDbContext _db;
    private readonly ParticipantService _participants;

    public SplitService(PayflowDbContext db, ParticipantService participants)
    {
        _db = db;
        _participants = participants;
    }

    public SplitResponse Compute(Guid eventId, SplitRequest request)
    {
        var mode = ParseMode(request.RoundingMode);
        var budget = BudgetOf(request.ExactBudgetMs);

        var stored = _participants.List(eventId).ToList();
        var inputs = stored
            .Select(p => new ParticipantInput(p.Id, p.Name, p.PaidAmount, p.NoShare))
            .ToList();

        SplitCalculation calc;
        try
        {
            calc = SplitCalculator.Compute(inputs, mode, budget);
        }
        catch (ArgumentException ex)
        {
            throw new ValidationException(ex.Message);
        }
        catch (OverflowException ex)
        {
            throw new ValidationException(ex.Message);
        }

        var byId = stored.ToDictionary(p => p.Id);

        var per = new List<ParticipantSplitDto>(calc.Participants.Count);
        foreach (var info in calc.Participants)
        {
            if (!byId.TryGetValue(info.ParticipantId, out var p))
            {
                continue; // внешний идентификатор из ядра; в API такой ситуации нет
            }

            per.Add(new ParticipantSplitDto(
                info.ParticipantId,
                p.Name,
                info.PaidAmount,
                p.NoShare,
                RoundOrZero(info.FairShare, mode),
                RoundOrZero(info.Balance, mode)));
        }

        var transfers = new List<TransferDto>(calc.Transactions.Count);
        foreach (var t in calc.Transactions)
        {
            if (!byId.TryGetValue(t.FromParticipantId, out var from) ||
                !byId.TryGetValue(t.ToParticipantId, out var to))
            {
                continue;
            }

            transfers.Add(new TransferDto(
                from.Id, from.Name,
                to.Id, to.Name,
                SplitCalculation.RoundedAmount(t, mode)));
        }

        return new SplitResponse
        {
            SplitPossible = calc.SplitPossible,
            Error = calc.Error,
            TotalPaid = calc.TotalPaid,
            ShareableCount = calc.ShareableCount,
            RoundingMode = mode,
            Participants = per,
            Transfers = transfers,
            Optimality = calc.Minimization.Optimality switch
            {
                OptimalityStatus.Heuristic => Optimality.Heuristic,
                _ => Optimality.Proven, // NoTransfersNeeded и ProvenOptimal — доказаны
            },
            LowerBoundTransfers = calc.Minimization.LowerBoundTransfers,
            ElapsedMs = (long)calc.Minimization.ElapsedMs,
            NodesVisited = calc.Minimization.NodesVisited,
        };
    }

    /// <summary>
    /// Округление суммы для отображения. Ноль остаётся нулём; отрицательный
    /// баланс (должен вернуть) округляется по модулю — знак сохраняется:
    /// <see cref="DisplayRounding.Round"/> принимает только положительные суммы.
    /// </summary>
    internal static long RoundOrZero(ExactAmount amount, RoundingMode mode)
    {
        long num = amount.Numerator;
        if (num == 0)
        {
            return 0;
        }

        long magnitude = num < 0 ? -num : num;
        long rounded = DisplayRounding.Round(magnitude, amount.Denominator, mode);
        return num < 0 ? -rounded : rounded;
    }

    internal static RoundingMode ParseMode(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return RoundingModeInfo.Default;
        }

        if (RoundingModeInfo.TryParseWire(name, out var mode))
        {
            return mode;
        }

        var allowed = string.Join(", ", RoundingModeInfo.All.Select(RoundingModeInfo.ToWire));
        throw new ValidationException($"Неизвестный режим округления «{name}». Допустимые: {allowed}.");
    }

    private static TimeSpan? BudgetOf(int? exactBudgetMs)
    {
        if (exactBudgetMs is null)
        {
            return null; // SplitCalculator применит DefaultBudget
        }

        if (exactBudgetMs is < 1 or > 60_000)
        {
            throw new ValidationException("Бюджет точного поиска должен быть от 1 до 60000 мс.");
        }

        return TimeSpan.FromMilliseconds(exactBudgetMs.Value);
    }
}
