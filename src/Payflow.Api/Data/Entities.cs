namespace Payflow.Api.Data;

/// <summary>
/// Внутренний пользователь приложения. Постоянный UserId — GUID, не зависит
/// от отображаемого имени, email и данных внешнего провайдера.
/// Пароли не хранятся: авторизация — внешняя (в перспективе Яндекс ID),
/// сессия — защищённая cookie.
/// </summary>
public class User
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string DisplayName { get; set; } = "Пользователь";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public ICollection<ExternalLogin> ExternalLogins { get; set; } = new List<ExternalLogin>();
    public ICollection<ExpenseEvent> OwnedEvents { get; set; } = new List<ExpenseEvent>();
}

/// <summary>
/// Внешняя идентичность (провайдер + id в провайдере).
/// Пара (Provider, ProviderUserId) уникальна; по ней находится владелец
/// внутреннего пользователя. Имя/email из профиля провайдера не используются
/// как идентификаторы.
/// </summary>
public class ExternalLogin
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>Идентификатор провайдера, например "yandex".</summary>
    public string Provider { get; set; } = "";
    /// <summary>Идентификатор пользователя у провайдера.</summary>
    public string ProviderUserId { get; set; } = "";
    public Guid UserId { get; set; }

    public User User { get; set; } = null!;
}

/// <summary>
/// Мероприание (совместные расходы). Данные одного мероприятия отделены
/// от данных другого; владелец — внутренний пользователь.
/// </summary>
public class ExpenseEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Мероприятие";
    public Guid OwnerUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public User Owner { get; set; } = null!;
    public ICollection<EventParticipant> Participants { get; set; } = new List<EventParticipant>();
}

/// <summary>
/// Участник мероприятия: отображаемое имя (повторы разрешены), взнос в целых
/// рублях и флаг «Не скидывается». Ключ — Id, имя не является ключом.
/// </summary>
public class EventParticipant
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    /// <summary>Внесённая сумма, целые рубли, 0..999_999_999.</summary>
    public long PaidAmount { get; set; }
    /// <summary>«Не скидывается»: долю расходов не несёт, взносы компенсируются.</summary>
    public bool NoShare { get; set; }
    /// <summary>Позиция в списке (порядок отображения).</summary>
    public int Position { get; set; }
    public Guid EventId { get; set; }

    public ExpenseEvent Event { get; set; } = null!;
}

/// <summary>
/// Настройки пользователя (ключ/значение). Хранит режим округления и
/// подобные параметры; чувствительных данных не содержит.
/// Пер-пользовательские: ключ — пара (UserId, Key), пользователи не видят
/// настроек друг друга.
/// </summary>
public class AppSetting
{
    public Guid UserId { get; set; }
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}
