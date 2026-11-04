namespace Payflow.Api.Models;

/// <summary>
/// Опции OAuth 2.0 (Яндекс ID), секция конфигурации "YandexOAuth".
/// Эндпоинты имеют значения по умолчанию из документации Яндекса
/// (https://yandex.ru/dev/id/doc/ru/) и обычно не переопределяются.
/// Обязательны ClientId и ClientSecret (регистрация приложения —
/// https://oauth.yandex.ru/); если хотя бы одно пусто, приложение считает
/// авторизацию НЕ настроенной (вход не предлагается, данные — в браузере).
/// </summary>
public sealed class YandexOAuthOptions
{
    public string ClientId { get; init; } = "";
    public string ClientSecret { get; init; } = "";

    /// <summary>
    /// Redirect URI. Пустое значение — сервер строит его из текущего запроса:
    /// scheme://host/api/auth/callback (учитывает X-Forwarded-Proto за
    /// обратным прокси). Должен совпадать с зарегистрированным в Яндексе.
    /// </summary>
    public string RedirectUri { get; init; } = "";

    public string Scope { get; init; } = "login:info";
    public string AuthorizeEndpoint { get; init; } = "https://oauth.yandex.ru/authorize";
    public string TokenEndpoint { get; init; } = "https://oauth.yandex.ru/token";
    public string UserInfoEndpoint { get; init; } = "https://login.yandex.ru/info";

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);
}

/// <summary>
/// Идентичность, возвращаемая внешним провайдером.
/// ProviderUserId — стабильный id в провайдере (ключ ExternalLogins);
/// DisplayName/Email — только для отображения, идентификаторами не служат.
/// </summary>
public sealed record ProviderIdentity(
    string ProviderUserId,
    string? DisplayName,
    string? Email);
