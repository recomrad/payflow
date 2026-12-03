using System.Data.Common;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Payflow.Api;
using Payflow.Api.Models;
using Payflow.Api.Services;

namespace Payflow.Tests;

/// <summary>
/// JSON-опции клиента тестов: тот же конвертер RoundingMode, что и на сервере,
/// чтобы DTO с enum-строками десериализовались одинаково.
/// </summary>
public static class TestJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    static TestJson()
    {
        Options.Converters.Add(new RoundingModeJsonConverter());
    }
}

/// <summary>
/// Фейковый провайдер «Яндекс ID»: вместо HTTP-обменов возвращает
/// предзаданные идентичности. Коды:
///   CODE_IVAN  — Иван Иванов (id 1000034426);
///   CODE_PETROV — Петро Петинов (id 2000000001);
///   любой другой — ошибка invalid_grant (как настоящая ошибка Яндекса).
/// </summary>
public sealed class FakeYandexIdentityProvider : IIdentityProvider
{
    public string ProviderKey => "yandex";

    public int ExchangeCalls { get; private set; }
    public string? LastCode { get; private set; }
    public string? LastRedirectUri { get; private set; }

    public Task<ProviderIdentity> ExchangeCodeAsync(string code, string redirectUri, CancellationToken ct = default)
    {
        ExchangeCalls++;
        LastCode = code;
        LastRedirectUri = redirectUri;

        return code switch
        {
            "CODE_IVAN" => Task.FromResult(new ProviderIdentity("1000034426", "Иван Иванов", "ivan@example.com")),
            "CODE_PETROV" => Task.FromResult(new ProviderIdentity("2000000001", "Петро Петинов", "petrov@example.com")),
            "CODE_USER_A" => Task.FromResult(new ProviderIdentity("4000001001", "Тест А", "testa@example.com")),
            "CODE_USER_B" => Task.FromResult(new ProviderIdentity("4000001002", "Тест Б", "testb@example.com")),
            "CODE_USER_C" => Task.FromResult(new ProviderIdentity("4000001003", "Тест В", "testc@example.com")),
            _ => Task.FromException<ProviderIdentity>(
                new ValidationException("Яндекс ID отклонил код авторизации (тестовый invalid_grant).")),
        };
    }
}

public static class PayflowTestApp
{
    public const string ClientId = "test-client-id";
    public const string RedirectUri = "http://localhost/api/auth/callback";
    public const string AuthorizeEndpoint = "http://localhost/oauth/authorize";

    /// <summary>Фабрика с чистой БД (пусть dbPath) и «настроенным» OAuth.</summary>
    public static (WebApplicationFactory<Program> Factory, FakeYandexIdentityProvider Fake) CreateFactory(string dbPath)
    {
        var fake = new FakeYandexIdentityProvider();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Payflow", $"Data Source={dbPath}");
            b.UseSetting("YandexOAuth:ClientId", ClientId);
            b.UseSetting("YandexOAuth:ClientSecret", "test-client-secret");
            b.UseSetting("YandexOAuth:RedirectUri", RedirectUri);
            b.UseSetting("YandexOAuth:AuthorizeEndpoint", AuthorizeEndpoint);
            b.UseSetting("YandexOAuth:TokenEndpoint", "http://localhost/oauth/token");
            b.UseSetting("YandexOAuth:UserInfoEndpoint", "http://localhost/oauth/info");
            b.ConfigureServices(services =>
            {
                foreach (var d in services.Where(x => x.ServiceType == typeof(IIdentityProvider)).ToList())
                {
                    services.Remove(d);
                }
                services.AddSingleton<IIdentityProvider>(fake);
            });
        });
        return (factory, fake);
    }

    /// <summary>Фабрика без ClientId/ClientSecret (OAuth «не настроен»).</summary>
    public static WebApplicationFactory<Program> CreateUnconfiguredFactory(string dbPath)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Payflow", $"Data Source={dbPath}");
            b.UseSetting("YandexOAuth:ClientId", "");
            b.UseSetting("YandexOAuth:ClientSecret", "");
        });
    }

    public static string? ReadSetCookie(HttpResponseMessage resp, string name)
    {
        if (!resp.Headers.TryGetValues("Set-Cookie", out var values))
        {
            return null;
        }

        foreach (var v in values)
        {
            var first = v.Split(';', 2)[0];
            var eq = first.IndexOf('=');
            if (eq > 0 && first[..eq].Trim() == name)
            {
                return first[(eq + 1)..].Trim();
            }
        }

        return null;
    }

    /// <summary>
    /// Полный вход: /api/auth/login → state-cookie →
    /// /api/auth/callback?code=...&state=... → сессионный cookie.
    /// Возвращает значение сессионного cookie.
    /// </summary>
    public static async Task<string> LoginAsync(WebApplicationFactory<Program> factory, string code)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var start = await client.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "/api/auth/login"),
            HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.Found, start.StatusCode);

        var state = ReadSetCookie(start, OAuthSessionService.StateCookie);
        Assert.False(string.IsNullOrEmpty(state), "ожидается state-cookie");

        var cb = new HttpRequestMessage(HttpMethod.Get,
            $"/api/auth/callback?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(state!)}");
        cb.Headers.Add("Cookie", $"{OAuthSessionService.StateCookie}={state}");

        var resp = await client.SendAsync(cb, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.Found, resp.StatusCode);
        Assert.Equal("/", resp.Headers.Location!.OriginalString);

        var session = ReadSetCookie(resp, OAuthSessionService.SessionCookie);
        Assert.False(string.IsNullOrEmpty(session), "ожидается сессионный cookie");
        return session!;
    }

    /// <summary>Клиент с готовым сессионным cookie (без автопереходов).</summary>
    public static HttpClient AuthenticatedClient(WebApplicationFactory<Program> factory, string session)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("Cookie", $"{OAuthSessionService.SessionCookie}={session}");
        return client;
    }

    /// <summary>Счётчик строк в таблице (для проверок «нет дублей» и изоляции).</summary>
    public static long TableCount(string dbPath, string table)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM \"{table}\"";
        return (long)cmd.ExecuteScalar()!;
    }
}
