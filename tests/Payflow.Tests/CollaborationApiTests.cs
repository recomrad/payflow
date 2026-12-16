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
}
