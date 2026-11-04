using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Payflow.Api.Models;
using Payflow.Api.Services;

namespace Payflow.Tests;

/// <summary>
/// Реальный YandexIdentityProvider (НЕ фейк) против фиктивного HTTP-слоя:
/// проверяет форматы запросов и РЕАЛЬНЫЕ формы ответов Яндекса.
///
/// Фактическая форма (подтверждена документацией и реальным обменом):
///   POST oauth.yandex.ru/token →
///     {"access_token","expires_in","refresh_token","scope","token_type"}
///     — данных пользователя в этом ответе НЕТ (user_id в нём отсутствует);
///   GET login.yandex.ru/info (Authorization: OAuth &lt;token&gt;) →
///     стандартные поля login/id/client_id/psuid + при правах приложения
///     real_name/first_name/last_name и emails/default_email.
/// </summary>
public sealed class YandexProviderTests
{
    private const string TokenEndpoint = "https://oauth.yandex.ru/token";
    private const string InfoEndpoint = "https://login.yandex.ru/info";

    /// <summary>Реальный ответ token-эндпоинта (без данных пользователя).</summary>
    private const string RealTokenBody =
        """{"access_token": "ya_access_123", "expires_in": 31535107, "refresh_token": "ya_refresh_456", "scope": "login:info", "token_type": "bearer"}""";

    /// <summary>Профиль с правами «email» и «логин, имя и фамилия».</summary>
    private const string RealInfoBody =
        """{"first_name": "Иван", "last_name": "Иванов", "display_name": "Ivan", "real_name": "Иван Иванов", "login": "ivan", "emails": ["ivan@example.com"], "default_email": "ivan@example.com", "id": "1000034426", "client_id": "abc", "psuid": "1.x"}""";

    /// <summary>Минимальный профиль (стандартные поля, без имени и email).</summary>
    private const string MinimalInfoBody =
        """{"login": "ivan", "id": "1000034426", "client_id": "abc", "psuid": "1.x"}""";

    [Fact]
    public async Task ExchangeCode_RealYandexShapes_ReturnsIdentity()
    {
        var http = new ScriptedHttp(
            (TokenEndpoint, HttpStatusCode.OK, RealTokenBody),
            (InfoEndpoint, HttpStatusCode.OK, RealInfoBody));
        var provider = CreateProvider(http);

        var identity = await provider.ExchangeCodeAsync(
            "ya_code_789", "https://payflow.example/api/auth/callback");

        Assert.Equal("1000034426", identity.ProviderUserId);
        Assert.Equal("Иван Иванов", identity.DisplayName);
        Assert.Equal("ivan@example.com", identity.Email);
    }

    [Fact]
    public async Task ExchangeCode_SendsDocumentedRequests()
    {
        var http = new ScriptedHttp(
            (TokenEndpoint, HttpStatusCode.OK, RealTokenBody),
            (InfoEndpoint, HttpStatusCode.OK, MinimalInfoBody));
        await CreateProvider(http).ExchangeCodeAsync("code1", "https://payflow.example/api/auth/callback");

        // Запрос 1: POST /token, стандартная OAuth 2.0 form.
        var tokenReq = http.Requests[0];
        Assert.Equal(HttpMethod.Post, tokenReq.Method);
        Assert.Equal(TokenEndpoint, tokenReq.RequestUri!.OriginalString);
        var form = await tokenReq.Content!.ReadAsStringAsync();
        foreach (var expected in new[]
        {
            "grant_type=authorization_code",
            "code=code1",
            "client_id=test-client-id",
            "client_secret=test-client-secret",
            "redirect_uri=https%3A%2F%2Fpayflow.example%2Fapi%2Fauth%2Fcallback",
        })
        {
            Assert.Contains(expected, form);
        }

        // Запрос 2: GET /info с документированным заголовком «OAuth <токен>».
        var infoReq = http.Requests[1];
        Assert.Equal(HttpMethod.Get, infoReq.Method);
        Assert.Equal(InfoEndpoint, infoReq.RequestUri!.OriginalString);
        Assert.Equal("OAuth ya_access_123", infoReq.Headers.GetValues("Authorization").Single());
    }

    [Fact]
    public async Task ExchangeCode_MinimalProfile_ReturnsIdentityWithoutName()
    {
        // Права приложения не дают имя/email — вход всё равно возможен,
        // идентификатором служит id.
        var http = new ScriptedHttp(
            (TokenEndpoint, HttpStatusCode.OK, RealTokenBody),
            (InfoEndpoint, HttpStatusCode.OK, MinimalInfoBody));
        var identity = await CreateProvider(http).ExchangeCodeAsync("c", "https://x/api/auth/callback");

        Assert.Equal("1000034426", identity.ProviderUserId);
        Assert.Null(identity.DisplayName);
        Assert.Null(identity.Email);
    }

    [Fact]
    public async Task ExchangeCode_TokenBodyWithoutAccessToken_Fails()
    {
        var http = new ScriptedHttp((TokenEndpoint, HttpStatusCode.OK,
            """{"expires_in": 31535107, "token_type": "bearer"}"""));

        var ex = await Assert.ThrowsAsync<ValidationException>(() =>
            CreateProvider(http).ExchangeCodeAsync("c", "https://x/api/auth/callback"));
        Assert.Contains("Яндекс ID", ex.Message);
        // Профиль при этом запрашиваться не должен.
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task ExchangeCode_ProfileUnavailable_RefusesLogin()
    {
        // Токен получен, но профиль недоступен: стабильного id нет,
        // поэтому вход отказывается (защита от дублей учётных записей).
        var http = new ScriptedHttp(
            (TokenEndpoint, HttpStatusCode.OK, RealTokenBody),
            (InfoEndpoint, HttpStatusCode.BadGateway, "gateway error"));

        var ex = await Assert.ThrowsAsync<ValidationException>(() =>
            CreateProvider(http).ExchangeCodeAsync("c", "https://x/api/auth/callback"));
        Assert.Contains("идентификатор", ex.Message);
    }

    [Fact]
    public async Task ExchangeCode_ProviderErrorDescription_IsSurfaced()
    {
        var http = new ScriptedHttp((TokenEndpoint, HttpStatusCode.BadRequest,
            """{"error": "invalid_grant", "error_description": "The authorization code has expired."}"""));

        var ex = await Assert.ThrowsAsync<ValidationException>(() =>
            CreateProvider(http).ExchangeCodeAsync("c", "https://x/api/auth/callback"));
        Assert.Contains("authorization code has expired", ex.Message);
        // Секреты и токены в сообщении не должны появляться.
        Assert.DoesNotContain("test-client-secret", ex.Message);
    }

    [Fact]
    public async Task ExchangeCode_EmptyCode_FailsBeforeAnyHttp()
    {
        var http = new ScriptedHttp();
        await Assert.ThrowsAsync<ValidationException>(() =>
            CreateProvider(http).ExchangeCodeAsync("", "https://x/api/auth/callback"));
        Assert.Empty(http.Requests);
    }

    private static YandexIdentityProvider CreateProvider(ScriptedHttp handler)
    {
        return new YandexIdentityProvider(
            new FixedHttpFactory(handler),
            Options.Create(new YandexOAuthOptions
            {
                ClientId = "test-client-id",
                ClientSecret = "test-client-secret",
            }),
            NullLogger<YandexIdentityProvider>.Instance);
    }

    /// <summary>Ответы по URL; фиксирует все запросы для последующих проверок.</summary>
    private sealed class ScriptedHttp : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode Status, string Body)> _script;

        public List<HttpRequestMessage> Requests { get; } = new();

        public ScriptedHttp(params (string Url, HttpStatusCode Status, string Body)[] entries)
        {
            _script = entries.ToDictionary(e => e.Url, e => (e.Status, e.Body));
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            var (status, body) = _script.TryGetValue(request.RequestUri!.OriginalString, out var e)
                ? e
                : (HttpStatusCode.NotFound, "{}");
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class FixedHttpFactory : IHttpClientFactory
    {
        private readonly ScriptedHttp _handler;

        public FixedHttpFactory(ScriptedHttp handler) => _handler = handler;

        public HttpClient CreateClient(string name = "") => new(_handler);
    }
}
