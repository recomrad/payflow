using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Payflow.Api.Models;
using Payflow.Core;
using Payflow.Tests;

namespace Payflow.Tests;

/// <summary>
/// Интеграционные тесты API: участники, расчёт, настройки, синхронизация.
/// Все данные-требующие-входа сценарии идут от имени вошедшего
/// (CODE_IVAN = Иван Иванов); локальный расчёт — без сессии.
/// </summary>
public sealed class ApiIntegrationTests : IDisposable
{
    private readonly string _dbPath;
    private readonly WebApplicationFactory<Program> _factory;
    private readonly string _session;
    private readonly HttpClient _client;

    public ApiIntegrationTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"payflow-api-it-{Guid.NewGuid():N}.db");
        _factory = PayflowTestApp.CreateFactory(_dbPath).Factory;
        _session = PayflowTestApp.LoginAsync(_factory, "CODE_IVAN").GetAwaiter().GetResult();
        _client = PayflowTestApp.AuthenticatedClient(_factory, _session);
    }

    public void Dispose()
    {
        _factory.Dispose();
        _client.Dispose();
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }

    private static async Task<T> GetAsync<T>(HttpClient c, string url)
        => (await c.GetFromJsonAsync<T>(url, TestJson.Options))!;

    private static JsonElement GetJson(HttpResponseMessage r)
        => JsonDocument.Parse(r.Content.ReadAsStringAsync().GetAwaiter().GetResult()).RootElement.Clone();

    // ---------- Сессия ----------

    [Fact]
    public async Task Session_Authenticated_ReturnsUserAndLocalModeFlag()
    {
        var s = await GetAsync<SessionInfo>(_client, "/api/session");
        Assert.True(s.Authenticated);
        Assert.Equal("auth", s.Mode);
        Assert.True(s.AuthConfigured);
        Assert.Equal("Иван Иванов", s.UserName);
        Assert.NotNull(s.UserId);
    }

    // ---------- Участники ----------

    [Fact]
    public async Task Participants_CreateListUpdateDelete_FullCycle()
    {
        var created = await _client.PostAsJsonAsync("/api/participants", new { name = "Аня", paidAmount = 1500m, noShare = false });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var a = GetJson(created);
        var aId = a.GetProperty("id").GetString()!;
        Assert.Equal("Аня", a.GetProperty("name").GetString());
        Assert.Equal(1500m, a.GetProperty("paidAmount").GetDecimal());

        var created2 = await _client.PostAsJsonAsync("/api/participants", new { name = "Боря", paidAmount = 1200m, noShare = true });
        Assert.Equal(HttpStatusCode.Created, created2.StatusCode);
        var b = GetJson(created2);
        var bId = b.GetProperty("id").GetString()!;
        Assert.True(b.GetProperty("noShare").GetBoolean());

        var list = await GetAsync<ListResponse>(_client, "/api/participants");
        Assert.Equal(2, list.Count);
        Assert.Equal("Совместные расходы", list.Event.Name);
        Assert.Equal(100, list.MaxParticipants);
        Assert.Equal("Аня", list.Participants[0].Name);

        var updated = await _client.PatchAsJsonAsync($"/api/participants/{aId}", new { name = "Аня (обновлена)", paidAmount = 2000m, noShare = false });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var u = GetJson(updated);
        Assert.Equal("Аня (обновлена)", u.GetProperty("name").GetString());
        Assert.Equal(2000m, u.GetProperty("paidAmount").GetDecimal());

        var del = await _client.DeleteAsync($"/api/participants/{bId}");
        Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);

        var after = await GetAsync<ListResponse>(_client, "/api/participants");
        Assert.Equal(1, after.Count);
        Assert.Equal("Аня (обновлена)", after.Participants[0].Name);
    }

    [Fact]
    public async Task Participants_InvalidName_Returns400WithMessage()
    {
        var r = await _client.PostAsJsonAsync("/api/participants", new { name = "", paidAmount = 0m, noShare = false });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("имя", (await r.Content.ReadAsStringAsync()), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Participants_Over100_Returns400()
    {
        for (var i = 1; i <= 100; i++)
        {
            var r = await _client.PostAsJsonAsync("/api/participants", new { name = $"Участник {i}", paidAmount = 0m, noShare = false });
            Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        }

        var over = await _client.PostAsJsonAsync("/api/participants", new { name = "Первый лишний", paidAmount = 0m, noShare = false });
        Assert.Equal(HttpStatusCode.BadRequest, over.StatusCode);
    }

    [Fact]
    public async Task Participants_EmptyEvent_SplitReportsNoParticipants()
    {
        var r = await _client.PostAsJsonAsync("/api/split", new
        {
            participants = Array.Empty<object>(),
            roundingMode = "up1",
        });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var doc = GetJson(r);
        Assert.False(doc.GetProperty("splitPossible").GetBoolean());
        Assert.Contains("Участников пока нет", doc.GetProperty("error").GetString());
        Assert.Equal(0, doc.GetProperty("transfers").GetArrayLength());
    }

    [Fact]
    public async Task Participants_PaidFromDb_SplitWorks()
    {
        foreach (var (name, paid) in new[] { ("Аня", 1500m), ("Боря", 1500m), ("Вера", 0m) })
        {
            var c = await _client.PostAsJsonAsync("/api/participants", new { name, paidAmount = paid, noShare = false });
            Assert.Equal(HttpStatusCode.Created, c.StatusCode);
        }

        var r = await _client.PostAsJsonAsync("/api/split", new { roundingMode = "up1" });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var doc = GetJson(r);
        // Аня +500, Боря +500, Вера −1000 → минимум 2 перевода по 500.
        Assert.Equal(2, doc.GetProperty("transfers").GetArrayLength());
        var amounts = doc.GetProperty("transfers").EnumerateArray()
            .Select(t => t.GetProperty("amountRub").GetDecimal())
            .OrderBy(x => x).ToList();
        Assert.Equal(new[] { 500m, 500m }, amounts);
        Assert.Equal("proven", doc.GetProperty("optimality").GetString());
    }

    [Fact]
    public async Task Participants_NoSession_Returns401()
    {
        var anon = _factory.CreateClient();
        var r = await anon.GetAsync("/api/participants");
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Contains("вход", await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Participants_SplitNoSessionWithExplicitList_Works()
    {
        var anon = _factory.CreateClient();
        var r = await anon.PostAsJsonAsync("/api/split", new
        {
            participants = new[]
            {
                new { name = "А", paidAmount = 2000m, noShare = false },
                new { name = "Б", paidAmount = 0m, noShare = false },
                new { name = "В", paidAmount = 0m, noShare = false },
            },
            roundingMode = "up1",
        });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var doc = GetJson(r);
        Assert.Equal(2, doc.GetProperty("transfers").GetArrayLength());
    }

    [Fact]
    public async Task Participants_SplitNoSessionWithoutList_Returns401()
    {
        var anon = _factory.CreateClient();
        var r = await anon.PostAsJsonAsync("/api/split", new { roundingMode = "up1" });
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    // ---------- Настройки ----------

    [Fact]
    public async Task Settings_GetDefaultIsUp1()
    {
        var s = await GetAsync<SettingsDto>(_client, "/api/settings");
        Assert.Equal(RoundingMode.UpTo1Rouble, s.RoundingMode);
    }

    [Fact]
    public async Task Settings_SetNearest1_Persisted()
    {
        var put = await _client.PutAsJsonAsync("/api/settings", new { roundingMode = "nearest1" });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        var s = await GetAsync<SettingsDto>(_client, "/api/settings");
        Assert.Equal(RoundingMode.Nearest1Rouble, s.RoundingMode);
    }

    [Fact]
    public async Task Settings_InvalidMode_Returns400()
    {
        var put = await _client.PutAsJsonAsync("/api/settings", new { roundingMode = "weird" });
        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
    }

    [Fact]
    public async Task Settings_NoSession_Returns401()
    {
        var anon = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/settings")).StatusCode);
    }

    // ---------- Синхронизация ----------

    [Fact]
    public async Task Sync_ImportFromSnapshot_CreatesParticipantsAndSettings()
    {
        var r = await _client.PostAsJsonAsync("/api/sync", new
        {
            participants = new[]
            {
                new { name = "Аня", paidAmount = 5000m, noShare = false },
                new { name = "Боря", paidAmount = 3000m, noShare = false },
            },
            settings = new { roundingMode = "up10" },
        });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var doc = GetJson(r);
        Assert.Equal(2, doc.GetProperty("participants").GetArrayLength());
        Assert.Equal("up10", doc.GetProperty("settings").GetProperty("roundingMode").GetString());

        var list = await GetAsync<ListResponse>(_client, "/api/participants");
        Assert.Equal(2, list.Count);

        var s = await GetAsync<SettingsDto>(_client, "/api/settings");
        Assert.Equal(RoundingMode.UpTo10Roubles, s.RoundingMode);
    }

    [Fact]
    public async Task Sync_Over100_Returns400()
    {
        var parts = new object[101];
        for (var i = 0; i < 101; i++) parts[i] = new { name = $"P{i}", paidAmount = 0m, noShare = false };

        var r = await _client.PostAsJsonAsync("/api/sync", new { participants = parts });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task Sync_NoSession_Returns401()
    {
        var anon = _factory.CreateClient();
        var r = await anon.PostAsJsonAsync("/api/sync", new { participants = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    // ---------- Расчёт (явный список, без сессии) ----------

    [Fact]
    public async Task Split_ExplicitList_Basic()
    {
        var r = await _client.PostAsJsonAsync("/api/split", new
        {
            participants = new[]
            {
                new { name = "Аня", paidAmount = 1500m, noShare = false },
                new { name = "Боря", paidAmount = 1500m, noShare = false },
                new { name = "Вера", paidAmount = 0m, noShare = false },
            },
            roundingMode = "up1",
        });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var doc = GetJson(r);
        // Аня +500, Боря +500, Вера −1000 → минимум 2 перевода по 500.
        Assert.Equal(2, doc.GetProperty("transfers").GetArrayLength());
        var amounts = doc.GetProperty("transfers").EnumerateArray()
            .Select(t => t.GetProperty("amountRub").GetDecimal())
            .OrderBy(x => x).ToList();
        Assert.Equal(new[] { 500m, 500m }, amounts);
        Assert.Equal("proven", doc.GetProperty("optimality").GetString());
    }

    [Fact]
    public async Task Split_ExplicitList_NegativePaid_Returns400()
    {
        var r = await _client.PostAsJsonAsync("/api/split", new
        {
            participants = new[] { new { name = "А", paidAmount = -5m, noShare = false } },
            roundingMode = "up1",
        });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task Split_ExplicitList_BadRoundingMode_Returns400()
    {
        var r = await _client.PostAsJsonAsync("/api/split", new
        {
            participants = new[] { new { name = "А", paidAmount = 0m, noShare = false } },
            roundingMode = "weird",
        });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }
}

/// <summary>GET /api/participants — как сериализует API.</summary>
public sealed class ListResponse
{
    public EventInfo Event { get; set; } = default!;
    public int Count { get; set; }
    public int MaxParticipants { get; set; }
    public List<ParticipantDto> Participants { get; set; } = new();

    public sealed class EventInfo
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
    }
}
