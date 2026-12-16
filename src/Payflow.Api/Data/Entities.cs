namespace Payflow.Api.Data;

/// <summary>
/// Внутренний пользователь приложения. Постоянный UserId — GUID, не зависит
/// от отображаемого имени, email и данных внешнего провайдера.
/// Пароли не хранятся: авторизация — внешняя (Яндекс ID),
/// сессия — защищённая cookie.
/// </summary>
public class User
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string DisplayName { get; set; } = "Пользователь";
    /// <summary>Email из профиля провайдера; пусто, если провайдер его не отдал.
    /// Не является идентификатором (имя/email могут меняться), но используется
    /// для поиска и приглашений (сравнение без учёта регистра).</summary>
    public string Email { get; set; } = "";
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
/// Мероприятие (совместные расходы) — отдельный независимый расчёт.
/// У одного пользователя может быть несколько мероприятий; данные одного
/// мероприятия отделены от данных другого; владелец — внутренний пользователь.
/// </summary>
public class ExpenseEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>Отображаемое название (1..100), не является идентификатором.</summary>
    public string Name { get; set; } = "Мероприятие";
    public Guid OwnerUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Время последнего изменения (название, участники, настройки) — для сортировки списка.</summary>
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Роль новых участников по умолчанию: participant | viewer (столбец DefaultParticipantRole).</summary>
    public string DefaultParticipantRole { get; set; } = "participant";

    public User Owner { get; set; } = null!;
    public ICollection<EventParticipant> Participants { get; set; } = new List<EventParticipant>();
}

/// <summary>
/// Дружба между двумя пользователями: одна строка на пару, каноничный порядок
/// (UserId меньше FriendUserId), направление не важно. Лимит — сервисный слой.
/// </summary>
public class Friend
{
    public Guid UserId { get; set; }
    public Guid FriendUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Запрос дружбы: FromUserId → ToUserId, одна строка на пару (уникальность),
/// статус pending/accepted/declined. accepted — только история; живая дружба
/// живёт в Friends (принятие переносит строку в Friends и удаляет запрос).
/// </summary>
public class FriendRequest
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid FromUserId { get; set; }
    public Guid ToUserId { get; set; }
    /// <summary>pending | accepted | declined.</summary>
    public string Status { get; set; } = "pending";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Член мероприятия (доступ): роль owner/editor/viewer. Owner — ровно один
/// (создаётся вместе с мероприятием). Чужие мероприятия по членству видны
/// в списке, права — по роли. Удаление мероприятия удаляет членство (каскад).
/// </summary>
public class EventMember
{
    public Guid EventId { get; set; }
    public Guid UserId { get; set; }
    /// <summary>owner | editor | viewer | participant.</summary>
    public string Role { get; set; } = "viewer";
    /// <summary>Строка-приглашение: доступ НЕ выдан, пока target не принял (accept). Владелец/немедленные назначения — false.</summary>
    public bool Pending { get; set; }
    public DateTime JoinedAtUtc { get; set; } = DateTime.UtcNow;

    public ExpenseEvent Event { get; set; } = null!;
    public User User { get; set; } = null!;
}

/// <summary>
/// Участник мероприятия: отображаемое имя (повторы разрешены), взнос в целых
/// рублях и флаг «Не скидывается». Ключ — Id, имя не является ключом.
/// UserId — привязка к пользователю («участник-друг»): null у текстовых
/// участников (обычное имя) и при отвязке правкой имени; уникальность
/// (EventId, UserId) не даёт добавить одного пользователя дважды, но
/// несколько NULL не конфликтуют.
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
    /// <summary>Роль в мероприятии: participant (по умолчанию) | viewer | owner — строка в БД.</summary>
    public string Role { get; set; } = "participant";
    public Guid EventId { get; set; }
    /// <summary>Пользователь, если участник добавлен как друг; иначе null (текстовый участник или отвязанное имя).</summary>
    public Guid? UserId { get; set; }

    public ExpenseEvent Event { get; set; } = null!;
}

/// <summary>
/// Настройки мероприятия (ключ/значение). Хранит режим округления и
/// подобные параметры; чувствительных данных не содержит.
/// Пер-мероприятие: ключ — пара (EventId, Key); у каждого расчёта —
/// собственные настройки. Удаляются вместе с мероприятием (каскад).
/// </summary>
public class AppSetting
{
    public Guid EventId { get; set; }
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}
