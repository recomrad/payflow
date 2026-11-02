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

    /// <summary>
    /// Расчёт для сохранённых участников мероприятия ИЛИ для явного списка
    /// из запроса (локальный режим: список НЕ сохраняется в базе).
    /// </summary>
    public SplitResponse Compute(Guid eventId, SplitRequest request)
    {
        var mode = ParseMode(request.RoundingMode);
        var budget = BudgetOf(request.ExactBudgetMs);

        if (request.Participants is not null)
        {
            return ComputeExplicit(request.Participants, mode, budget);
        }

        var stored = _participants.List(eventId).ToList();
        var inputs = stored
            .Select(p => new ParticipantInput(p.Id, p.Name, p.PaidAmount, p.NoShare))
            .ToList();

        var meta = stored.ToDictionary(p => p.Id, p => (Name: p.Name, NoShare: p.NoShare));
        return ComputeCore(inputs, mode, budget, meta);
    }

    /// <summary>
    /// Расчёт по явным участникам из запроса: валидация как при создании,
    /// идентификаторы назначаются на лету, в базу ничего не пишется.
    /// </summary>
    private static SplitResponse ComputeExplicit(
        List<SnapshotParticipant> list,
        RoundingMode mode,
        TimeSpan? budget)
    {
        if (list.Count > ParticipantInput.MaxParticipants)
        {
            throw new ValidationException(
                $"Слишком много участников: максимум {ParticipantInput.MaxParticipants}.");
        }

        var inputs = new List<ParticipantInput>(list.Count);
        var meta = new Dictionary<Guid, (string Name, bool NoShare)>(list.Count);

        foreach (var p in list)
        {
            var name = (p.Name ?? string.Empty).Trim();
            if (!ParticipantInput.TryValidateName(name, out var nameError))
            {
                throw new ValidationException(nameError);
            }

            long amount = p.PaidAmount ?? 0;
            if (!ParticipantInput.TryValidateAmount(amount, out var amountError))
            {
                throw new ValidationException(amountError);
            }

            var id = Guid.NewGuid();
            inputs.Add(new ParticipantInput(id, name, amount, p.NoShare));
            meta[id] = (name, p.NoShare);
        }

        return ComputeCore(inputs, mode, budget, meta);
    }

    private static SplitResponse ComputeCore(
        List<ParticipantInput> inputs,
        RoundingMode mode,
        TimeSpan? budget,
        IReadOnlyDictionary<Guid, (string Name, bool NoShare)> meta)
    {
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

        var per = new List<ParticipantSplitDto>(calc.Participants.Count);
        foreach (var info in calc.Participants)
        {
            if (!meta.TryGetValue(info.ParticipantId, out var p))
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
            if (!meta.TryGetValue(t.FromParticipantId, out var from) ||
                !meta.TryGetValue(t.ToParticipantId, out var to))
            {
                continue;
            }

            transfers.Add(new TransferDto(
                t.FromParticipantId, from.Name,
                t.ToParticipantId, to.Name,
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
