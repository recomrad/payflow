using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Payflow.Api.Models;

namespace Payflow.Api.Services;

/// <summary>
/// Яндекс ID, OAuth 2.0 authorization code flow (https://yandex.ru/dev/id/doc/ru/):
/// 1) POST {TokenEndpoint} — обмен кода на access_token (в ответе — user_id);
/// 2) GET  {UserInfoEndpoint} с Bearer-токеном — профиль (name, emails).
/// Шаг 2 не критичен: при его недоступности вход выполняется без имени.
/// Access token в логи и сообщения об ошибках не попадает.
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
        string? userId = null;
        string? name = null;
        string? email = null;
        try
        {
            using var doc = JsonDocument.Parse(tokenBody);
            var root = doc.RootElement;
            accessToken = ReadString(root, "access_token");
            userId = ReadScalar(root, "user_id") ?? ReadScalar(root, "id");
            name = ReadString(root, "name");
            email = ReadString(root, "email");
        }
        catch (JsonException)
        {
            _log.LogWarning("Яндекс ID: не удалось разобрать ответ токенов.");
        }

        if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(userId))
        {
            _log.LogWarning("Яндекс ID: в ответе токенов нет access_token/user_id.");
            throw new ValidationException("Некорректный ответ сервиса Яндекс ID. Попробуйте ещё раз.");
        }

        // ---- 2) Профиль (name, email) — не критичный шаг ----
        try
        {
            var infoRequest = new HttpRequestMessage(HttpMethod.Get, _options.UserInfoEndpoint);
            infoRequest.Headers.TryAddWithoutValidation("Authorization", "Bearer " + accessToken);
            var infoResponse = await client.SendAsync(infoRequest, ct);
            if (infoResponse.IsSuccessStatusCode)
            {
                var infoBody = await infoResponse.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(infoBody);
                var root = doc.RootElement;
                name ??= ReadString(root, "name") ?? ReadString(root, "real_name");
                if (root.TryGetProperty("emails", out var emails) &&
                    emails.ValueKind == JsonValueKind.Array)
                {
                    foreach (var e in emails.EnumerateArray())
                    {
                        if (e.ValueKind == JsonValueKind.String)
                        {
                            email ??= e.GetString();
                            break;
                        }
                    }
                }
                email ??= ReadString(root, "email");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _log.LogWarning(ex, "Яндекс ID: профиль недоступен — вход выполняется без имени.");
        }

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
