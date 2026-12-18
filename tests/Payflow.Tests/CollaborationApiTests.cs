using System.Collections.Generic;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Payflow.Api.Models;
using Xunit;

namespace Payflow.Tests;

/// <summary>
/// Друзья (фаза 2+) — чистый HTTP (серверные данные; raw-SQL в API-тестах не
/// используется: файловая видимость harness недетерминирована): запрос →
/// принятие → списки обоих направлений; 400 сам-себя / дубль / переоткрытие
/// отклонённого; 404 на несуществующем запросе; удаление дружбы; 401 без
/// входа; поиск находит принятого друга, не находит посторонних, пустой q/без
/// q — пусто. Лимит 200 — на SQL-уровне (CollaborationSchemaTests).
/// </summary>
public sealed class CollaborationApiTests : IDisposable
{
    private readonly string _dbPath;
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _ivan;
    private readonly Guid _ivanId;

    public CollaborationApiTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), "payflow-collab-" + Guid.NewGuid().ToString("N") + ".db");
        _factory = PayflowTestApp.CreateFactory(_dbPath).Factory;
        _ivan = PayflowTestApp.AuthenticatedClient(_factory, PayflowTestApp.LoginAsync(_factory, "CODE_IVAN").GetAwaiter().GetResult());
        _ivanId = _ivan.GetFromJsonAsync<SessionInfo>("/api/session").GetAwaiter().GetResult().UserId!.Value;
    }

    public void Dispose()
    {
        _factory.Dispose();
        _ivan.Dispose();
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }

    private static string S(Guid g) => g.ToString();

    private Guid PetrovId()
    {
        using var client = PayflowTestApp.AuthenticatedClient(_factory, PayflowTestApp.LoginAsync(_factory, "CODE_PETROV").GetAwaiter().GetResult());
        return client.GetFromJsonAsync<SessionInfo>("/api/session").GetAwaiter().GetResult().UserId!.Value;
    }

    private HttpClient PetrovClient() => PayflowTestApp.AuthenticatedClient(_factory, PayflowTestApp.LoginAsync(_factory, "CODE_PETROV").GetAwaiter().GetResult());

    private Guid UserId(string code)
    {
        using var client = PayflowTestApp.AuthenticatedClient(_factory, PayflowTestApp.LoginAsync(_factory, code).GetAwaiter().GetResult());
        return client.GetFromJsonAsync<SessionInfo>("/api/session").GetAwaiter().GetResult().UserId!.Value;
    }

    private static async Task<HttpResponseMessage> PostRequest(HttpClient client, Guid toUserId)
    {
        return await client.PostAsJsonAsync("/api/friends/request", new AddFriendPayload { ToUserId = toUserId });
    }

    private static async Task<FriendsResponse> GetFriends(HttpClient client)
    {
        return (await client.GetFromJsonAsync<FriendsResponse>("/api/friends"))!;
    }

    [Fact]
    public async Task FriendRequest_Accept_BothSidesSeeFriendship()
    {
        var petrov = PetrovId();
        var r1 = await PostRequest(_ivan, petrov);
        Assert.Equal(HttpStatusCode.OK, r1.StatusCode);

        var ivanFriends = await GetFriends(_ivan);
        Assert.Single(ivanFriends.Outgoing);
        Assert.Empty(ivanFriends.Friends);

        using var petrovClient = PetrovClient();
        var incoming = (await GetFriends(petrovClient)).Incoming;
        Assert.Single(incoming);
        Assert.Equal(ivanFriends.Outgoing[0].FromUserId, incoming[0].FromUserId);

        var accept = await petrovClient.PostAsync("/api/friends/" + ivanFriends.Outgoing[0].FromUserId + "/accept", null);
        Assert.Equal(HttpStatusCode.OK, accept.StatusCode);
        var pList = await GetFriends(petrovClient);
        Assert.Single(pList.Friends);
        Assert.Empty(pList.Incoming);
        Assert.Empty(pList.Outgoing);

        var iList = await GetFriends(_ivan);
        Assert.Single(iList.Friends);
        Assert.Empty(iList.Outgoing);
    }

    [Fact]
    public async Task FriendRequest_Rejects_Self_Duplicate_ReopenDeclined()
    {
        var petrov = PetrovId();

        var self = await PostRequest(_ivan, _ivanId);
        Assert.Equal(HttpStatusCode.BadRequest, self.StatusCode);

        var first = await PostRequest(_ivan, petrov);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var dup = await PostRequest(_ivan, petrov);
        Assert.Equal(HttpStatusCode.BadRequest, dup.StatusCode);

        using var petrovClient = PetrovClient();
        var incomingId = (await GetFriends(petrovClient)).Incoming[0].FromUserId;
        await petrovClient.PostAsync("/api/friends/" + incomingId + "/decline", null);

        var reopened = await PostRequest(_ivan, petrov);
        Assert.Equal(HttpStatusCode.OK, reopened.StatusCode);
        Assert.Equal("pending", (await GetFriends(_ivan)).Outgoing[0].Status);
    }

    [Fact]
    public async Task Accept_NotFound_And_Remove()
    {
        var petrov = PetrovId();
        var bogus = await _ivan.PostAsync("/api/friends/" + S(petrov) + "/accept", null);
        Assert.Equal(HttpStatusCode.NotFound, bogus.StatusCode);

        using var petrovClient = PetrovClient();
        await PostRequest(_ivan, petrov);
        await petrovClient.PostAsync("/api/friends/" + S(_ivanId) + "/accept", null);

        var removed = await _ivan.DeleteAsync("/api/friends/" + S(petrov));
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
        Assert.Empty((await GetFriends(_ivan)).Friends);
        Assert.Empty((await GetFriends(petrovClient)).Friends);
    }

    [Fact]
    public async Task FriendsEndpoints_RequireAuthentication()
    {
        var anon = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/friends")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsJsonAsync("/api/friends/request", new AddFriendPayload { ToUserId = Guid.NewGuid() })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/users?q=Иван")).StatusCode);
    }

    [Fact]
    public async Task SearchUsers_FindsAcceptedFriend_NotUnknown_EmptyQueryEmpty()
    {
        var petrov = PetrovId();
        await PostRequest(_ivan, petrov);
        using var pc = PetrovClient();
        await pc.PostAsync("/api/friends/" + S(_ivanId) + "/accept", null);

        var found = await _ivan.GetFromJsonAsync<List<UserSearchDto>>("/api/users?q=Петро");
        var foundIds = found == null ? "null" : string.Join(",", found.Select(u => u.UserId + ":" + u.DisplayName));
        Console.WriteLine("DIAG found_count=" + (found?.Count ?? -1) + " ids=" + foundIds + " petrov=" + petrov);
        Assert.NotNull(found);
        Assert.Contains(found, u => u.UserId == petrov);

        var unknown = await _ivan.GetFromJsonAsync<List<UserSearchDto>>("/api/users?q=Нектоуникальныйфф");
        Assert.Empty(unknown);

        Assert.Empty(await _ivan.GetFromJsonAsync<List<UserSearchDto>>("/api/users?q="));
        Assert.Empty(await _ivan.GetFromJsonAsync<List<UserSearchDto>>("/api/users"));
    }

    /// <summary>Сценарий «пригласить зарегистрироваться и добавить в друзья»:
    /// поиск находит ещё не друга (по имени), а после запроса+принятия он в друзьях.</summary>
    [Fact]
    public async Task SearchUsers_FindsRegisteredNonFriend_ByDisplayName()
    {
        var testA = UserId("CODE_USER_A");

        var found = await _ivan.GetFromJsonAsync<List<UserSearchDto>>("/api/users?q=Тест%20А");
        Assert.NotNull(found);
        Assert.Contains(found, u => u.UserId == testA);

        Assert.DoesNotContain((await GetFriends(_ivan)).Friends, f => f.OtherUserId == testA);

        Assert.Equal(HttpStatusCode.OK, (await PostRequest(_ivan, testA)).StatusCode);

        using var aClient = PetrovClientLike("CODE_USER_A");
        Assert.Single((await GetFriends(aClient)).Incoming);
        Assert.Equal(HttpStatusCode.OK, (await aClient.PostAsync("/api/friends/" + S(_ivanId) + "/accept", null)).StatusCode);

        Assert.Contains((await GetFriends(_ivan)).Friends, f => f.OtherUserId == testA);
        Assert.Contains((await GetFriends(aClient)).Friends, f => f.OtherUserId == _ivanId);
    }

    private HttpClient PetrovClientLike(string code) =>
        PayflowTestApp.AuthenticatedClient(_factory, PayflowTestApp.LoginAsync(_factory, code).GetAwaiter().GetResult());

    /// <summary>Поиск нечувствителен к регистру, включая кириллицу (SQLite LOWER/LIKE
    /// регистронезависимы только для ASCII — сравнение делается в памяти).</summary>
    [Fact]
    public async Task SearchUsers_CaseInsensitive_Cyrillic()
    {
        var petrov = PetrovId();
        var userA = UserId("CODE_USER_A"); // регистрируем, иначе пользователя нет в БД

        var lower = await _ivan.GetFromJsonAsync<List<UserSearchDto>>("/api/users?q=пЕТИНОВ");
        Assert.NotNull(lower);
        Assert.Contains(lower, u => u.UserId == petrov);

        var upper = await _ivan.GetFromJsonAsync<List<UserSearchDto>>("/api/users?q=ПЕТРО");
        Assert.NotNull(upper);
        Assert.Contains(upper, u => u.UserId == petrov);

        var mixed = await _ivan.GetFromJsonAsync<List<UserSearchDto>>("/api/users?q=тЕСТ%20а");
        Assert.NotNull(mixed);
        Assert.Contains(mixed, u => u.UserId == userA);
    }

    /// <summary>Запрос дружбы по тексту имени без учёта регистра.</summary>
    [Fact]
    public async Task FriendRequestByText_CaseInsensitive()
    {
        var petrov = PetrovId();

        var r = await _ivan.PostAsJsonAsync("/api/friends/request", new AddFriendPayload { Email = "пЕТРО Петинов" });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);

        Assert.Contains((await GetFriends(_ivan)).Outgoing, o => o.ToUserId == petrov);
    }

    /// <summary>Шаринг по имени без учёта регистра (поле payload — email, сопоставляется с именем).</summary>
    [Fact]
    public async Task ShareEvent_ByDisplayName_CaseInsensitive()
    {
        var petrov = PetrovId(); // регистрируем до шаринга, иначе пользователя нет в БД

        var cr = await _ivan.PostAsJsonAsync("/api/events", new { name = "Шаринг без регистра" });
        Assert.Equal(HttpStatusCode.Created, cr.StatusCode);
        var evId = System.Text.Json.JsonDocument.Parse(await cr.Content.ReadAsStringAsync())
            .RootElement.GetProperty("id").GetString();

        var share = await _ivan.PostAsJsonAsync("/api/events/" + evId + "/share",
            new { email = "пЕТРО Петинов", role = "editor" });
        Assert.Equal(HttpStatusCode.OK, share.StatusCode);

        var members = await _ivan.GetFromJsonAsync<List<EventMemberDto>>("/api/events/" + evId + "/members");
        Assert.NotNull(members);
        Assert.Contains(members, m => m.UserId == petrov && m.Pending);
    }

    /// <summary>Исходящие запросы показывают имя целевого пользователя; «Отменить» убирает
    /// запрос у обеих сторон и позволяет отправить его заново.</summary>
    [Fact]
    public async Task OutgoingRequests_ShowTargetName_AndCancel()
    {
        var petrov = PetrovId();
        Assert.Equal(HttpStatusCode.OK, (await PostRequest(_ivan, petrov)).StatusCode);

        var outgoing = (await GetFriends(_ivan)).Outgoing;
        Assert.Single(outgoing);
        Assert.Equal(petrov, outgoing[0].ToUserId);
        Assert.Equal("Петро Петинов", outgoing[0].ToDisplayName);

        using var petrovClient = PetrovClientLike("CODE_PETROV");
        Assert.Single((await GetFriends(petrovClient)).Incoming);

        var cancel = await _ivan.DeleteAsync("/api/friends/request/" + S(petrov));
        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        Assert.Empty((await GetFriends(_ivan)).Outgoing);
        Assert.Empty((await GetFriends(petrovClient)).Incoming);

        Assert.Equal(HttpStatusCode.OK, (await PostRequest(_ivan, petrov)).StatusCode);
    }

    /// <summary>Отмена без исходящего запроса — 404; принятая дружба отменой не удаляется.</summary>
    [Fact]
    public async Task CancelRequest_NotFound_WhenNoPending_AndKeepsFriendship()
    {
        var petrov = PetrovId();
        Assert.Equal(HttpStatusCode.NotFound, (await _ivan.DeleteAsync("/api/friends/request/" + S(petrov))).StatusCode);

        await PostRequest(_ivan, petrov);
        using var petrovClient = PetrovClientLike("CODE_PETROV");
        Assert.Equal(HttpStatusCode.OK, (await petrovClient.PostAsync("/api/friends/" + S(_ivanId) + "/accept", null)).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await _ivan.DeleteAsync("/api/friends/request/" + S(petrov))).StatusCode);
        Assert.Single((await GetFriends(_ivan)).Friends);
    }

    /// <summary>Email сохраняется при входе, доступен в поиске (без учёта регистра)
    /// и подходит для запроса дружбы и шаринга.</summary>
    [Fact]
    public async Task Email_StoredOnLogin_Searchable_AndUsable()
    {
        var petrov = PetrovId();

        var byEmail = await _ivan.GetFromJsonAsync<List<UserSearchDto>>("/api/users?q=Petrov@Example.COM");
        Assert.NotNull(byEmail);
        var hit = byEmail.First(u => u.UserId == petrov);
        Assert.Equal("petrov@example.com", hit.Email);

        Assert.Equal(HttpStatusCode.OK, (await _ivan.PostAsJsonAsync("/api/friends/request",
            new AddFriendPayload { Email = "PETROV@example.com" })).StatusCode);

        var cr = await _ivan.PostAsJsonAsync("/api/events", new { name = "Шаринг по email" });
        Assert.Equal(HttpStatusCode.Created, cr.StatusCode);
        var evId = System.Text.Json.JsonDocument.Parse(await cr.Content.ReadAsStringAsync())
            .RootElement.GetProperty("id").GetString();

        var share = await _ivan.PostAsJsonAsync("/api/events/" + evId + "/share",
            new { email = "Petrov@Example.com", role = "editor" });
        Assert.Equal(HttpStatusCode.OK, share.StatusCode);
    }

    // ---------- Привязка друга как участника + приглашение ----------

    private async Task<Guid> CreateEventAsync(string name)
    {
        var cr = await _ivan.PostAsJsonAsync("/api/events", new { name = name });
        Assert.Equal(HttpStatusCode.Created, cr.StatusCode);
        return Guid.Parse(System.Text.Json.JsonDocument.Parse(await cr.Content.ReadAsStringAsync())
            .RootElement.GetProperty("id").GetString()!);
    }

    /// <summary>Сделать пользователя другом: запрос от Ивана + принятие второй стороной.</summary>
    private async Task MakeFriendsAsync(HttpClient otherClient, Guid otherUserId)
    {
        Assert.Equal(HttpStatusCode.OK, (await PostRequest(_ivan, otherUserId)).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await otherClient.PostAsync("/api/friends/" + S(_ivanId) + "/accept", null)).StatusCode);
    }

    private sealed record PRow(Guid Id, string Name, long PaidAmount, bool NoShare, string Role, Guid? UserId);

    private static async Task<List<PRow>> ParticipantsAsync(HttpClient client, Guid eventId)
    {
        var resp = await client.GetAsync($"/api/events/{eventId}/participants");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var rows = new List<PRow>();
        foreach (var el in doc.RootElement.GetProperty("participants").EnumerateArray())
        {
            Guid? userId = el.TryGetProperty("userId", out var u) && u.ValueKind == System.Text.Json.JsonValueKind.String
                ? u.GetGuid()
                : null;
            rows.Add(new PRow(
                el.GetProperty("id").GetGuid(),
                el.GetProperty("name").GetString() ?? "",
                el.GetProperty("paidAmount").GetInt64(),
                el.GetProperty("noShare").GetBoolean(),
                el.GetProperty("role").GetString() ?? "",
                userId));
        }
        return rows;
    }

    /// <summary>Друг, добавленный в мероприятие: строка участника у добавившего сразу
    /// (с привязкой и суммой), пользователю — приглашение; до accept мероприятие не видно.</summary>
    [Fact]
    public async Task AddFriendAsParticipant_LinkedRowAndInvite()
    {
        var petrov = PetrovId();
        using var petrovClient = PetrovClientLike("CODE_PETROV");
        await MakeFriendsAsync(petrovClient, petrov);

        var ev = await CreateEventAsync("Скидывание в кафе");

        var add = await _ivan.PostAsJsonAsync($"/api/events/{ev}/participants", new
        {
            name = "Петро Петинов",
            paidAmount = 500,
            noShare = false,
            role = "participant",
            userId = petrov,
            inviteRole = "editor",
        });
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);

        using var body = System.Text.Json.JsonDocument.Parse(await add.Content.ReadAsStringAsync());
        Assert.True(body.RootElement.GetProperty("invited").GetBoolean());
        Assert.Equal(petrov.ToString(), body.RootElement.GetProperty("userId").GetString());
        Assert.Equal("Петро Петинов", body.RootElement.GetProperty("name").GetString());

        var mine = await ParticipantsAsync(_ivan, ev);
        var linked = mine.First(p => p.UserId == petrov);
        Assert.Equal(500, linked.PaidAmount);
        Assert.Equal("Петро Петинов", linked.Name);

        // Приглашение висит у Петрова, но само мероприятие ему ещё не видно.
        var pending = await petrovClient.GetStringAsync("/api/events/mine/pending");
        Assert.Contains(ev.ToString(), pending);
        Assert.Equal(HttpStatusCode.NotFound, (await petrovClient.GetAsync($"/api/events/{ev}")).StatusCode);

        // Принял → видит мероприятие.
        Assert.Equal(HttpStatusCode.OK, (await petrovClient.PostAsync($"/api/events/{ev}/share/accept", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await petrovClient.GetAsync($"/api/events/{ev}")).StatusCode);
    }

    /// <summary>Отклонение приглашения: доступа нет, но в мероприятии добавившего
    /// participant остаётся (его выбор не меняет наш список).</summary>
    [Fact]
    public async Task DeclineInvite_KeepsParticipantInOwnerEvent()
    {
        var petrov = PetrovId();
        using var petrovClient = PetrovClientLike("CODE_PETROV");
        await MakeFriendsAsync(petrovClient, petrov);

        var ev = await CreateEventAsync("Вечеринка");

        var add = await _ivan.PostAsJsonAsync($"/api/events/{ev}/participants", new
        {
            name = "Петро Петинов", paidAmount = 0, role = "participant",
            userId = petrov, inviteRole = "viewer",
        });
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await petrovClient.PostAsync($"/api/events/{ev}/share/decline", null)).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await petrovClient.GetAsync($"/api/events/{ev}")).StatusCode);
        Assert.DoesNotContain(ev.ToString(), await petrovClient.GetStringAsync("/api/events/mine/pending"));

        var mine = await ParticipantsAsync(_ivan, ev);
        Assert.Contains(mine, p => p.UserId == petrov);
    }

    /// <summary>Привязку можно только другу (или члену мероприятия); повторная
    /// привязка того же пользователя — 400, дубль строки не создаётся.</summary>
    [Fact]
    public async Task LinkedParticipant_RequiresFriend_NoDuplicates()
    {
        var petrov = PetrovId();
        using var petrovClient = PetrovClientLike("CODE_PETROV");
        await MakeFriendsAsync(petrovClient, petrov);

        var stranger = UserId("CODE_USER_C");
        var ev = await CreateEventAsync("Только для друзей");

        var notFriend = await _ivan.PostAsJsonAsync($"/api/events/{ev}/participants", new
        {
            name = "Тест В", paidAmount = 0, role = "participant", userId = stranger,
        });
        Assert.Equal(HttpStatusCode.BadRequest, notFriend.StatusCode);

        var add = await _ivan.PostAsJsonAsync($"/api/events/{ev}/participants", new
        {
            name = "Петро Петинов", paidAmount = 100, role = "participant", userId = petrov,
        });
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);

        var dup = await _ivan.PostAsJsonAsync($"/api/events/{ev}/participants", new
        {
            name = "Петро Петинов", paidAmount = 0, role = "participant", userId = petrov,
        });
        Assert.Equal(HttpStatusCode.BadRequest, dup.StatusCode);

        var mine = await ParticipantsAsync(_ivan, ev);
        Assert.Single(mine, p => p.UserId == petrov);
    }

    /// <summary>Уже принятое членству приглашение не нужно: invited=false,
    /// строка участника при этом всё равно создаётся. Доступ выдаётся сразу
    /// (POST /members), поэтому автоматической строки от accept нет.</summary>
    [Fact]
    public async Task AddFriendAsParticipant_MemberAlreadyHasAccess_NoInvite()
    {
        var petrov = PetrovId();
        using var petrovClient = PetrovClientLike("CODE_PETROV");
        await MakeFriendsAsync(petrovClient, petrov);

        var ev = await CreateEventAsync("Мероприятие с доступом");

        // Доступ выдан немедленно (панель «Друзья» → «+участник»), приглашения нет.
        Assert.Equal(HttpStatusCode.OK, (await _ivan.PostAsJsonAsync($"/api/events/{ev}/members",
            new { userId = petrov, role = "editor" })).StatusCode);

        var add = await _ivan.PostAsJsonAsync($"/api/events/{ev}/participants", new
        {
            name = "Петро Петинов", paidAmount = 250, role = "participant", userId = petrov,
        });
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);

        using var body = System.Text.Json.JsonDocument.Parse(await add.Content.ReadAsStringAsync());
        Assert.False(body.RootElement.GetProperty("invited").GetBoolean());
        Assert.Equal(petrov.ToString(), body.RootElement.GetProperty("userId").GetString());
        Assert.Contains(await ParticipantsAsync(_ivan, ev), p => p.UserId == petrov && p.PaidAmount == 250);
    }

    // ---------- Хозяин / гость: своя строка, своя роль, «Добавить себя» ----------

    private sealed record ERow(Guid Id, string Name, string MyRole);

    private static async Task<List<ERow>> EventsAsync(HttpClient client)
    {
        var resp = await client.GetAsync("/api/events");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var rows = new List<ERow>();
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            rows.Add(new ERow(
                el.GetProperty("id").GetGuid(),
                el.GetProperty("name").GetString() ?? "",
                el.TryGetProperty("myRole", out var r) ? (r.GetString() ?? "") : ""));
        }
        return rows;
    }

    /// <summary>Автор мероприятия уже в списке (строка создаётся автоматически
    /// при создании), поэтому ручное «добавить себя» — дубль (400); приглашение
    /// себе не отправляется; свой взнос вносят через PATCH.</summary>
    [Fact]
    public async Task AddSelf_AsParticipant_NoSelfInvite_NoDuplicates()
    {
        var ev = await CreateEventAsync("Своё мероприятие");

        // Автор уже в списке (строка создаётся при создании мероприятия),
        // поэтому ручное «добавить себя» — дубль.
        var dup = await _ivan.PostAsJsonAsync($"/api/events/{ev}/participants", new
        {
            name = "Иван Иванов", paidAmount = 0, role = "participant", userId = _ivanId,
        });
        Assert.Equal(HttpStatusCode.BadRequest, dup.StatusCode);

        // Себе приглашение не нужно: список ожидающих пуст.
        using var pending = System.Text.Json.JsonDocument.Parse(await _ivan.GetStringAsync("/api/events/mine/pending"));
        Assert.Equal(0, pending.RootElement.GetArrayLength());

        var row = Assert.Single(await ParticipantsAsync(_ivan, ev), p => p.UserId == _ivanId);
        // Имя — снимок из профиля, а не текст из запроса.
        Assert.Equal("Иван Иванов", row.Name);
        Assert.Equal(0, row.PaidAmount);

        // Свой взнос автор вносит через «Изменить» (PATCH), а не повторным добавлением.
        var patch = await _ivan.PatchAsJsonAsync($"/api/events/{ev}/participants/{row.Id}", new
        {
            name = "Иван Иванов", paidAmount = 700, noShare = false, role = "participant",
        });
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);

        Assert.Single(await ParticipantsAsync(_ivan, ev), p => p.UserId == _ivanId && p.PaidAmount == 700);
    }

    /// <summary>Список мероприятий отдаёт мою роль: owner — своё, editor/viewer — гостевое.</summary>
    [Fact]
    public async Task EventList_CarriesMyRole_OwnerAndGuest()
    {
        var petrov = PetrovId();
        var ev = await CreateEventAsync("Общий расчёт");

        Assert.Equal("owner", (await EventsAsync(_ivan)).First(e => e.Id == ev).MyRole);

        Assert.Equal(HttpStatusCode.OK, (await _ivan.PostAsJsonAsync($"/api/events/{ev}/share",
            new { email = "petrov@example.com", role = "editor" })).StatusCode);

        using var petrovClient = PetrovClientLike("CODE_PETROV");
        Assert.Equal(HttpStatusCode.OK, (await petrovClient.PostAsync($"/api/events/{ev}/share/accept", null)).StatusCode);

        // До принятия гостевого мероприятия в списке нет; после — есть, с ролью editor.
        Assert.Equal("editor", (await EventsAsync(petrovClient)).First(e => e.Id == ev).MyRole);
    }

    /// <summary>Ответ со участниками несёт id владельца и id просмотревшего —
    /// каждый зритель/гость может отметить свою строку.</summary>
    [Fact]
    public async Task Participants_Response_CarriesOwnerAndViewerId()
    {
        var ev = await CreateEventAsync("Расчёт с гостем");

        using var ownerResp = await _ivan.GetAsync($"/api/events/{ev}/participants");
        Assert.Equal(HttpStatusCode.OK, ownerResp.StatusCode);
        using var ownerDoc = System.Text.Json.JsonDocument.Parse(await ownerResp.Content.ReadAsStringAsync());
        Assert.Equal(_ivanId.ToString(), ownerDoc.RootElement.GetProperty("event").GetProperty("ownerUserId").GetString());
        Assert.Equal(_ivanId.ToString(), ownerDoc.RootElement.GetProperty("myUserId").GetString());

        var petrov = PetrovId();
        Assert.Equal(HttpStatusCode.OK, (await _ivan.PostAsJsonAsync($"/api/events/{ev}/share",
            new { email = "petrov@example.com", role = "viewer" })).StatusCode);
        using var petrovClient = PetrovClientLike("CODE_PETROV");
        Assert.Equal(HttpStatusCode.OK, (await petrovClient.PostAsync($"/api/events/{ev}/share/accept", null)).StatusCode);

        using var guestResp = await petrovClient.GetAsync($"/api/events/{ev}/participants");
        Assert.Equal(HttpStatusCode.OK, guestResp.StatusCode);
        using var guestDoc = System.Text.Json.JsonDocument.Parse(await guestResp.Content.ReadAsStringAsync());
        Assert.Equal(_ivanId.ToString(), guestDoc.RootElement.GetProperty("event").GetProperty("ownerUserId").GetString());
        Assert.Equal(petrov.ToString(), guestDoc.RootElement.GetProperty("myUserId").GetString());
    }

    /// <summary>Принявший приглашение сам появляется в списке участников:
    /// строка с суммой 0 и именем из профиля (доступ по ссылке ≠ ручное добавление).</summary>
    [Fact]
    public async Task AcceptShare_CreatesParticipantRowAutomatically()
    {
        var petrov = PetrovId();
        var ev = await CreateEventAsync("Расчёт по ссылке");

        Assert.Equal(HttpStatusCode.OK, (await _ivan.PostAsJsonAsync($"/api/events/{ev}/share",
            new { email = "petrov@example.com", role = "viewer" })).StatusCode);

        using var petrovClient = PetrovClientLike("CODE_PETROV");
        Assert.Equal(HttpStatusCode.OK, (await petrovClient.PostAsync($"/api/events/{ev}/share/accept", null)).StatusCode);

        var row = Assert.Single(await ParticipantsAsync(_ivan, ev), p => p.UserId == petrov);
        Assert.Equal("Петро Петинов", row.Name);
        Assert.Equal(0, row.PaidAmount);
        Assert.False(row.NoShare);
    }

    /// <summary>Если гостя уже добавили участником с суммой — accept не создаёт
    /// дубликат и не затирает сумму.</summary>
    [Fact]
    public async Task AcceptShare_DoesNotDuplicateExistingParticipantRow()
    {
        var petrov = PetrovId();
        using var petrovClient = PetrovClientLike("CODE_PETROV");
        await MakeFriendsAsync(petrovClient, petrov);

        var ev = await CreateEventAsync("Сумма сохраняется");
        var add = await _ivan.PostAsJsonAsync($"/api/events/{ev}/participants", new
        {
            name = "Петро Петинов", paidAmount = 400, role = "participant", userId = petrov, inviteRole = "viewer",
        });
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await petrovClient.PostAsync($"/api/events/{ev}/share/accept", null)).StatusCode);

        var row = Assert.Single(await ParticipantsAsync(_ivan, ev), p => p.UserId == petrov);
        Assert.Equal(400, row.PaidAmount);
    }

    /// <summary>Создание мероприятия сразу добавляет автора участником
    /// (сумма 0, имя — снимок профиля) и отвечает myRole=owner: у EventDto
    /// по умолчанию viewer, и фронт подписывал только что созданное
    /// мероприятие как «участник».</summary>
    [Fact]
    public async Task CreateEvent_AutoAddsAuthor_AsParticipant()
    {
        var cr = await _ivan.PostAsJsonAsync("/api/events", new { name = "Новый расчёт" });
        Assert.Equal(HttpStatusCode.Created, cr.StatusCode);

        using var body = System.Text.Json.JsonDocument.Parse(await cr.Content.ReadAsStringAsync());
        Assert.Equal("owner", body.RootElement.GetProperty("myRole").GetString());
        Assert.Equal(1, body.RootElement.GetProperty("participantCount").GetInt32());

        var ev = Guid.Parse(body.RootElement.GetProperty("id").GetString()!);
        var row = Assert.Single(await ParticipantsAsync(_ivan, ev), p => p.UserId == _ivanId);
        Assert.Equal(0, row.PaidAmount);
        Assert.False(row.NoShare);
        Assert.Equal("Иван Иванов", row.Name);
    }

    /// <summary>Переименование отвечает myRole=owner и текущим счётчиком
    /// участников — иначе список мероприятий показывал своё мероприятие
    /// как «участник» после переименования.</summary>
    [Fact]
    public async Task Rename_KeepsOwnerRoleAndCount()
    {
        var ev = await CreateEventAsync("Старое имя");
        var rn = await _ivan.PatchAsJsonAsync($"/api/events/{ev}", new { name = "Новое имя" });
        Assert.Equal(HttpStatusCode.OK, rn.StatusCode);

        using var body = System.Text.Json.JsonDocument.Parse(await rn.Content.ReadAsStringAsync());
        Assert.Equal("Новое имя", body.RootElement.GetProperty("name").GetString());
        Assert.Equal("owner", body.RootElement.GetProperty("myRole").GetString());
        Assert.Equal(1, body.RootElement.GetProperty("participantCount").GetInt32());
    }

    private sealed record InvEvent(Guid Id, string Name, string MyRole);

    private async Task<List<InvEvent>> InvitableAsync(Guid userId)
    {
        var resp = await _ivan.GetAsync($"/api/events/invitable?userId=" + S(userId));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return (await resp.Content.ReadFromJsonAsync<List<InvEvent>>(TestJson.Options))!;
    }

    /// <summary>Окно «Пригласить на мероприятие»: в списке только мероприятия, где
    /// у друга ещё нет строки участника; у меня — роль owner.</summary>
    [Fact]
    public async Task Invitable_ExcludesEventsWhereFriendAlreadyParticipant()
    {
        var petrov = PetrovClient();
        var petrovId = PetrovId();
        await MakeFriendsAsync(petrov, petrovId);

        var withFriend = await CreateEventAsync("С другом");
        var withoutFriend = await CreateEventAsync("Без друга");

        var add = await _ivan.PostAsJsonAsync($"/api/events/{withFriend}/participants", new
        {
            name = "Петро Петинов", paidAmount = 0, noShare = false, role = "participant",
            userId = petrovId, inviteRole = "viewer",
        });
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);

        var list = await InvitableAsync(petrovId);
        Assert.DoesNotContain(list, e => e.Id == withFriend);
        Assert.Contains(list, e => e.Id == withoutFriend && e.MyRole == "owner");
    }

    /// <summary>Чужое мероприятие с ролью editor попадает в список (состав я могу
    /// менять), с ролью viewer — нет. Цель приглашения — третий пользователь:
    /// владелец мероприятия всегда уже участник, поэтому Петро как цель
    /// в список не попадает (проверяется в первом тесте).</summary>
    [Fact]
    public async Task Invitable_IncludesEditorEvents_ExcludesViewerEvents()
    {
        var petrov = PetrovClient();
        var userAId = UserId("CODE_USER_A");

        var editorCreated = await petrov.PostAsJsonAsync("/api/events", new { name = "Чужое с редактором" });
        var editorId = Guid.Parse(System.Text.Json.JsonDocument.Parse(await editorCreated.Content.ReadAsStringAsync())
            .RootElement.GetProperty("id").GetString()!);
        var viewerCreated = await petrov.PostAsJsonAsync("/api/events", new { name = "Чужое зрителем" });
        var viewerId = Guid.Parse(System.Text.Json.JsonDocument.Parse(await viewerCreated.Content.ReadAsStringAsync())
            .RootElement.GetProperty("id").GetString()!);

        Assert.Equal(HttpStatusCode.OK, (await petrov.PostAsJsonAsync($"/api/events/{editorId}/share",
            new { email = "ivan@example.com", role = "editor" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await petrov.PostAsJsonAsync($"/api/events/{viewerId}/share",
            new { email = "ivan@example.com", role = "viewer" })).StatusCode);

        // Иван принимает оба приглашения: мероприятия появляются в его списке,
        // но состав менять можно только у редакторского.
        Assert.Equal(HttpStatusCode.OK, (await _ivan.PostAsync($"/api/events/{editorId}/share/accept", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _ivan.PostAsync($"/api/events/{viewerId}/share/accept", null)).StatusCode);

        var list = await InvitableAsync(userAId);
        Assert.Contains(list, e => e.Id == editorId && e.MyRole == "editor");
        Assert.DoesNotContain(list, e => e.Id == viewerId);
    }

    /// <summary>Без userId — 400 (кого приглашать?), без входа — 401.</summary>
    [Fact]
    public async Task Invitable_RequiresUserIdAndSession()
    {
        var noUser = await _ivan.GetAsync("/api/events/invitable");
        Assert.Equal(HttpStatusCode.BadRequest, noUser.StatusCode);

        var anon = _factory.CreateClient();
        var noSession = await anon.GetAsync("/api/events/invitable?userId=" + S(PetrovId()));
        Assert.Equal(HttpStatusCode.Unauthorized, noSession.StatusCode);
    }

    /// <summary>После accept строка уже есть: повторное «добавить» того же
    /// пользователя — 400 (дубль запрещён), сумму меняют через PATCH.</summary>
    [Fact]
    public async Task AfterAccept_RepeatAddIsDuplicate()
    {
        var petrov = PetrovId();
        var ev = await CreateEventAsync("Повторное добавление");

        Assert.Equal(HttpStatusCode.OK, (await _ivan.PostAsJsonAsync($"/api/events/{ev}/share",
            new { email = "petrov@example.com", role = "viewer" })).StatusCode);
        using var petrovClient = PetrovClientLike("CODE_PETROV");
        Assert.Equal(HttpStatusCode.OK, (await petrovClient.PostAsync($"/api/events/{ev}/share/accept", null)).StatusCode);

        var dup = await _ivan.PostAsJsonAsync($"/api/events/{ev}/participants", new
        {
            name = "Петро Петинов", paidAmount = 250, role = "participant", userId = petrov,
        });
        Assert.Equal(HttpStatusCode.BadRequest, dup.StatusCode);

        var mine = await ParticipantsAsync(_ivan, ev);
        Assert.Single(mine, p => p.UserId == petrov && p.PaidAmount == 0);
    }
}
