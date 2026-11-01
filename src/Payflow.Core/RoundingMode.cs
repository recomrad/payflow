namespace Payflow.Core;

/// <summary>Режим округления сумм транзакций для отображения. Не влияет на балансы и исходные данные.</summary>
public enum RoundingMode
{
    /// <summary>Без округления: сумма показывается точно (десятичная дробь).</summary>
    NoRounding = 0,

    /// <summary>Округление вверх до целого рубля. Режим по умолчанию.</summary>
    UpTo1Rouble = 1,

    /// <summary>Округление до ближайшего целого рубля.</summary>
    Nearest1Rouble = 2,

    /// <summary>Округление вверх до ближайших 10 рублей.</summary>
    UpTo10Roubles = 3,

    /// <summary>Округление вверх до ближайших 100 рублей.</summary>
    UpTo100Roubles = 4,
}

/// <summary>Правила отображения режима округления (привязки API и хранилища).</summary>
public static class RoundingModeInfo
{
    /// <summary>Режим по умолчанию: округление вверх до целого рубля.</summary>
    public const RoundingMode Default = RoundingMode.UpTo1Rouble;

    /// <summary>Имя режима для API и БД (стабильная строка, не переводится).</summary>
    public static string ToWire(RoundingMode mode) => mode switch
    {
        RoundingMode.NoRounding => "noRounding",
        RoundingMode.UpTo1Rouble => "up1",
        RoundingMode.Nearest1Rouble => "nearest1",
        RoundingMode.UpTo10Roubles => "up10",
        RoundingMode.UpTo100Roubles => "up100",
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };

    /// <summary>Разбор имени режима из API. Нечувствителен к регистру и пробелам.</summary>
    public static bool TryParseWire(string? value, out RoundingMode mode)
    {
        switch ((value ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "norounding": mode = RoundingMode.NoRounding; return true;
            case "up1": mode = RoundingMode.UpTo1Rouble; return true;
            case "nearest1": mode = RoundingMode.Nearest1Rouble; return true;
            case "up10": mode = RoundingMode.UpTo10Roubles; return true;
            case "up100": mode = RoundingMode.UpTo100Roubles; return true;
            default: mode = default; return false;
        }
    }

    /// <summary>Все допустимые режимы в фиксированном порядке (для интерфейса).</summary>
    public static IReadOnlyList<RoundingMode> All { get; } = new[]
    {
        RoundingMode.UpTo1Rouble,
        RoundingMode.Nearest1Rouble,
        RoundingMode.UpTo10Roubles,
        RoundingMode.UpTo100Roubles,
        RoundingMode.NoRounding,
    };
}
