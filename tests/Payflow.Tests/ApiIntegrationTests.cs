using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Payflow.Api.Models;
using Payflow.Api.Services;
using Payflow.Tests;

namespace Payflow.Tests;

/// <summary>
/// Интеграционные тесты API: мероприятия, участники, расчёт, настройки,
/// синхронизация. Все данные-требующие-входа сценарии идут от имени вошедшего
/// (CODE_IVAN = Иван Иванов); расчёт по явному списку — без сессии.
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

    /// <summary>Id первого мероприятия пользователя (создано при входе).</summary>
    private async Task<Guid> FirstEventId()
    {
        var list = await GetAsync<List<EventDto>>(_client, "/api/events");
        Assert.NotEmpty(list);
        return list[0].Id;
    }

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

    // ---------- Мероприятия ----------

    [Fact]
    public async Task Events_AfterLogin_DefaultEventExists()
    {
        var list = await GetAsync<List<EventDto>>(_client, "/api/events");
        Assert.Single(list);
        Assert.Equal("Совместные расходы", list[0].Name);
        // Автор уже в списке: строка участника создаётся вместе с мероприятием.
        Assert.Equal(1, list[0].ParticipantCount);
    }

    [Fact]
    public async Task Events_CreateListRenameDelete_FullCycle()
    {
        // Создание с явным названием.
        var created = await _client.PostAsJsonAsync("/api/events", new { name = "Отпуск" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var a = GetJson(created);
        var aId = a.GetProperty("id").GetString()!;
        Assert.Equal("Отпуск", a.GetProperty("name").GetString());

        // Создание без названия — стандартное «Мероприятие».
        var created2 = await _client.PostAsJsonAsync("/api/events", new { name = (string?)null });
        Assert.Equal(HttpStatusCode.Created, created2.StatusCode);
        var b = GetJson(created2);
        var bId = b.GetProperty("id").GetString()!;
        Assert.Equal("Мероприятие", b.GetProperty("name").GetString());
        Assert.NotEqual(aId, bId);

        // Список: 3 мероприятия, в порядке создания.
        var list = await GetAsync<List<EventDto>>(_client, "/api/events");
        Assert.Equal(3, list.Count);
        Assert.Equal("Совместные расходы", list[0].Name);
        Assert.Equal("Отпуск", list[1].Name);

        // Переименование.
        var renamed = await _client.PatchAsJsonAsync($"/api/events/{aId}", new { name = "Отпуск в горах" });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal("Отпуск в горах", GetJson(renamed).GetProperty("name").GetString());

        // Удаление.
        var del = await _client.DeleteAsync($"/api/events/{aId}");
        Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);

        var after = await GetAsync<List<EventDto>>(_client, "/api/events");
        Assert.Equal(2, after.Count);
        Assert.DoesNotContain(after, e => e.Id.ToString() == aId);
    }

    [Fact]
    public async Task Events_Create_NameOver100_Returns400()
    {
        var r = await _client.PostAsJsonAsync("/api/events", new { name = new string('х', 101) });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("100", await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Events_Create_Over50_Returns400()
    {
        // При входе уже создано 1 мероприятие по умолчанию — доводим до лимита.
        for (var i = 1; i < EventService.MaxEvents; i++)
        {
            var r = await _client.PostAsJsonAsync("/api/events", new { name = $"Событие {i}" });
            Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        }

        var over = await _client.PostAsJsonAsync("/api/events", new { name = "Первый лишний" });
        Assert.Equal(HttpStatusCode.BadRequest, over.StatusCode);
    }

    [Fact]
    public async Task Events_ForeignEvent_Returns404WithoutRevealing()
    {
        var ivanEvent = (await GetAsync<List<EventDto>>(_client, "/api/events"))[0].Id;

        var petrovSession = PayflowTestApp.LoginAsync(_factory, "CODE_PETROV").GetAwaiter().GetResult();
        var petrov = PayflowTestApp.AuthenticatedClient(_factory, petrovSession);

        var get = await petrov.GetAsync($"/api/events/{ivanEvent}/participants");
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);

        var patch = await petrov.PatchAsJsonAsync($"/api/events/{ivanEvent}", new { name = "Хак" });
        Assert.Equal(HttpStatusCode.NotFound, patch.StatusCode);

        var del = await petrov.DeleteAsync($"/api/events/{ivanEvent}");
        Assert.Equal(HttpStatusCode.NotFound, del.StatusCode);

        // Мероприятие Ивана на месте.
        var ivanList = await GetAsync<List<EventDto>>(_client, "/api/events");
        Assert.Contains(ivanList, e => e.Id == ivanEvent);
    }

    [Fact]
    public async Task Events_NoSession_Returns401()
    {
        var anon = _factory.CreateClient();
        var r = await anon.GetAsync("/api/events");
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    // ---------- Участники мероприятия ----------

    [Fact]
    public async Task Participants_CreateListUpdateDelete_FullCycle()
    {
        var eventId = await FirstEventId();

        var created = await _client.PostAsJsonAsync($"/api/events/{eventId}/participants",
            new { name = "Аня", paidAmount = 1500, noShare = false });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var a = GetJson(created);
        var aId = a.GetProperty("id").GetString()!;
        Assert.Equal("Аня", a.GetProperty("name").GetString());
        Assert.Equal(1500L, a.GetProperty("paidAmount").GetInt64());

        var created2 = await _client.PostAsJsonAsync($"/api/events/{eventId}/participants",
            new { name = "Боря", paidAmount = 1200, noShare = true });
        Assert.Equal(HttpStatusCode.Created, created2.StatusCode);
        var b = GetJson(created2);
        var bId = b.GetProperty("id").GetString()!;
        Assert.True(b.GetProperty("noShare").GetBoolean());

        var list = await GetAsync<ListResponse>(_client, $"/api/events/{eventId}/participants");
        // 3 = автор (добавлен автоматически) + Аня + Боря.
        Assert.Equal(3, list.Count);
        Assert.Equal(100, list.MaxParticipants);
        Assert.Contains(list.Participants, x => x.Name == "Аня");

        var updated = await _client.PatchAsJsonAsync($"/api/events/{eventId}/participants/{aId}",
            new { name = "Аня (обновлена)", paidAmount = 2000, noShare = false });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var u = GetJson(updated);
        Assert.Equal("Аня (обновлена)", u.GetProperty("name").GetString());
        Assert.Equal(2000L, u.GetProperty("paidAmount").GetInt64());

        var del = await _client.DeleteAsync($"/api/events/{eventId}/participants/{bId}");
        Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);

        var after = await GetAsync<ListResponse>(_client, $"/api/events/{eventId}/participants");
        // 2 = автор + Аня (Боря удалён).
        Assert.Equal(2, after.Count);
        Assert.Contains(after.Participants, x => x.Name == "Аня (обновлена)");
    }

    [Fact]
    public async Task Participants_InvalidName_Returns400WithMessage()
    {
        var eventId = await FirstEventId();
        var r = await _client.PostAsJsonAsync($"/api/events/{eventId}/participants",
            new { name = "", paidAmount = 0, noShare = false });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("имя", (await r.Content.ReadAsStringAsync()), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Participants_Over100_Returns400()
    {
        var eventId = await FirstEventId();
        // Автор уже в списке — это 1 из 100 позиций, поэтому добавляем ещё 99.
        for (var i = 1; i <= 99; i++)
        {
            var r = await _client.PostAsJsonAsync($"/api/events/{eventId}/participants",
                new { name = $"Участник {i}", paidAmount = 0, noShare = false });
            Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        }

        var over = await _client.PostAsJsonAsync($"/api/events/{eventId}/participants",
            new { name = "Первый лишний", paidAmount = 0, noShare = false });
        Assert.Equal(HttpStatusCode.BadRequest, over.StatusCode);
    }

    [Fact]
    public async Task Participants_IsolatedBetweenEvents()
    {
        var defaultId = await FirstEventId();

        var other = await _client.PostAsJsonAsync("/api/events", new { name = "Другой расчёт" });
        Assert.Equal(HttpStatusCode.Created, other.StatusCode);
        var otherId = GetJson(other).GetProperty("id").GetString()!;

        var a = await _client.PostAsJsonAsync($"/api/events/{defaultId}/participants",
            new { name = "Аня", paidAmount = 1000, noShare = false });
        Assert.Equal(HttpStatusCode.Created, a.StatusCode);
        var aId = GetJson(a).GetProperty("id").GetString()!;

        // У нового мероприятия есть только автор: он добавляется автоматически
        // при создании (EventService.Create), других участников нет.
        var otherList = await GetAsync<ListResponse>(_client, $"/api/events/{otherId}/participants");
        Assert.Equal(1, otherList.Count);

        // Чужой (не принадлежащий этому мероприятию) участник — 404.
        var del = await _client.DeleteAsync($"/api/events/{otherId}/participants/{aId}");
        Assert.Equal(HttpStatusCode.NotFound, del.StatusCode);

        // Участник первого мероприятия на месте (счётчик не фиксируем: автор
        // тоже в списке — строка создаётся автоматически).
        var firstList = await GetAsync<ListResponse>(_client, $"/api/events/{defaultId}/participants");
        Assert.Contains(firstList.Participants, x => x.Id.ToString() == aId && x.Name == "Аня");
    }

    [Fact]
    public async Task Participants_DeleteEvent_CascadesParticipantsAndSettings()
    {
        var defaultId = await FirstEventId();
        var p = await _client.PostAsJsonAsync($"/api/events/{defaultId}/participants",
            new { name = "Аня", paidAmount = 1000, noShare = false });
        Assert.Equal(HttpStatusCode.Created, p.StatusCode);

        var put = await _client.PutAsJsonAsync($"/api/events/{defaultId}/settings",
            new { roundingMode = "up10" });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        var del = await _client.DeleteAsync($"/api/events/{defaultId}");
        Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);

        Assert.Equal(0L, PayflowTestApp.TableCount(_dbPath, "EventParticipants"));
        Assert.Equal(0L, PayflowTestApp.TableCount(_dbPath, "Settings"));
    }

    // ---------- Настройки мероприятия ----------

    [Fact]
    public async Task Settings_GetDefaultIsUp1()
    {
        var eventId = await FirstEventId();
        var s = await GetAsync<SettingsDto>(_client, $"/api/events/{eventId}/settings");
        Assert.Equal(Payflow.Core.RoundingMode.UpTo1Rouble, s.RoundingMode);
    }

    [Fact]
    public async Task Settings_SetNearest1_Persisted()
    {
        var eventId = await FirstEventId();
        var put = await _client.PutAsJsonAsync($"/api/events/{eventId}/settings", new { roundingMode = "nearest1" });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        var s = await GetAsync<SettingsDto>(_client, $"/api/events/{eventId}/settings");
        Assert.Equal(Payflow.Core.RoundingMode.Nearest1Rouble, s.RoundingMode);
    }

    [Fact]
    public async Task Settings_IsolatedBetweenEvents()
    {
        var a = await FirstEventId();
        var created = await _client.PostAsJsonAsync("/api/events", new { name = "Второе" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var b = GetJson(created).GetProperty("id").GetString()!;

        var put = await _client.PutAsJsonAsync($"/api/events/{a}/settings", new { roundingMode = "nearest1" });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        var aMode = (await GetAsync<SettingsDto>(_client, $"/api/events/{a}/settings")).RoundingMode;
        var bMode = (await GetAsync<SettingsDto>(_client, $"/api/events/{b}/settings")).RoundingMode;
        Assert.Equal(Payflow.Core.RoundingMode.Nearest1Rouble, aMode);
        Assert.Equal(Payflow.Core.RoundingMode.UpTo1Rouble, bMode); // по умолчанию
    }

    [Fact]
    public async Task Settings_InvalidMode_Returns400()
    {
        var eventId = await FirstEventId();
        var put = await _client.PutAsJsonAsync($"/api/events/{eventId}/settings", new { roundingMode = "weird" });
        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
    }

    [Fact]
    public async Task Settings_NoSession_Returns401()
    {
        var eventId = await FirstEventId();
        var anon = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync($"/api/events/{eventId}/settings")).StatusCode);
    }

    // ---------- Синхронизация (перенос локальных мероприятий) ----------

    [Fact]
    public async Task Sync_ImportFromSnapshot_CreatesEventsParticipantsSettings()
    {
        var r = await _client.PostAsJsonAsync("/api/sync", new
        {
            events = new[]
            {
                new
                {
                    name = "Отпуск",
                    participants = new[]
                    {
                        new { name = "Аня", paidAmount = 5000, noShare = false },
                        new { name = "Боря", paidAmount = 3000, noShare = false },
                    },
                    settings = new { roundingMode = "up10" },
                },
                new
                {
                    name = "Поездка",
                    participants = new[] { new { name = "Вера", paidAmount = 100, noShare = true } },
                    settings = new { roundingMode = (string?)null },
                },
            },
        });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var doc = GetJson(r);
        var evts = doc.GetProperty("events").EnumerateArray().ToList();
        Assert.Equal(2, evts.Count);

        var e0 = evts[0];
        Assert.Equal("Отпуск", e0.GetProperty("name").GetString());
        Assert.Equal(2, e0.GetProperty("participants").GetArrayLength());
        Assert.Equal("up10", e0.GetProperty("settings").GetProperty("roundingMode").GetString());

        // Снапшот ДОБАВЛЕН в профиль: старое «Совместные расходы» сохранилось
        // (вход в аккаунт не стирает данные), новые — после него.
        var list = await GetAsync<List<EventDto>>(_client, "/api/events");
        Assert.Equal(3, list.Count);
        Assert.Equal("Совместные расходы", list[0].Name);
        Assert.Equal("Отпуск", list[1].Name);
        Assert.Equal("Поездка", list[2].Name);

        var e0Id = e0.GetProperty("id").GetString()!;
        var evList = await GetAsync<ListResponse>(_client, $"/api/events/{e0Id}/participants");
        Assert.Equal(2, evList.Count);

        var s = await GetAsync<SettingsDto>(_client, $"/api/events/{e0Id}/settings");
        Assert.Equal(Payflow.Core.RoundingMode.UpTo10Roubles, s.RoundingMode);
    }

    [Fact]
    public async Task Sync_AppendsEvents_ExistingEventsUntouched()
    {
        // До: 1 мероприятие (создано при входе).
        var before = await GetAsync<List<EventDto>>(_client, "/api/events");
        Assert.Single(before);
        var originalId = before[0].Id;

        var r = await _client.PostAsJsonAsync("/api/sync", new
        {
            events = new[]
            {
                new { name = "A", participants = new[] { new { name = "X", paidAmount = 0, noShare = false } } },
                new { name = "B", participants = new[] { new { name = "Y", paidAmount = 0, noShare = false } } },
            },
        });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);

        var list = await GetAsync<List<EventDto>>(_client, "/api/events");
        Assert.Equal(3, list.Count);
        Assert.Equal(originalId, list[0].Id);      // старое на месте
        Assert.Equal("A", list[1].Name);           // снапшот добавлен
        Assert.Equal("B", list[2].Name);

        // Повторная синхронизация — ещё одно мероприятие добавляется,
        // старые (включая «A» и «B») не удаляются.
        var r2 = await _client.PostAsJsonAsync("/api/sync", new
        {
            events = new[] { new { name = "C", participants = Array.Empty<object>() } },
        });
        Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
        var list2 = await GetAsync<List<EventDto>>(_client, "/api/events");
        Assert.Equal(4, list2.Count);
        Assert.Contains(list2, e => e.Id == originalId);
        Assert.Contains(list2, e => e.Name == "A");
        Assert.Contains(list2, e => e.Name == "B");
        Assert.Equal("C", list2[3].Name);
    }

    [Fact]
    public async Task Sync_EmptySnapshot_Returns400AndDbUntouched()
    {
        var before = await GetAsync<List<EventDto>>(_client, "/api/events");
        Assert.Single(before);

        var r = await _client.PostAsJsonAsync("/api/sync", new { events = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);

        // База не изменилась.
        var after = await GetAsync<List<EventDto>>(_client, "/api/events");
        Assert.Equal(before.Count, after.Count);
        Assert.Equal(before[0].Id, after[0].Id);
    }

    [Fact]
    public async Task Sync_TotalLimitExceeded_Returns400AndDbUntouched()
    {
        // Доводим профиль до лимита (50 мероприятий).
        for (var i = 0; i < 49; i++)
        {
            var created = await _client.PostAsJsonAsync("/api/events", new { name = $"Заполнитель {i}" });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }
        var before = await GetAsync<List<EventDto>>(_client, "/api/events");
        Assert.Equal(Payflow.Api.Services.EventService.MaxEvents, before.Count);

        var r = await _client.PostAsJsonAsync("/api/sync", new
        {
            events = new[]
            {
                new { name = "Лишнее", participants = new[] { new { name = "X", paidAmount = 0, noShare = false } } },
            },
        });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);

        // База не изменилась: лимит учитывает СУММУ существующих и новых.
        var after = await GetAsync<List<EventDto>>(_client, "/api/events");
        Assert.Equal(before.Count, after.Count);
    }

    [Fact]
    public async Task Sync_ParticipantOver100_Returns400AndDbUntouched()
    {
        // База до: 1 мероприятие (в нём автор — строка участника создаётся автоматически).
        var before = await GetAsync<List<EventDto>>(_client, "/api/events");
        Assert.Single(before);
        var partsBefore = PayflowTestApp.TableCount(_dbPath, "EventParticipants");

        var parts = new object[101];
        for (var i = 0; i < 101; i++) parts[i] = new { name = $"P{i}", paidAmount = 0, noShare = false };

        var r = await _client.PostAsJsonAsync("/api/sync", new
        {
            events = new[] { new { name = "Отказ", participants = parts } },
        });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);

        // База не изменилась (валидация до записи).
        var after = await GetAsync<List<EventDto>>(_client, "/api/events");
        Assert.Equal(before.Count, after.Count);
        Assert.Equal(before[0].Id, after[0].Id);
        // Состав участников не изменился (валидация до записи).
        Assert.Equal(partsBefore, PayflowTestApp.TableCount(_dbPath, "EventParticipants"));
    }

    [Fact]
    public async Task Sync_NoSession_Returns401()
    {
        var anon = _factory.CreateClient();
        var r = await anon.PostAsJsonAsync("/api/sync", new { events = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    // ---------- Расчёт ----------

    [Fact]
    public async Task Split_EmptyExplicitList_SplitNotPossible()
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
    public async Task Split_ByEventId_UsesStoredParticipants()
    {
        var eventId = await FirstEventId();
        foreach (var (name, paid) in new[] { ("Аня", 1500L), ("Боря", 1500L), ("Вера", 0L) })
        {
            var c = await _client.PostAsJsonAsync($"/api/events/{eventId}/participants",
                new { name, paidAmount = paid, noShare = false });
            Assert.Equal(HttpStatusCode.Created, c.StatusCode);
        }

        var r = await _client.PostAsJsonAsync("/api/split", new { eventId, roundingMode = "up1" });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var doc = GetJson(r);
        // 4 участника: автор 0, Аня 1500, Боря 1500, Вера 0 → всего 3000, доля 750.
        // Аня +750, Боря +750, Вера −750, автор −750 → минимум 2 перевода по 750.
        Assert.Equal(2, doc.GetProperty("transfers").GetArrayLength());
        var amounts = doc.GetProperty("transfers").EnumerateArray()
            .Select(t => t.GetProperty("amountRub").GetDecimal())
            .OrderBy(x => x).ToList();
        Assert.Equal(new[] { 750m, 750m }, amounts);
        Assert.Equal("proven", doc.GetProperty("optimality").GetString());
    }

    [Fact]
    public async Task Split_ByEventId_ForeignEvent_Returns404()
    {
        var ivanEvent = await FirstEventId();
        var petrovSession = PayflowTestApp.LoginAsync(_factory, "CODE_PETROV").GetAwaiter().GetResult();
        var petrov = PayflowTestApp.AuthenticatedClient(_factory, petrovSession);

        var r = await petrov.PostAsJsonAsync("/api/split", new { eventId = ivanEvent, roundingMode = "up1" });
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
    }

    [Fact]
    public async Task Split_ByEventId_NoSession_Returns401()
    {
        var eventId = await FirstEventId();
        var anon = _factory.CreateClient();
        var r = await anon.PostAsJsonAsync("/api/split", new { eventId, roundingMode = "up1" });
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [Fact]
    public async Task Split_NoListNoEventId_Returns400()
    {
        var anon = _factory.CreateClient();
        var r = await anon.PostAsJsonAsync("/api/split", new { roundingMode = "up1" });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("eventId", await r.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Split_ExplicitList_Basic()
    {
        var r = await _client.PostAsJsonAsync("/api/split", new
        {
            participants = new[]
            {
                new { name = "Аня", paidAmount = 1500, noShare = false },
                new { name = "Боря", paidAmount = 1500, noShare = false },
                new { name = "Вера", paidAmount = 0, noShare = false },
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
    public async Task Split_ExplicitList_NoSession_Works()
    {
        var anon = _factory.CreateClient();
        var r = await anon.PostAsJsonAsync("/api/split", new
        {
            participants = new[]
            {
                new { name = "А", paidAmount = 2000, noShare = false },
                new { name = "Б", paidAmount = 0, noShare = false },
                new { name = "В", paidAmount = 0, noShare = false },
            },
            roundingMode = "up1",
        });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var doc = GetJson(r);
        Assert.Equal(2, doc.GetProperty("transfers").GetArrayLength());
    }

    [Fact]
    public async Task Split_ExplicitList_NegativePaid_Returns400()
    {
        var r = await _client.PostAsJsonAsync("/api/split", new
        {
            participants = new[] { new { name = "А", paidAmount = -5, noShare = false } },
            roundingMode = "up1",
        });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task Split_ExplicitList_BadRoundingMode_Returns400()
    {
        var r = await _client.PostAsJsonAsync("/api/split", new
        {
            participants = new[] { new { name = "А", paidAmount = 0, noShare = false } },
            roundingMode = "weird",
        });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    // ---------- Единый формат ошибок ----------

    /// <summary>
    /// Все ошибки API отдаются в виде {"error": "&lt;текст&gt;"} — и инлайн-ответами
    /// эндпоинтов, и глобальным обработчиком исключений; поля "message" в телах
    /// нет (фронтенд читает только "error").
    /// </summary>
    [Fact]
    public async Task ApiErrors_UseSingleErrorField_NotMessage()
    {
        static async Task AssertErrorShape(HttpResponseMessage r)
        {
            var body = JsonDocument.Parse(r.Content.ReadAsStringAsync().GetAwaiter().GetResult()).RootElement.Clone();
            Assert.False(body.TryGetProperty("message", out _),
                $"В ответе есть поле message: {body.GetRawText()}");
            Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("error").GetString()));
        }

        // 400 — инлайн-ответ эндпоинта (не передан userId)
        var inline = await _client.GetAsync("/api/events/invitable");
        Assert.Equal(HttpStatusCode.BadRequest, inline.StatusCode);
        await AssertErrorShape(inline);

        // 404 — инлайн-ответ эндпоинта (мероприятие не найдено)
        var notFound = await _client.GetAsync($"/api/events/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
        await AssertErrorShape(notFound);

        // 404 — глобальный обработчик (NotFoundException из сервиса)
        var patch = await _client.PatchAsync($"/api/events/{Guid.NewGuid()}",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.NotFound, patch.StatusCode);
        await AssertErrorShape(patch);

        // 401 — глобальный обработчик (нет сессии)
        var anon = _factory.CreateClient();
        var noSession = await anon.GetAsync("/api/events");
        Assert.Equal(HttpStatusCode.Unauthorized, noSession.StatusCode);
        await AssertErrorShape(noSession);
    }
}

/// <summary>GET /api/events/{id}/participants — как сериализует API.</summary>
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
