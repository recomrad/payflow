using Payflow.Api.Models;

namespace Payflow.Api.Services;

/// <summary>
/// Внешний провайдер идентичности (v1 — Яндекс ID).
/// Абстракция существует, чтобы новый провайдер не требовал переписывания
/// сессий и работы с данными: достаточно новой реализации и одной записи DI.
/// </summary>
public interface IIdentityProvider
{
    /// <summary>Ключ провайдера, хранится в ExternalLogins.Provider (например, "yandex").</summary>
    string ProviderKey { get; }

    /// <summary>
    /// Обменял код авторизации на идентичность пользователя
    /// (обмен токеном + запрос профиля).
    /// redirectUri обязан точно совпадать с тем, что использовался
    /// при запросе кода (требование OAuth 2.0 / Яндекса).
    /// Ошибки провайдера — <see cref="ValidationException"/> с текстом
    /// для пользователя; access token в сообщения и логи не попадает.
    /// </summary>
    Task<ProviderIdentity> ExchangeCodeAsync(
        string code, string redirectUri, CancellationToken ct = default);
}
