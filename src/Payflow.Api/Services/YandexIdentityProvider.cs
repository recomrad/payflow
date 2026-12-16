using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Payflow.Api.Models;

namespace Payflow.Api.Services;

/// <summary>
/// Яндекс ID, OAuth 2.0 authorization code flow (https://yandex.ru/dev/id/doc/ru/):
/// 1) POST {TokenEndpoint} — обмен кода на токен. Реальный ответ содержит
///    access_token, expires_in, refresh_token, scope, token_type — и НИКАКИХ
///    данных пользователя (user_id в нём нет);
/// 2) GET  {UserInfoEndpoint} — профиль: стабильный id пользователя (критично)
///    и, при соответствующих правах приложения, имя (real_name) и email
///    (emails/default_email).
/// Без id из шага 2 вход невозможен: иначе нечем стабильно идентифицировать
/// пользователя (появятся дубликаты учётных записей).
/// Access/refresh-токены нигде не сохраняются и в логи не попадают.
/// </summary>
public sealed class YandexIdentityProvider : IIdentityProvider
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private readonly IHttpClientFactory _http;
    private readonly YandexOAuthOptions _options;
    private readonly ILogger<YandexIdentityProvider> _log;

    public YandexIdentityProvider(
        IHttpClientFactory http,
        IOptions<YandexOAuthOptions> options,
        ILogger<YandexIdentityProvider> log)
    {
        _http = http;
        _options = options.Value;
        _log = log;
    }

    public string ProviderKey => "yandex";

    public async Task<ProviderIdentity> ExchangeCodeAsync(
        string code, string redirectUri, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            throw new ValidationException("Не получен код авторизации.");
        }

        var client = _http.CreateClient();
        client.Timeout = RequestTimeout;

        // ---- 1) Обмен кода на access_token ----
        var tokenForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["client_id"] = _options.ClientId,
            ["client_secret"] = _options.ClientSecret,
            ["redirect_uri"] = redirectUri,
        });

        HttpResponseMessage tokenResponse;
        try
        {
            tokenResponse = await client.PostAsync(_options.TokenEndpoint, tokenForm, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new ValidationException(
                "Не удалось связаться с сервисом Яндекс ID. Проверьте подключение к интернету.");
        }

        var tokenBody = await tokenResponse.Content.ReadAsStringAsync(ct);
        if (!tokenResponse.IsSuccessStatusCode)
        {
            // В ошибке — {error, error_description}, токенов там нет: логировать безопасно.
            _log.LogWarning(
                "Яндекс ID: обмен кода не удался. status={Status} body={Body}",
                (int)tokenResponse.StatusCode, tokenBody);
            throw new ValidationException(ProviderErrorFrom(tokenBody,
                "Яндекс ID отклонил код авторизации. Попробуйте войти ещё раз."));
        }

        string? accessToken = null;
        try
        {
            using var doc = JsonDocument.Parse(tokenBody);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var err) &&
                err.ValueKind == JsonValueKind.String)
            {
                throw new ValidationException(ProviderErrorFrom(tokenBody,
                    "Яндекс ID отклонил код авторизации. Попробуйте войти ещё раз."));
            }
            accessToken = ReadString(root, "access_token");
        }
        catch (JsonException)
        {
            _log.LogWarning("Яндекс ID: не удалось разобрать ответ токенов.");
        }

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            _log.LogWarning("Яндекс ID: в ответе токенов нет access_token.");
            throw new ValidationException("Некорректный ответ сервиса Яндекс ID. Попробуйте ещё раз.");
        }

        // ---- 2) Профиль: id пользователя (критично), имя и email (опционально) ----
        // Ответ token-эндпоинта данных пользователя не содержит (только токены),
        // поэтому стабильный id берётся именно здесь.
        string? userId = null;
        string? name = null;
        string? email = null;
        try
        {
            var infoRequest = new HttpRequestMessage(HttpMethod.Get, _options.UserInfoEndpoint);
            // Документированный Яндексом способ: Authorization: OAuth <token>.
            infoRequest.Headers.TryAddWithoutValidation("Authorization", "OAuth " + accessToken);
            var infoResponse = await client.SendAsync(infoRequest, ct);
            var infoBody = await infoResponse.Content.ReadAsStringAsync(ct);
            if (infoResponse.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(infoBody);
                var root = doc.RootElement;
                userId = ReadScalar(root, "id") ?? ReadScalar(root, "uid");
                name = ReadString(root, "real_name")
                    ?? ReadString(root, "name")
                    ?? JoinName(ReadString(root, "first_name"), ReadString(root, "last_name"));
                if (root.TryGetProperty("emails", out var emails) &&
                    emails.ValueKind == JsonValueKind.Array)
                {
                    foreach (var e in emails.EnumerateArray())
                    {
                        if (e.ValueKind == JsonValueKind.String)
                        {
                            email = e.GetString();
                            break;
                        }
                    }
                }
                email ??= ReadString(root, "default_email") ?? ReadString(root, "email");
            }
            else
            {
                // Тело ошибки логировать можно (токенов в нём нет), но в
                // сообщение пользователю не включаем.
                _log.LogWarning(
                    "Яндекс ID: профиль не получен. status={Status}",
                    (int)infoResponse.StatusCode);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _log.LogWarning(ex, "Яндекс ID: профиль недоступен (login.yandex.ru).");
        }

        if (string.IsNullOrWhiteSpace(userId))
        {
            // Без стабильного id не идентифицируем пользователя: отказываем
            // во входе, а не создаём потенциально дубликат учётной записи.
            throw new ValidationException(
                "Яндекс ID не вернул идентификатор пользователя. Попробуйте войти ещё раз.");
        }

        // Поймаемо на проде: email хранится в Users.Email только если провайдер
        // его отдал (зависит от прав приложения в настройках Яндекс ID).
        // Значение email не логируем — только факт наличия.
        _log.LogInformation("Яндекс ID: профиль получен, email передан провайдером={HasEmail}",
            !string.IsNullOrWhiteSpace(email));

        return new ProviderIdentity(userId, name, email);
    }

    /// <summary>error_description / error из JSON-ошибки провайдера, иначе fallback.</summary>
    private static string ProviderErrorFrom(string body, string fallback)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("error_description", out var desc) &&
                desc.ValueKind == JsonValueKind.String)
            {
                var text = desc.GetString();
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }
        }
        catch (JsonException)
        {
            // тело не JSON — оставляем fallback
        }

        return fallback;
    }

    private static string? ReadString(JsonElement root, string property) =>
        root.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    /// <summary>first_name + last_name — запасной вариант имени (real_name/name могут отсутствовать).</summary>
    private static string? JoinName(string? first, string? last)
    {
        if (string.IsNullOrWhiteSpace(first)) return null;
        return string.IsNullOrWhiteSpace(last) ? first : first + " " + last;
    }

    /// <summary>Строка или число (в разных ответах Яндекса id бывает обоими типами).</summary>
    private static string? ReadScalar(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out var el)) return null;
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.GetRawText(),
            _ => null,
        };
    }
}
