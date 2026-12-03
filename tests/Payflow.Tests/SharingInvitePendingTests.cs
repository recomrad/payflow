using System.Net;
using System.Text.Json;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Payflow.Api.Models;
using Payflow.Api.Services;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Payflow.Tests;

/// <summary>Фаза 5 (pending): приглашение по email создаёт строку-приглашение (Pending), которая НЕ даёт видимость мероприятия, пока target не принял; accept выдаёт доступ; decline удаляет приглашение и не выгоняет действующего члена.</summary>
public sealed class SharingInvitePendingTests : IDisposable
{
    private readonly WebApplicationFactory<Program> _factory;

    public SharingInvitePendingTests()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), "pf_inv_pending_" + Guid.NewGuid() + ".db");
        _factory = PayflowTestApp.CreateFactory(dbPath).Factory;
    }

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Invite_Pending_HidesEvent_Accept_Grants_Decline_Removes()
    {
        var ivanS = await PayflowTestApp.LoginAsync(_factory, "CODE_IVAN");
        var petrovS = await PayflowTestApp.LoginAsync(_factory, "CODE_PETROV");
        var ivan = PayflowTestApp.AuthenticatedClient(_factory, ivanS);
        var petrov = PayflowTestApp.AuthenticatedClient(_factory, petrovS);

        var u1 = (await ivan.GetFromJsonAsync<SessionInfo>("/api/session"))!;
        var u2 = (await petrov.GetFromJsonAsync<SessionInfo>("/api/session"))!;
        Assert.NotNull(u2);

        var ivanEvents = JsonDocument.Parse((await (await ivan.GetAsync("/api/events")).Content.ReadAsStringAsync())).RootElement;
        var ivanEventId = ivanEvents[0].GetProperty("id").GetString()!;

        // 1) Владелец приглашает Петра (строка pending, роль viewer).
        var share = await ivan.PostAsJsonAsync($"/api/events/{ivanEventId}/share", new { email = u2.UserId.ToString(), role = "viewer" });
        Assert.Equal(HttpStatusCode.OK, share.StatusCode);

        // 2) Пока pending: Пётр не видит мероприятие ни в списке, ни на странице (существование скрываем).
        var listPetrov = JsonDocument.Parse((await (await petrov.GetAsync("/api/events")).Content.ReadAsStringAsync())).RootElement;
        Assert.DoesNotContain(ivanEventId, listPetrov.EnumerateArray().Select(e => e.GetProperty("id").GetString()));
        Assert.Equal(HttpStatusCode.NotFound, (await petrov.GetAsync($"/api/events/{ivanEventId}")).StatusCode);

        // 3) mine/pending показывает приглашение только приглашённому (владелец — пусто).
        var petrovPending = await petrov.GetFromJsonAsync<JsonElement>("/api/events/mine/pending");
        var mine = petrovPending.ValueKind == JsonValueKind.Array ? petrovPending : petrovPending.GetProperty("items");
        Assert.Contains(mine.EnumerateArray(), x => x.GetProperty("id").GetString() == ivanEventId);
        var ivanPending = await ivan.GetFromJsonAsync<JsonElement>("/api/events/mine/pending");
        var mineOwner = ivanPending.ValueKind == JsonValueKind.Array ? ivanPending : ivanPending.GetProperty("items");
        Assert.Empty(mineOwner.EnumerateArray());

        // 4) accept → Пётр видит страницу (member-view).
        var accept = await petrov.PostAsync($"/api/events/{ivanEventId}/share/accept", null);
        Assert.Equal(HttpStatusCode.OK, accept.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await petrov.GetAsync($"/api/events/{ivanEventId}")).StatusCode);

        // 5) повторное приглашение + decline удаляет pending-строку и снова скрывает.
        await ivan.PostAsJsonAsync($"/api/events/{ivanEventId}/share", new { email = u2.UserId.ToString(), role = "viewer" });
        var decline = await petrov.PostAsync($"/api/events/{ivanEventId}/share/decline", null);
        Assert.Equal(HttpStatusCode.OK, decline.StatusCode);
        var pendingAfter = await petrov.GetFromJsonAsync<JsonElement>("/api/events/mine/pending");
        var afterArr = pendingAfter.ValueKind == JsonValueKind.Array ? pendingAfter : pendingAfter.GetProperty("items");
        Assert.DoesNotContain(ivanEventId, afterArr.EnumerateArray().Select(x => x.GetProperty("id").GetString()));
        Assert.Equal(HttpStatusCode.NotFound, (await petrov.GetAsync($"/api/events/{ivanEventId}")).StatusCode);

        // 6) действующего члена decline не выбивает (немедленная строка member остаётся видимой).
        await ivan.PostAsJsonAsync($"/api/events/{ivanEventId}/members", new { userId = u2.UserId, role = "viewer" });
        await petrov.PostAsync($"/api/events/{ivanEventId}/share/decline", null);
        Assert.Equal(HttpStatusCode.OK, (await petrov.GetAsync($"/api/events/{ivanEventId}")).StatusCode);
    }
}