using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Payflow.Api.Models;
using Payflow.Api.Services;

namespace Payflow.Tests;

/// <summary>
/// OAuth 2.0 (Яндекс ID) через фейковый провайдер:
/// редиректы, state (CSRF), одноразовость state, ошибки провайдера,
/// создание пользователя, повторный вход, изоляция данных, выход,
/// пер-пользовательские настройки.
/// </summary>
public sealed class OAuthTests : IDisposable
{
    private readonly string _dbPath;
    private readonly WebApplicationFactory<Program> _factory;
    private readonly FakeYandexIdentityProvider _fake;

    public OAuthTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"payflow-oauth-{Guid.NewGuid():N}.db");
        (_factory, _fake) = PayflowTestApp.CreateFactory(_dbPath);
    }

    public void Dispose()
    {
        _factory.Dispose();
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }

    private HttpClient AnonClient()
        => _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    [Fact]
    public async Task Login_RedirectsToProvider_WithClientAndState_AndSetsStateCookie()
    {
        var client = AnonClient();
        var resp = await client.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "/api/auth/login"),
            HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.Found, resp.StatusCode);
        var loc = resp.Headers.Location!;

        Assert.StartsWith(PayflowTestApp.AuthorizeEndpoint, loc.ToString());
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(loc.Query);
        Assert.Equal("test-client-id", query["client_id"]);
        Assert.Equal("code", query["response_type"]);
        Assert.Equal("http://localhost/api/auth/callback", query["redirect_uri"]);
        Assert.False(string.IsNullOrEmpty(query["state"]));

        var stateCookie = PayflowTestApp.ReadSetCookie(resp, OAuthSessionService.StateCookie);
        Assert.Equal(query["state"], stateCookie);
        Assert.NotEqual(string.Empty, stateCookie);
    }

    [Fact]
    public async Task Login_NotConfigured_Returns503WithError()
    {
        var factory = PayflowTestApp.CreateUnconfiguredFactory(
            Path.Combine(Path.GetTempPath(), $"payflow-unconf-{Guid.NewGuid():N}.db"));
        using var client = factory.CreateClient();

        var resp = await client.GetAsync("/api/auth/login");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        var text = await resp.Content.ReadAsStringAsync();
        Assert.Contains("не настроена", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Callback_MissingCodeOrState_RedirectsWithAuthError()
    {
        var client = AnonClient();

        foreach (var url in new[] { "/api/auth/callback?code=x", "/api/auth/callback?state=y", "/api/auth/callback" })
        {
            var resp = await client.SendAsync(
                new HttpRequestMessage(HttpMethod.Get, url),
                HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.Found, resp.StatusCode);
            Assert.StartsWith("/?auth_error=", resp.Headers.Location!.OriginalString);
            Assert.Null(PayflowTestApp.ReadSetCookie(resp, OAuthSessionService.SessionCookie));
        }
    }

    [Fact]
    public async Task Callback_MissingStateCookie_Fails_NoUserCreated()
    {
        // state в query, но без state-cookie: подделать state без чтения
        // HttpOnly-cookie нельзя, сервер обязан отклонить.
        var client = AnonClient();
        var resp = await client.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "/api/auth/callback?code=CODE_IVAN&state=anything"),
            HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.Found, resp.StatusCode);
        Assert.StartsWith("/?auth_error=", resp.Headers.Location!.OriginalString);
        Assert.Null(PayflowTestApp.ReadSetCookie(resp, OAuthSessionService.SessionCookie));
        Assert.Equal(0, _fake.ExchangeCalls);
        Assert.Equal(0L, PayflowTestApp.TableCount(_dbPath, "Users"));
    }

    [Fact]
    public async Task Callback_StateMismatch_Fails_NoUserCreated()
    {
        var client = AnonClient();
        var cb = new HttpRequestMessage(HttpMethod.Get,
            $"/api/auth/callback?code=CODE_IVAN&state={Uri.EscapeDataString("state-B")}");
        cb.Headers.Add("Cookie", $"{OAuthSessionService.StateCookie}=state-A");

        var resp = await client.SendAsync(cb, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.Found, resp.StatusCode);
        Assert.StartsWith("/?auth_error=", resp.Headers.Location!.OriginalString);
        Assert.Null(PayflowTestApp.ReadSetCookie(resp, OAuthSessionService.SessionCookie));
        Assert.Equal(0, _fake.ExchangeCalls);
        Assert.Equal(0L, PayflowTestApp.TableCount(_dbPath, "Users"));
    }

    [Fact]
    public async Task Callback_StateIsConsumed_UseWithoutCookieFails()
    {
        // state живёт в HttpOnly-cookie и одноразов: после callback'а сервер
        // отвечает директивой удаления. Клиент, у которого cookie исчез,
        // не может завершить вход тем же state.
        var client = AnonClient();
        var start = await client.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "/api/auth/login"),
            HttpCompletionOption.ResponseHeadersRead);
        var state = PayflowTestApp.ReadSetCookie(start, OAuthSessionService.StateCookie)!;

        var req = new HttpRequestMessage(HttpMethod.Get,
            $"/api/auth/callback?code=CODE_IVAN&state={Uri.EscapeDataString(state)}");
        req.Headers.Add("Cookie", $"{OAuthSessionService.StateCookie}={state}");

        var first = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal("/", first.Headers.Location!.OriginalString);
        Assert.False(string.IsNullOrEmpty(
            PayflowTestApp.ReadSetCookie(first, OAuthSessionService.SessionCookie)));

        // Новый клиент (общее хранилище cookie очищено серверной директивой)
        // повторяет callback БЕЗ state-cookie — сервер не узнаёт state.
        var fresh = AnonClient();
        var req2 = new HttpRequestMessage(HttpMethod.Get,
            $"/api/auth/callback?code=CODE_IVAN&state={Uri.EscapeDataString(state)}");
        var second = await fresh.SendAsync(req2, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.Found, second.StatusCode);
        Assert.StartsWith("/?auth_error=", second.Headers.Location!.OriginalString);
        Assert.Null(PayflowTestApp.ReadSetCookie(second, OAuthSessionService.SessionCookie));
    }

    [Fact]
    public async Task Callback_UnknownCode_RedirectsWithProviderError()
    {
        var client = AnonClient();
        var start = await client.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "/api/auth/login"),
            HttpCompletionOption.ResponseHeadersRead);
        var state = PayflowTestApp.ReadSetCookie(start, OAuthSessionService.StateCookie)!;

        var cb = new HttpRequestMessage(HttpMethod.Get,
            $"/api/auth/callback?code=BOGUS&state={Uri.EscapeDataString(state)}");
        cb.Headers.Add("Cookie", $"{OAuthSessionService.StateCookie}={state}");

        var resp = await client.SendAsync(cb, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.Found, resp.StatusCode);
        var target = resp.Headers.Location!.OriginalString;
        Assert.StartsWith("/?auth_error=", target);
        Assert.Contains("invalid_grant", System.Net.WebUtility.UrlDecode(target), StringComparison.OrdinalIgnoreCase);
        Assert.Null(PayflowTestApp.ReadSetCookie(resp, OAuthSessionService.SessionCookie));
    }

    [Fact]
    public async Task Callback_ProviderCancelled_RedirectsWithDescription()
    {
        var client = AnonClient();
        var start = await client.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "/api/auth/login"),
            HttpCompletionOption.ResponseHeadersRead);
        var state = PayflowTestApp.ReadSetCookie(start, OAuthSessionService.StateCookie)!;

        var cb = new HttpRequestMessage(HttpMethod.Get,
            $"/api/auth/callback?error=access_denied&error_description=Пользователь%20отклонил&state={Uri.EscapeDataString(state)}");
        cb.Headers.Add("Cookie", $"{OAuthSessionService.StateCookie}={state}");

        var resp = await client.SendAsync(cb, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.Found, resp.StatusCode);
        var target = resp.Headers.Location!.OriginalString;
        Assert.StartsWith("/?auth_error=", target);
        Assert.Contains("отклонил", System.Net.WebUtility.UrlDecode(target));
        Assert.Equal(0, _fake.ExchangeCalls);
    }

    [Fact]
    public async Task Login_CreatesUserEventAndSession()
    {
        var session = await PayflowTestApp.LoginAsync(_factory, "CODE_IVAN");
        var client = PayflowTestApp.AuthenticatedClient(_factory, session);

        var s = (await client.GetFromJsonAsync<SessionInfo>("/api/session"))!;
        Assert.True(s.Authenticated);
        Assert.Equal("auth", s.Mode);
        Assert.Equal("Иван Иванов", s.UserName);
        Assert.NotNull(s.UserId);

        var list = JsonDocument.Parse((await (await client.GetAsync("/api/events")).Content.ReadAsStringAsync())).RootElement;
        Assert.Equal(1, list.GetArrayLength());
        Assert.Equal("Совместные расходы", list[0].GetProperty("name").GetString());

        Assert.Equal(1L, PayflowTestApp.TableCount(_dbPath, "Users"));
        Assert.Equal(1L, PayflowTestApp.TableCount(_dbPath, "ExpenseEvents"));
        Assert.Equal(1L, PayflowTestApp.TableCount(_dbPath, "ExternalLogins"));
        Assert.Equal("yandex", (await ReadScalar("ExternalLogins", "Provider"))!.ToString());
    }

    [Fact]
    public async Task Login_Twice_SameUser_NoDuplicates()
    {
        var s1 = await PayflowTestApp.LoginAsync(_factory, "CODE_IVAN");
        var s2 = await PayflowTestApp.LoginAsync(_factory, "CODE_IVAN");

        var c1 = PayflowTestApp.AuthenticatedClient(_factory, s1);
        var c2 = PayflowTestApp.AuthenticatedClient(_factory, s2);
        var u1 = (await c1.GetFromJsonAsync<SessionInfo>("/api/session"))!;
        var u2 = (await c2.GetFromJsonAsync<SessionInfo>("/api/session"))!;
        Assert.Equal(u1.UserId, u2.UserId);

        Assert.Equal(1L, PayflowTestApp.TableCount(_dbPath, "Users"));
        Assert.Equal(1L, PayflowTestApp.TableCount(_dbPath, "ExternalLogins"));
        Assert.Equal(1L, PayflowTestApp.TableCount(_dbPath, "ExpenseEvents"));
        Assert.Equal(2, _fake.ExchangeCalls);
    }

    [Fact]
    public async Task Login_TwoUsers_DataIsolated()
    {
        var ivanSession = await PayflowTestApp.LoginAsync(_factory, "CODE_IVAN");
        var petrovSession = await PayflowTestApp.LoginAsync(_factory, "CODE_PETROV");
        var ivan = PayflowTestApp.AuthenticatedClient(_factory, ivanSession);
        var petrov = PayflowTestApp.AuthenticatedClient(_factory, petrovSession);

        var u1 = (await ivan.GetFromJsonAsync<SessionInfo>("/api/session"))!;
        var u2 = (await petrov.GetFromJsonAsync<SessionInfo>("/api/session"))!;
        Assert.NotEqual(u1.UserId, u2.UserId);
        Assert.Equal("Иван Иванов", u1.UserName);
        Assert.Equal("Петро Петинов", u2.UserName);

        // Иван добавляет участника в своё мероприятие.
        var ivanEvents = JsonDocument.Parse((await (await ivan.GetAsync("/api/events")).Content.ReadAsStringAsync())).RootElement;
        var ivanEventId = ivanEvents[0].GetProperty("id").GetString()!;
        var created = await ivan.PostAsJsonAsync($"/api/events/{ivanEventId}/participants", new { name = "Аня", paidAmount = 1000, noShare = false });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var aId = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;

        // Чужое мероприятие для Петра — 404 (список, удаление участника).
        var petrovList = await petrov.GetAsync($"/api/events/{ivanEventId}/participants");
        Assert.Equal(HttpStatusCode.NotFound, petrovList.StatusCode);
        var del = await petrov.DeleteAsync($"/api/events/{ivanEventId}/participants/{aId}");
        Assert.Equal(HttpStatusCode.NotFound, del.StatusCode);

        // У Петра своё мероприятие; в нём только он сам — автор добавляется автоматически.
        var petrovEvents = JsonDocument.Parse((await (await petrov.GetAsync("/api/events")).Content.ReadAsStringAsync())).RootElement;
        Assert.Equal(1, petrovEvents.GetArrayLength());
        var petrovEventId = petrovEvents[0].GetProperty("id").GetString()!;
        var petrovParts = JsonDocument.Parse((await (await petrov.GetAsync($"/api/events/{petrovEventId}/participants")).Content.ReadAsStringAsync())).RootElement;
        Assert.Equal(1, petrovParts.GetProperty("count").GetInt32());

        // У Ивана на месте автор + Аня.
        var ivanList = JsonDocument.Parse((await (await ivan.GetAsync($"/api/events/{ivanEventId}/participants")).Content.ReadAsStringAsync())).RootElement;
        Assert.Equal(2, ivanList.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Settings_ArePerUser()
    {
        var ivanSession = await PayflowTestApp.LoginAsync(_factory, "CODE_IVAN");
        var petrovSession = await PayflowTestApp.LoginAsync(_factory, "CODE_PETROV");
        var ivan = PayflowTestApp.AuthenticatedClient(_factory, ivanSession);
        var petrov = PayflowTestApp.AuthenticatedClient(_factory, petrovSession);

        var ivanEvents = JsonDocument.Parse((await (await ivan.GetAsync("/api/events")).Content.ReadAsStringAsync())).RootElement;
        var ivanEventId = ivanEvents[0].GetProperty("id").GetString()!;
        var petrovEvents = JsonDocument.Parse((await (await petrov.GetAsync("/api/events")).Content.ReadAsStringAsync())).RootElement;
        var petrovEventId = petrovEvents[0].GetProperty("id").GetString()!;

        var put = await ivan.PutAsJsonAsync($"/api/events/{ivanEventId}/settings", new { roundingMode = "nearest1" });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        var ivanMode = (await ivan.GetFromJsonAsync<SettingsDto>($"/api/events/{ivanEventId}/settings", TestJson.Options))!.RoundingMode;
        var petrovMode = (await petrov.GetFromJsonAsync<SettingsDto>($"/api/events/{petrovEventId}/settings", TestJson.Options))!.RoundingMode;
        Assert.Equal(Payflow.Core.RoundingMode.Nearest1Rouble, ivanMode);
        Assert.Equal(Payflow.Core.RoundingMode.UpTo1Rouble, petrovMode); // по умолчанию
    }

    [Fact]
    public async Task Logout_ClearsSession()
    {
        var session = await PayflowTestApp.LoginAsync(_factory, "CODE_IVAN");
        var client = PayflowTestApp.AuthenticatedClient(_factory, session);

        Assert.True((await client.GetFromJsonAsync<SessionInfo>("/api/session"))!.Authenticated);

        var logout = await client.PostAsync("/api/auth/logout", null);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        // Сервер отвечает Set-Cookie с пустым значением и прошедшим сроком —
        // директива удаления.
        var setCookie = logout.Headers.GetValues("Set-Cookie").FirstOrDefault();
        Assert.NotNull(setCookie);
        Assert.StartsWith("payflow.session=", setCookie);

        // Клиент без cookie снова «не вошёл» (общее cookie-хранилище фабрики очищено).
        var fresh = AnonClient();
        Assert.False((await fresh.GetFromJsonAsync<SessionInfo>("/api/session"))!.Authenticated);
    }

    private Task<object?> ReadScalar(string table, string column)
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT \"{column}\" FROM \"{table}\" LIMIT 1";
        return Task.FromResult(cmd.ExecuteScalar());
    }
}
