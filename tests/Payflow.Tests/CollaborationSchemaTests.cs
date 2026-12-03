using System.Collections.Generic;
using System.Data.Common;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payflow.Api.Data;

namespace Payflow.Tests;

/// <summary>
/// Схема фазы «совместные мероприятия и друзья»: миграция применяет таблицы
/// Friends/FriendRequests/EventMembers и колонку EventParticipants.UserId,
/// ограничения (CHECK канона пары/состояний/ролей, уникальность пар,
/// уникальность (EventId, UserId) с допуском нескольких NULL), FK и каскады.
/// Каждая проверка — вставки в файл БД, куда при старте фабрики уже
/// применились миграции (тот же путь, что у прода).
/// </summary>
public sealed class CollaborationSchemaTests : IDisposable
{
    private readonly string _dbPath;
    private readonly WebApplicationFactory<Program> _factory;

    public CollaborationSchemaTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"payflow-collab-schema-{Guid.NewGuid():N}.db");
        _factory = PayflowTestApp.CreateFactory(_dbPath).Factory;
        // Миграция в тестовой БД (старт фабрики её не гоняет): применяем явно,
        // как сделал бы прод на старте.
        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<PayflowDbContext>().Database.Migrate();
    }

    public void Dispose()
    {
        _factory.Dispose();
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }

    private SqliteConnection OpenConnection()
    {
        var c = new SqliteConnection($"Data Source={_dbPath}");
        c.Open();
        using var cmd = new SqliteCommand("PRAGMA foreign_keys = 1", c);
        cmd.ExecuteNonQuery();
        return c;
    }

    private static Guid G(string hex) => Guid.ParseExact(hex, "d");

    private static string S(Guid g) => g.ToString();

    private static void AddUser(SqliteConnection c, string hex, string name)
    {
        using var cmd = new SqliteCommand("INSERT INTO Users(Id, DisplayName, CreatedAtUtc) VALUES(@id, @n, datetime('now'))", c);
        cmd.Parameters.AddWithValue("@id", S(G(hex)));
        cmd.Parameters.AddWithValue("@n", name);
        cmd.ExecuteNonQuery();
    }

    private static void AddEvent(SqliteConnection c, string hex, string ownerHex)
    {
        using var cmd = new SqliteCommand("INSERT INTO ExpenseEvents(Id, Name, OwnerUserId, CreatedAtUtc, UpdatedAtUtc) VALUES(@id, 'E', @owner, datetime('now'), datetime('now'))", c);
        cmd.Parameters.AddWithValue("@id", S(G(hex)));
        cmd.Parameters.AddWithValue("@owner", S(G(ownerHex)));
        cmd.ExecuteNonQuery();
    }

    private static string Try(SqliteConnection c, string sql, Dictionary<string, object> ps)
    {
        try
        {
            using var cmd = new SqliteCommand(sql, c);
            cmd.CommandText = sql;
            foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
            cmd.ExecuteNonQuery();
            return "OK";
        }
        catch (SqliteException e) when (e.SqliteErrorCode == 1555 || e.SqliteErrorCode == 19)
        {
            return "REJECT(" + e.Message.Split('\n')[0] + ")";
        }
    }

    private static Dictionary<string, object> P(params (string name, object val)[] items)
    {
        var d = new Dictionary<string, object>();
        foreach (var (n, v) in items) d[n] = v;
        return d;
    }

    [Fact]
    public void Migration_CreatesCollaborationTablesAndDisplayName()
    {
        using var c = OpenConnection();
        var tables = new HashSet<string>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT LIKE '__EF%'";
            using var r = cmd.ExecuteReader();
            while (r.Read()) tables.Add(r.GetString(0));
        }
        Assert.Contains("Friends", tables);
        Assert.Contains("FriendRequests", tables);
        Assert.Contains("EventMembers", tables);

        using var cmd2 = c.CreateCommand();
        cmd2.CommandText = "SELECT name FROM pragma_table_info('Users')";
        var cols = new List<string>();
        using (var r = cmd2.ExecuteReader()) while (r.Read()) cols.Add(r.GetString(0));
        Assert.Contains("DisplayName", cols);

        using var cmd3 = c.CreateCommand();
        cmd3.CommandText = "SELECT name FROM pragma_table_info('EventParticipants')";
        var pcols = new List<string>();
        using (var r = cmd3.ExecuteReader()) while (r.Read()) pcols.Add(r.GetString(0));
        Assert.Contains("UserId", pcols);
    }

    [Fact]
    public void Friends_CanonicalPairAndUniqueness()
    {
        using var c = OpenConnection();
        AddUser(c, "11111111-1111-1111-1111-111111111111", "A");
        AddUser(c, "22222222-2222-2222-2222-222222222222", "B");
        var a = S(G("11111111-1111-1111-1111-111111111111"));
        var b = S(G("22222222-2222-2222-2222-222222222222"));
        var f = S(G("ffffffff-ffff-ffff-ffff-ffffffffffff"));

        Assert.Equal("OK", Try(c, "INSERT INTO Friends(UserId,FriendUserId,CreatedAtUtc) VALUES(@a,@b,datetime('now'))", P(("@a", a), ("@b", b))));
        Assert.StartsWith("REJECT", Try(c, "INSERT INTO Friends(UserId,FriendUserId,CreatedAtUtc) VALUES(@a,@b,datetime('now'))", P(("@a", b), ("@b", a))));
        Assert.StartsWith("REJECT", Try(c, "INSERT INTO Friends(UserId,FriendUserId,CreatedAtUtc) VALUES(@a,@b,datetime('now'))", P(("@a", a), ("@b", b))));
        Assert.StartsWith("REJECT", Try(c, "INSERT INTO Friends(UserId,FriendUserId,CreatedAtUtc) VALUES(@a,@b,datetime('now'))", P(("@a", f), ("@b", b))));
        Assert.StartsWith("REJECT", Try(c, "INSERT INTO Friends(UserId,FriendUserId,CreatedAtUtc) VALUES(@a,@b,datetime('now'))", P(("@a", a), ("@b", f))));
    }

    [Fact]
    public void FriendRequests_PairUnique_StatusCheck_ForeignKeys()
    {
        using var c = OpenConnection();
        AddUser(c, "11111111-1111-1111-1111-111111111111", "A");
        AddUser(c, "22222222-2222-2222-2222-222222222222", "B");
        var a = S(G("11111111-1111-1111-1111-111111111111"));
        var b = S(G("22222222-2222-2222-2222-222222222222"));
        var ff = S(G("ffffffff-ffff-ffff-ffff-ffffffffffff"));

        Assert.Equal("OK", Try(c, "INSERT INTO FriendRequests(Id,FromUserId,ToUserId,Status,CreatedAtUtc) VALUES(@id,@f,@t,'pending',datetime('now'))",
            P(("@id", S(G("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"))), ("@f", a), ("@t", b))));
        Assert.StartsWith("REJECT", Try(c, "INSERT INTO FriendRequests(Id,FromUserId,ToUserId,Status,CreatedAtUtc) VALUES(@id,@f,@t,'pending',datetime('now'))",
            P(("@id", S(G("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"))), ("@f", a), ("@t", b))));
        // Направление важно: обратная пара — отдельная строка (запрос от A к B ≠ от B к A).
        Assert.Equal("OK", Try(c, "INSERT INTO FriendRequests(Id,FromUserId,ToUserId,Status,CreatedAtUtc) VALUES(@id,@f,@t,'pending',datetime('now'))",
            P(("@id", S(G("cccccccc-cccc-cccc-cccc-cccccccccccc"))), ("@f", b), ("@t", a))));
        Assert.StartsWith("REJECT", Try(c, "INSERT INTO FriendRequests(Id,FromUserId,ToUserId,Status,CreatedAtUtc) VALUES(@id,@f,@t,'bogus',datetime('now'))",
            P(("@id", S(G("dddddddd-dddd-dddd-dddd-dddddddddddd"))), ("@f", a), ("@t", b))));
        Assert.StartsWith("REJECT", Try(c, "INSERT INTO FriendRequests(Id,FromUserId,ToUserId,Status,CreatedAtUtc) VALUES(@id,@f,@t,'pending',datetime('now'))",
            P(("@id", S(G("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee"))), ("@f", ff), ("@t", b))));
    }

    [Fact]
    public void EventMembers_RoleCheck_PrimaryKey_Cascade()
    {
        using var c = OpenConnection();
        AddUser(c, "11111111-1111-1111-1111-111111111111", "A");
        AddUser(c, "22222222-2222-2222-2222-222222222222", "B");
        AddEvent(c, "33333333-3333-3333-3333-333333333333", "11111111-1111-1111-1111-111111111111");
        var ev = S(G("33333333-3333-3333-3333-333333333333"));
        var a = S(G("11111111-1111-1111-1111-111111111111"));
        var b = S(G("22222222-2222-2222-2222-222222222222"));

        Assert.Equal("OK", Try(c, "INSERT INTO EventMembers(EventId,UserId,Role,JoinedAtUtc) VALUES(@e,@u,'owner',datetime('now'))", P(("@e", ev), ("@u", a))));
        Assert.StartsWith("REJECT", Try(c, "INSERT INTO EventMembers(EventId,UserId,Role,JoinedAtUtc) VALUES(@e,@u,'bogus',datetime('now'))", P(("@e", ev), ("@u", a))));
        Assert.StartsWith("REJECT", Try(c, "INSERT INTO EventMembers(EventId,UserId,Role,JoinedAtUtc) VALUES(@e,@u,'viewer',datetime('now'))", P(("@e", ev), ("@u", a))));
        Assert.Equal("OK", Try(c, "INSERT INTO EventMembers(EventId,UserId,Role,JoinedAtUtc) VALUES(@e,@u,'editor',datetime('now'))", P(("@e", ev), ("@u", b))));
        Assert.StartsWith("REJECT", Try(c, "INSERT INTO EventMembers(EventId,UserId,Role,JoinedAtUtc) VALUES(@e,@u,'viewer',datetime('now'))", P(("@e", ev), ("@u", b))));
        Assert.StartsWith("REJECT", Try(c, "INSERT INTO EventMembers(EventId,UserId,Role,JoinedAtUtc) VALUES(@e,@u,'viewer',datetime('now'))",
            P(("@e", S(G("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee"))), ("@u", b))));

        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM ExpenseEvents WHERE Id = @e";
        cmd.Parameters.AddWithValue("@e", ev);
        cmd.ExecuteNonQuery();
        using var check = c.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM EventMembers";
        Assert.Equal(0, (long)check.ExecuteScalar()!);
        check.CommandText = "SELECT COUNT(*) FROM EventParticipants";
        Assert.Equal(0, (long)check.ExecuteScalar()!);
    }

    [Fact]
    public void EventParticipants_UserId_Unique_WithNullsAllowed()
    {
        using var c = OpenConnection();
        AddUser(c, "11111111-1111-1111-1111-111111111111", "A");
        AddEvent(c, "33333333-3333-3333-3333-333333333333", "11111111-1111-1111-1111-111111111111");
        var ev = S(G("33333333-3333-3333-3333-333333333333"));
        var a = S(G("11111111-1111-1111-1111-111111111111"));

        Assert.Equal("OK", Try(c, "INSERT INTO EventParticipants(Id,Name,PaidAmount,NoShare,Position,EventId,UserId) VALUES(@id,'Текстовый',100,0,0,@e,NULL)",
            P(("@id", S(G("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"))), ("@e", ev))));
        Assert.Equal("OK", Try(c, "INSERT INTO EventParticipants(Id,Name,PaidAmount,NoShare,Position,EventId,UserId) VALUES(@id,'Тоже текст',50,0,1,@e,NULL)",
            P(("@id", S(G("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"))), ("@e", ev))));
        // Один и тот же пользователь — вторая строка невозможна (уникальность по паре, NULL не конфликтует).
        Assert.Equal("OK", Try(c, "INSERT INTO EventParticipants(Id,Name,PaidAmount,NoShare,Position,EventId,UserId) VALUES(@id,'Друг',100,0,2,@e,@u)",
            P(("@id", S(G("cccccccc-cccc-cccc-cccc-cccccccccccc"))), ("@e", ev), ("@u", a))));
        Assert.StartsWith("REJECT", Try(c, "INSERT INTO EventParticipants(Id,Name,PaidAmount,NoShare,Position,EventId,UserId) VALUES(@id,'Друг дубль',50,0,3,@e,@u)",
            P(("@id", S(G("dddddddd-dddd-dddd-dddd-dddddddddddd"))), ("@e", ev), ("@u", a))));
    }
}
