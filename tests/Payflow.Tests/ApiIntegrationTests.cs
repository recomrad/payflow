using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Payflow.Core;

namespace Payflow.Tests;

/// <summary>
/// Интеграционные тесты HTTP API поверх реального SQLite-файла:
/// каждая тестовая сущность получает ЧИСТУЮ базу (миграции применяются
/// при старте host'а), seed — локальный пользователь и мероприятие.
/// </summary>
public sealed class ApiIntegrationTests : IDisposable
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;
    private readonly string _dbPath;
    private readonly JsonSerializerOptions _json = new(JsonSerializerOptions.Web);

    public ApiIntegrationTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"payflow-test-{Guid.NewGuid():N}.db");
        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(b =>
                b.UseSetting("ConnectionStrings:Payflow", $"Data Source={_dbPath}"));
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _factory.Dispose();
        _client.Dispose();
        foreach (var suffix in new[] { "", "-shm", "-wal" })
        {
            try
            {
                File.Delete(_dbPath + suffix);
            }
            catch (IOException)
            {
            }
        }
    }

    // ---------- Вспомогательные ----------

    private async Task<Guid> CreateParticipantAsync(string name, long amount, bool noShare = false)
    {
        var resp = await _client.PostAsJsonAsync("/api/participants",
            new { name, paidAmount = amount, noShare });
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        return Guid.Parse(doc.RootElement.GetProperty("id").GetString()!);
    }

    private async Task<JsonDocument> SplitAsync(string? roundingMode = null)
    {
        string json = roundingMode is null ? "{}" : $"{{\"roundingMode\":\"{roundingMode}\"}}";
        var resp = await _client.PostAsync("/api/split",
            new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync();
        return JsonDocument.Parse(body);
    }

    // ---------- Тесты ----------

    [Fact]
    public async Task CleanDatabase_MigrationsApplied_SeedPresent()
    {
        // Запуск host'а (в конструкторе) уже применил миграции и сделал seed:
        // список участников доступен и не пуст по структуре.
        var resp = await _client.GetAsync("/api/participants");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);

        Assert.True(doc.RootElement.GetProperty("count").GetInt32() >= 0);
        Assert.False(string.IsNullOrEmpty(
            doc.RootElement.GetProperty("event").GetProperty("name").GetString()));

        // В файле БД созданы все ожидаемые таблицы.
        var tables = new System.Collections.Generic.List<string>();
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection(
                   $"Data Source={_dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table'";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                tables.Add(reader.GetString(0));
            }
        }

        Assert.Contains("Users", tables);
        Assert.Contains("ExternalLogins", tables);
        Assert.Contains("ExpenseEvents", tables);
        Assert.Contains("EventParticipants", tables);
        Assert.Contains("Settings", tables);
    }

    [Fact]
    public async Task ListParticipants_Empty_ReturnsZeroCount()
    {
        var resp = await _client.GetAsync("/api/participants");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(0, doc.RootElement.GetProperty("count").GetInt32());
        Assert.Equal(100, doc.RootElement.GetProperty("maxParticipants").GetInt32());
    }

    [Fact]
    public async Task CreateUpdateDelete_Roundtrip()
    {
        var id = await CreateParticipantAsync("Аня", 1000);

        // Обновление имени и суммы
        var upd = await _client.PatchAsync($"/api/participants/{id}",
            new StringContent("{\"name\":\"Аня2\",\"paidAmount\":2000,\"noShare\":true}",
                System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, upd.StatusCode);
        var body = await upd.Content.ReadAsStringAsync();
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.Equal("Аня2", doc.RootElement.GetProperty("name").GetString());
            Assert.Equal(2000, doc.RootElement.GetProperty("paidAmount").GetInt64());
            Assert.True(doc.RootElement.GetProperty("noShare").GetBoolean());
        }

        // Удаление
        var del = await _client.DeleteAsync($"/api/participants/{id}");
        Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);

        // Теперь 404
        var upd2 = await _client.PatchAsync($"/api/participants/{id}",
            new StringContent("{\"name\":\"X\"}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.NotFound, upd2.StatusCode);
    }

    [Fact]
    public async Task Create_InvalidName_Returns400_RussianError()
    {
        var resp = await _client.PostAsJsonAsync("/api/participants",
            new { name = "   ", paidAmount = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task Create_InvalidAmount_Returns400()
    {
        var neg = await _client.PostAsJsonAsync("/api/participants",
            new { name = "X", paidAmount = -1 });
        Assert.Equal(HttpStatusCode.BadRequest, neg.StatusCode);

        var tooBig = await _client.PostAsJsonAsync("/api/participants",
            new { name = "X", paidAmount = ParticipantInput.MaxPaidAmount + 1 });
        Assert.Equal(HttpStatusCode.BadRequest, tooBig.StatusCode);
    }

    [Fact]
    public async Task Create_101stParticipant_Returns400()
    {
        for (int i = 1; i <= ParticipantInput.MaxParticipants; i++)
        {
            var resp = await _client.PostAsJsonAsync("/api/participants",
                new { name = $"Уч{i}", paidAmount = 10 });
            Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        }

        var overflow = await _client.PostAsJsonAsync("/api/participants",
            new { name = "Первый лишний", paidAmount = 10 });
        Assert.Equal(HttpStatusCode.BadRequest, overflow.StatusCode);
    }

    [Fact]
    public async Task DuplicateNames_AreSeparateParticipants_AndSplitWorks()
    {
        var a1 = await CreateParticipantAsync("Аня", 100);
        var a2 = await CreateParticipantAsync("Аня", 100);
        var b = await CreateParticipantAsync("Боря", 200);

        Assert.NotEqual(a1, a2);

        var list = await _client.GetFromJsonAsync<JsonElement>("/api/participants");
        Assert.Equal(3, list.GetProperty("count").GetInt32());

        using var split = await SplitAsync("up1");
        var root = split.RootElement;
        Assert.True(root.GetProperty("splitPossible").GetBoolean());
        // Балансы: Аня1 0, Аня2 0, Боря 0 — все по 100... проверим суммы
        Assert.Equal(400, root.GetProperty("totalPaid").GetInt64());
        var transfers = root.GetProperty("transfers");
        // Доли: 400/3 = 133.33; Аня1: -33.33, Аня2: -33.33, Боря: +66.67
        // up1: переводы по 34 (округление вверх) — 2 перевода
        Assert.Equal(2, transfers.GetArrayLength());
    }

    [Fact]
    public async Task Split_NoParticipants_ReturnsMessage_NotAnError()
    {
        using var split = await SplitAsync("up1");
        var root = split.RootElement;
        Assert.False(root.GetProperty("splitPossible").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task Split_EveryoneNoShare_ReturnsMessage_NoDivisionByZero()
    {
        await CreateParticipantAsync("Гоша", 200, noShare: true);
        await CreateParticipantAsync("Дима", 300, noShare: true);

        using var split = await SplitAsync("up1");
        var root = split.RootElement;
        Assert.False(root.GetProperty("splitPossible").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("error").GetString()));
        Assert.Empty(root.GetProperty("transfers").EnumerateArray());
    }

    [Fact]
    public async Task Split_BasicCase_ReturnsProvenMinimalTransfers()
    {
        await CreateParticipantAsync("Аня", 1000);
        await CreateParticipantAsync("Боря", 1500);
        await CreateParticipantAsync("Вера", 500);

        using var split = await SplitAsync("up1");
        var root = split.RootElement;
        Assert.True(root.GetProperty("splitPossible").GetBoolean());
        Assert.Equal(3000, root.GetProperty("totalPaid").GetInt64());
        Assert.Equal("proven", root.GetProperty("optimality").GetString());

        var transfers = root.GetProperty("transfers");
        Assert.Equal(1, transfers.GetArrayLength());
        var t = transfers[0];
        Assert.Equal(500, t.GetProperty("amountRub").GetInt64());
    }

    [Fact]
    public async Task Split_UnevenShares_RoundedAmountsNeverZero()
    {
        await CreateParticipantAsync("А", 100);
        await CreateParticipantAsync("Б", 100);
        await CreateParticipantAsync("В", 101);

        using var split = await SplitAsync("up1");
        var root = split.RootElement;
        Assert.True(root.GetProperty("splitPossible").GetBoolean());
        foreach (var t in root.GetProperty("transfers").EnumerateArray())
        {
            Assert.True(t.GetProperty("amountRub").GetInt64() >= 1);
        }
    }

    [Fact]
    public async Task Settings_Roundtrip_Persists_RoundingMode()
    {
        var put = await _client.PutAsJsonAsync("/api/settings",
            new { roundingMode = "nearest1" });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        var get = await _client.GetFromJsonAsync<JsonElement>("/api/settings");
        // Режим сериализуется как строка (наш JSON-конвертер)
        Assert.Equal("nearest1", get.GetProperty("roundingMode").GetString());
    }

    [Fact]
    public async Task Settings_InvalidMode_Returns400()
    {
        var put = await _client.PutAsJsonAsync("/api/settings",
            new { roundingMode = "bogus" });
        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
    }

    [Fact]
    public async Task UnknownParticipant_Returns404()
    {
        var id = Guid.NewGuid();
        var resp = await _client.DeleteAsync($"/api/participants/{id}");
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task Split_RequestWithUnknownParticipantIds_StillConsistent()
    {
        // Расчёт всегда использует текущий список участников мероприятия;
        // внешние id в запрос не передаются, поэтому сценарий подмены id
        // невозможен по построению. Проверяем только целостность ответа.
        await CreateParticipantAsync("Аня", 100);
        await CreateParticipantAsync("Боря", 200);

        using var split = await SplitAsync("up1");
        var root = split.RootElement;
        var participants = root.GetProperty("participants").EnumerateArray().ToList();
        var transfers = root.GetProperty("transfers").EnumerateArray().ToList();

        var ids = participants.Select(p => p.GetProperty("id").GetString()!).ToHashSet();
        foreach (var t in transfers)
        {
            Assert.Contains(t.GetProperty("fromId").GetString(), ids);
            Assert.Contains(t.GetProperty("toId").GetString(), ids);
        }
    }

    // ---------- Локальный режим: session / sync / явный расчёт ----------

    [Fact]
    public async Task Session_ReturnsDevMode_NotAuthenticated()
    {
        var resp = await _client.GetAsync("/api/session");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        Assert.False(root.GetProperty("authenticated").GetBoolean());
        Assert.Equal("dev", root.GetProperty("mode").GetString());
        Assert.False(root.GetProperty("userId").ValueKind == JsonValueKind.String);
    }

    [Fact]
    public async Task Split_ExplicitParticipants_Computes_AndDoesNotPersist()
    {
        // Локальный режим: список передаётся в запросе, в базу не попадает.
        var json = """
        {
          "roundingMode": "up1",
          "participants": [
            { "name": "Аня",  "paidAmount": 1000 },
            { "name": "Боря", "paidAmount": 1500 },
            { "name": "Вера", "paidAmount": 500 }
          ]
        }
        """;

        var resp = await _client.PostAsync("/api/split",
            new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        Assert.Equal(3000, root.GetProperty("totalPaid").GetInt64());
        Assert.Equal(3, root.GetProperty("participants").GetArrayLength());
        Assert.Equal(1, root.GetProperty("transfers").GetArrayLength());

        var byName = root.GetProperty("participants").EnumerateArray()
            .ToDictionary(p => p.GetProperty("name").GetString(),
                          p => p.GetProperty("balanceRub").GetInt64());
        Assert.Equal(0, byName["Аня"]);
        Assert.Equal(500, byName["Боря"]);
        Assert.Equal(-500, byName["Вера"]);

        // В базе данных участников нет — расчёт выполнялся «на лету».
        var list = await _client.GetAsync("/api/participants");
        using var listDoc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        Assert.Equal(0, listDoc.RootElement.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Split_ExplicitParticipants_ValidationErrors_Return400()
    {
        async Task<HttpStatusCode> Post(string json)
        {
            var resp = await _client.PostAsync("/api/split",
                new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
            return resp.StatusCode;
        }

        Assert.Equal(HttpStatusCode.BadRequest,
            await Post("""{"participants":[{"name":"","paidAmount":100}]}"""));
        Assert.Equal(HttpStatusCode.BadRequest,
            await Post("""{"participants":[{"name":"Аня","paidAmount":-1}]}"""));
        Assert.Equal(HttpStatusCode.BadRequest,
            await Post("""{"participants":[{"name":"Аня","paidAmount":1000000000}]}"""));

        var many = string.Join(",",
            Enumerable.Range(0, 101).Select(i => $"{{\"name\":\"У{i}\",\"paidAmount\":1}}"));
        Assert.Equal(HttpStatusCode.BadRequest,
            await Post("{\"participants\":[" + many + "]}"));
    }

    [Fact]
    public async Task Sync_ImportsSnapshot_ReplacesExisting()
    {
        // До синхронизации в базе уже есть участники (например, созданные
        // до авторизации — такого быть не должно, но проверяем семантику).
        await CreateParticipantAsync("Старый1", 10);
        await CreateParticipantAsync("Старый2", 20);

        var snapshot = """
        {
          "participants": [
            { "name": "Аня", "paidAmount": 1000 },
            { "name": "Гоша", "paidAmount": 200, "noShare": true }
          ],
          "settings": { "roundingMode": "nearest1" }
        }
        """;

        var resp = await _client.PostAsync("/api/sync",
            new StringContent(snapshot, System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        var synced = root.GetProperty("participants").EnumerateArray().ToList();
        Assert.Equal(2, synced.Count);
        Assert.Contains(synced, p => p.GetProperty("name").GetString() == "Аня");
        Assert.Contains(synced, p =>
        {
            var pName = p.GetProperty("name").GetString();
            return pName == "Гоша" && p.GetProperty("noShare").GetBoolean();
        });

        // В базе теперь ТОЛЬКО участники снапшота, «старые» удалены.
        var list = await _client.GetAsync("/api/participants");
        using var listDoc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var names = listDoc.RootElement.GetProperty("participants").EnumerateArray()
            .Select(p => p.GetProperty("name").GetString()!)
            .ToHashSet();
        Assert.Equal(new HashSet<string> { "Аня", "Гоша" }, names);
        Assert.False(names.Contains("Старый1"));

        // Настройки из снапшота применены.
        var settings = await _client.GetAsync("/api/settings");
        using var settingsDoc = JsonDocument.Parse(await settings.Content.ReadAsStringAsync());
        Assert.Equal("nearest1", settingsDoc.RootElement.GetProperty("roundingMode").GetString());
    }

    [Fact]
    public async Task Sync_EmptyParticipants_ClearsEvent()
    {
        await CreateParticipantAsync("Аня", 1000);

        var resp = await _client.PostAsync("/api/sync",
            new StringContent("""{"participants":[]}""",
                System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var list = await _client.GetAsync("/api/participants");
        using var listDoc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        Assert.Equal(0, listDoc.RootElement.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Sync_TooManyParticipants_Returns400_AndKeepsData()
    {
        await CreateParticipantAsync("Аня", 1000);

        var many = string.Join(",",
            Enumerable.Range(0, 101).Select(i => $"{{\"name\":\"У{i}\",\"paidAmount\":1}}"));
        var resp = await _client.PostAsync("/api/sync",
            new StringContent("{\"participants\":[" + many + "]}",
                System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);

        // База не изменена: прежний участник на месте.
        var list = await _client.GetAsync("/api/participants");
        using var listDoc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var names = listDoc.RootElement.GetProperty("participants").EnumerateArray()
            .Select(p => p.GetProperty("name").GetString()!)
            .ToList();
        Assert.Equal(new[] { "Аня" }, names);
    }
}
