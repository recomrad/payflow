using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Payflow.Api.Models;
using Xunit;

namespace Payflow.Tests;

/// <summary>Переименование (поддержка фазы 2 frontend): валидация, уникальность,
/// зарезервированное «owner», персист имени через /api/session, изоляция профилей.</summary>
public sealed class UserDisplayNameTests : IDisposable
{
    private readonly string _dbPath;
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _ivan;

    public UserDisplayNameTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), "payflow-udn-" + Guid.NewGuid().ToString("N") + ".db");
        _factory = PayflowTestApp.CreateFactory(_dbPath).Factory;
        _ivan = PayflowTestApp.AuthenticatedClient(_factory, PayflowTestApp.LoginAsync(_factory, "CODE_IVAN").GetAwaiter().GetResult());
    }

    public void Dispose()
    {
        _factory.Dispose();
        _ivan.Dispose();
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }

    private static async Task<HttpResponseMessage> PostName(HttpClient client, string? name)
    {
        return await client.PostAsJsonAsync("/api/me/display-name", new DisplayNamePayload { Name = name });
    }

    [Fact]
    public async Task Rename_ValidName_RoundtripsThroughSession()
    {
        var r = await PostName(_ivan, "Иван-Новый");
        var body = await r.Content.ReadAsStringAsync();
        Console.WriteLine("UDN status=" + r.StatusCode + " body=" + body);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var session = await _ivan.GetFromJsonAsync<SessionInfo>("/api/session");
        Assert.Equal("Иван-Новый", session!.UserName);
    }

    [Fact]
    public async Task Rename_Rejects_Empty_TooLong_ReservedOwner()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await PostName(_ivan, null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostName(_ivan, "   ")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostName(_ivan, new string('x', 101))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostName(_ivan, "owner")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostName(_ivan, "OWNER")).StatusCode);
    }

    [Fact]
    public async Task Rename_IsolatedAcrossUsers_AndPersisted()
    {
        using var petrovClient = PayflowTestApp.AuthenticatedClient(_factory, PayflowTestApp.LoginAsync(_factory, "CODE_PETROV").GetAwaiter().GetResult());
        var pr = await PostName(petrovClient, "Петро-Новый");
        Console.WriteLine("UDN petrov status=" + pr.StatusCode + " body=" + await pr.Content.ReadAsStringAsync());
        Assert.True(pr.StatusCode == HttpStatusCode.OK, "petrov status " + pr.StatusCode);

        // Изоляция: Иван не может взять занятое имя Петра.
        var r = await PostName(_ivan, "Петро-Новый");
        Assert.True(r.StatusCode == HttpStatusCode.BadRequest, "ivan-rename-petrov-name status " + r.StatusCode + " body=" + await r.Content.ReadAsStringAsync());

        var ivanSession = await _ivan.GetFromJsonAsync<SessionInfo>("/api/session");
        var ivanName = ivanSession!.UserName ?? "NULL";
        Console.WriteLine("UDN2 ivanUserName=[" + ivanName + "] len=" + ivanName.Length + " first=" + (int)ivanName[0]);
        Assert.True(string.Equals(ivanName, "Иван Иванов", StringComparison.Ordinal), "ivan name is [" + ivanName + "]");
    }
}
