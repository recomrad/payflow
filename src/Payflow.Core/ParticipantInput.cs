namespace Payflow.Core;

/// <summary>
/// Участник мероприятия на момент расчёта.
/// Имя используется ТОЛЬКО для отображения; ключевым является <see cref="Id"/>.
/// </summary>
/// <param name="Id">Уникальный идентификатор участника (не зависит от имени).</param>
/// <param name="Name">Отображаемое имя. Повторы разрешены.</param>
/// <param name="PaidAmount">Внесённая сумма в целых рублях, 0..MaxPaidAmount.</param>
/// <param name="NoShare">Флаг «Не скидывается»: участник не несёт долю расходов, но получает компенсацию своих взносов.</param>
public sealed record ParticipantInput(Guid Id, string Name, long PaidAmount, bool NoShare)
{
    /// <summary>Максимальное количество участников одного мероприятия (включительно).</summary>
    public const int MaxParticipants = 100;

    /// <summary>Максимально допустимый взнос одного участника (рублей).</summary>
    public const long MaxPaidAmount = 999_999_999;

    /// <summary>Максимальная длина имени.</summary>
    public const int MaxNameLength = 100;

    /// <summary>
    /// Проверка имени и суммы. Возвращает false и текстовую причину (на русском) при ошибке.
    /// </summary>
    public static bool TryValidateName(string? name, out string error)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            error = "Введите имя участника.";
            return false;
        }

        if (trimmed.Length > MaxNameLength)
        {
            error = $"Имя слишком длинное: не более {MaxNameLength} символов.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    /// <summary>Проверка суммы в целых рублях.</summary>
    public static bool TryValidateAmount(long amount, out string error)
    {
        if (amount < 0)
        {
            error = "Сумма не может быть отрицательной.";
            return false;
        }

        if (amount > MaxPaidAmount)
        {
            error = $"Сумма не может превышать {MaxPaidAmount:N0} руб.";
            return false;
        }

        error = string.Empty;
        return true;
    }
}
