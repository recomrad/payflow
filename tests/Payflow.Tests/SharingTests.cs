using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Payflow.Tests;

/// <summary>Фаза 4: шаринг членов (string-body assert'ы — не зависим от формы обёртки массива).</summary>
public sealed class SharingTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    public SharingTests(WebApplicationFactory<Program> factory)
    {
        _factory = PayflowTestApp.CreateFactory(
            Path.Combine(Path.GetTempPath(), "payflow-sharing-" + Guid.NewGuid().ToString("N") + ".db")).Factory;
    }

    private HttpClient clientOf(string code) =>
        PayflowTestApp.AuthenticatedClient(_factory, PayflowTestApp.LoginAsync(_factory, code).GetAwaiter().GetResult());

    private static async Task<string> bodyOf(HttpClient c, string method, string path, HttpContent? content = null)
    {
        HttpResponseMessage r;
        if (method == "GET") r = await c.GetAsync(path);
        else if (method == "DELETE") r = await c.DeleteAsync(path);
        else r = await c.PostAsync(path, content!);
        var b = await r.Content.ReadAsStringAsync();
        System.IO.File.AppendAllText("/tmp/sharing-raw.txt", "[" + method + "] " + path + " => " + (int)r.StatusCode + " " + (b.Length > 200 ? b.Substring(0, 200) : b) + "\n");
        return (int)r.StatusCode + " " + b;
    }

    private static async Task<(string code, string body)> status(HttpClient c, string method, string path, HttpContent? content = null)
    {
        var b = await bodyOf(c, method, path, content);
        var space = b.IndexOf(' ');
        return (b.Substring(0, space), b.Substring(space + 1));
    }

    private static async Task<string> userIdOf(HttpClient c)
    {
        var (st, b) = await status(c, "GET", "/api/session");
        return JsonDocument.Parse(b).RootElement.GetProperty("userId").GetString()!;
    }

    private async Task<HttpClient> friendVia(HttpClient a, string bCode)
    {
        var b = clientOf(bCode);
        var bId = await userIdOf(b);
        var r = await a.PostAsJsonAsync("/api/friends/request", new { toUserId = bId });
        Assert.True(r.IsSuccessStatusCode, "friend-request: " + r.StatusCode + " " + await r.Content.ReadAsStringAsync());
        var aId = await userIdOf(a);
        var accept = await b.PostAsync("/api/friends/" + aId + "/accept", null);
        Assert.Equal(200, (int)accept.StatusCode);
        return b;
    }

    [Fact]
    public async Task Sharing_MemberCanSeeEvent_AndRevokeHides()
    {
        var owner = clientOf("CODE_USER_A");
        var member = await friendVia(owner, "CODE_USER_B");
        using var stranger = clientOf("CODE_USER_C");

        var cr = await owner.PostAsJsonAsync("/api/events", new { name = "Ш", defaultParticipantRole = "viewer" });
        Assert.True(cr.IsSuccessStatusCode, "create: " + cr.StatusCode);

        var gl = await owner.GetAsync("/api/events");
        var glb = await gl.Content.ReadAsStringAsync();
        var evId = JsonDocument.Parse(glb).RootElement.EnumerateArray().First(e => e.GetProperty("name").GetString() == "Ш").GetProperty("id").GetString()!;

        var mr = await owner.PostAsJsonAsync("/api/events/" + evId + "/members", new { userId = await userIdOf(member), role = "viewer" });
        Assert.True(mr.IsSuccessStatusCode, "add member: " + mr.StatusCode + " " + await mr.Content.ReadAsStringAsync());

        var (mbSt, mbBody) = await status(member, "GET", "/api/events/" + evId + "/members");
        Assert.True(mbSt == "200", "owner+viewer list: " + mbBody);
        Assert.True(mbBody.Contains("isOwner"), "members json lacks isOwner: "+mbBody);
        Assert.Contains("\"role\":\"viewer\"", mbBody);

        var (memEvSt, memEvBody) = await status(member, "GET", "/api/events");
        Assert.True(memEvSt == "200", "member events: " + memEvBody);
        Assert.True(memEvBody.Contains(evId), "member should list ev: "+memEvBody);

        var (strSt, strBody) = await status(stranger, "GET", "/api/events/" + evId + "/members");
        Assert.True(strSt == "404", "stranger members: " + strBody);
        var (strEvSt, strEvBody) = await status(stranger, "GET", "/api/events");
        Assert.Equal("200", strEvSt);
        Assert.False(strEvBody.Contains(evId), "stranger lists ev: "+strEvBody);

        var ownerId = await userIdOf(owner);
        var (selfSt, selfBody) = await status(owner, "DELETE", "/api/events/" + evId + "/members/" + ownerId);
        Assert.True(selfSt == "400", "self-revoke sole owner: " + selfBody);

        var memberId = await userIdOf(member);
        var (revSt, revBody) = await status(owner, "DELETE", "/api/events/" + evId + "/members/" + memberId);
        Assert.True(revSt == "204", "revoke: " + revBody);
        var (_, afterBody) = await status(member, "GET", "/api/events");
        Assert.False(afterBody.Contains(evId), "member still lists ev: "+afterBody);
    }

    [Fact]
    public async Task Sharing_NonMemberCannotAssignRole()
    {
        var owner = clientOf("CODE_USER_A");
        var member = await friendVia(owner, "CODE_USER_B");

        var cr = await owner.PostAsJsonAsync("/api/events", new { name = "S2" });
        Assert.True(cr.IsSuccessStatusCode, "create: " + cr.StatusCode);
        var gl = await owner.GetAsync("/api/events");
        var evId = JsonDocument.Parse(await gl.Content.ReadAsStringAsync()).RootElement.EnumerateArray().First(e => e.GetProperty("name").GetString() == "S2").GetProperty("id").GetString()!;

        var selfRole = await owner.PostAsJsonAsync("/api/events/" + evId + "/members", new { userId = await userIdOf(owner), role = "editor" });
        Assert.Equal(400, (int)selfRole.StatusCode);

        var assign = await owner.PostAsJsonAsync("/api/events/" + evId + "/members", new { userId = await userIdOf(member), role = "editor" });
        Assert.True(assign.IsSuccessStatusCode, "assign editor: " + assign.StatusCode);

        var reject = await member.PostAsJsonAsync("/api/events/" + evId + "/members", new { userId = await userIdOf(owner), role = "viewer" });
        Assert.Equal(404, (int)reject.StatusCode);
    }

    [Fact]
    public async Task Sharing_ParticipantFromUser_ViewerDefaultAndNonFriendBlocked()
    {
        var owner = clientOf("CODE_USER_A");
        var friend = await friendVia(owner, "CODE_USER_B");

        var cr = await owner.PostAsJsonAsync("/api/events", new { name = "PF2", defaultParticipantRole = "viewer" });
        Assert.True(cr.IsSuccessStatusCode, "create: " + cr.StatusCode);
        var gl = await owner.GetAsync("/api/events");
        var evId = JsonDocument.Parse(await gl.Content.ReadAsStringAsync()).RootElement.EnumerateArray().First(e => e.GetProperty("name").GetString() == "PF2").GetProperty("id").GetString()!;

        var from = await owner.PostAsJsonAsync("/api/events/" + evId + "/participants/from-user", new { userId = await userIdOf(friend) });
        Assert.Equal(201, (int)from.StatusCode);

        var part = await owner.GetAsync("/api/events/" + evId + "/participants");
        var partBody = await part.Content.ReadAsStringAsync();
        Assert.True(partBody.Contains(await userIdOf(friend)), "participant userId missing: "+partBody);
        Assert.Contains("\"role\":\"viewer\"", partBody);

        using var stranger = clientOf("CODE_USER_C");
        var blocked = await owner.PostAsJsonAsync("/api/events/" + evId + "/participants/from-user", new { userId = await userIdOf(stranger) });
        Assert.Equal(400, (int)blocked.StatusCode);
    }
}
