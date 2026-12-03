using Microsoft.Data.Sqlite;
using Xunit;

namespace Payflow.Tests;

/// <summary>Дословный текст логики поиска (сыр: SQL уровня схемы, без EF) —
/// детерминированный файловый прогон: друг по канонической паре виден,
/// член своего мероприятия виден, посторонний не виден.</summary>
public sealed class SearchSqlProbe
{
    [Fact]
    public void SearchQuery_MatchesFriendAndOwnEventMember_NotUnknown()
    {
        var db = Path.Combine(Path.GetTempPath(), "payflow-sprobe-" + Guid.NewGuid().ToString("N") + ".db");
        using (var c = new SqliteConnection("Data Source=" + db))
        {
            c.Open();
            Exec(c, "CREATE TABLE Users(Id TEXT PRIMARY KEY, DisplayName TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL)");
            Exec(c, "CREATE TABLE Friends(UserId TEXT NOT NULL, FriendUserId TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL, PRIMARY KEY(UserId,FriendUserId))");
            Exec(c, "CREATE TABLE ExpenseEvents(Id TEXT PRIMARY KEY, Name TEXT NOT NULL, OwnerUserId TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT NOT NULL)");
            Exec(c, "CREATE TABLE EventMembers(EventId TEXT NOT NULL, UserId TEXT NOT NULL, Role TEXT NOT NULL, JoinedAtUtc TEXT NOT NULL, PRIMARY KEY(EventId,UserId))");
        }
        var ivanId = "bfa3ff99-110c-4268-b495-1f2f9e1c9e1a";
        var petrovId = "5588bab5-ef40-4698-b6ab-386c97f3592a";
        var memberId = "9d0ee11b-fa33-4e2c-b3f5-68dd9b1f6e3a";
        using (var c = new SqliteConnection("Data Source=" + db))
        {
            c.Open();
            Exec(c, "INSERT INTO Users VALUES(@id,@n,'now')", ("@id", ivanId), ("@n", "Иван Иванов"));
            Exec(c, "INSERT INTO Users VALUES(@id,@n,'now')", ("@id", petrovId), ("@n", "Петро Петинов"));
            Exec(c, "INSERT INTO Users VALUES(@id,@n,'now')", ("@id", memberId), ("@n", "Член Мероприятия"));
            Exec(c, "INSERT INTO Users VALUES(@id,@n,'now')", ("@id", "zzz-unknown"), ("@n", "Случайный прохожий"));
            var lo = string.CompareOrdinal(ivanId, petrovId) < 0 ? ivanId : petrovId;
            var hi = lo == ivanId ? petrovId : ivanId;
            Exec(c, "INSERT INTO Friends VALUES(@u,@f,'now')", ("@u", lo), ("@f", hi));
            Exec(c, "INSERT INTO ExpenseEvents VALUES(@id,'Совм',@ow,'now','now')", ("@id", "ev-1"), ("@ow", ivanId));
            Exec(c, "INSERT INTO EventMembers VALUES('ev-1',@u,'viewer','now')", ("@u", memberId));
        }

        List<string> Query(string q)
        {
            using var c = new SqliteConnection("Data Source=" + db);
            c.Open();
            var sql = @"SELECT u.Id, u.DisplayName FROM Users u WHERE u.Id != @me
                        AND (EXISTS (SELECT 1 FROM Friends f WHERE (f.UserId = @me AND f.FriendUserId = u.Id) OR (f.UserId = u.Id AND f.FriendUserId = @me))
                             OR EXISTS (SELECT 1 FROM EventMembers em JOIN ExpenseEvents e ON em.EventId = e.Id WHERE e.OwnerUserId = @me AND em.UserId = u.Id AND em.Role IN ('viewer','participant')))
                        AND u.DisplayName LIKE @q ORDER BY u.DisplayName LIMIT 10";
            using var cmd = new SqliteCommand(sql, c);
            cmd.Parameters.AddWithValue("@me", ivanId);
            cmd.Parameters.AddWithValue("@q", q);
            var rows = new List<string>();
            using var r = cmd.ExecuteReader();
            while (r.Read()) rows.Add(r.GetString(1));
            return rows;
        }

        var petro = Query("Петро%");
        Console.WriteLine("SPROBE petro=" + string.Join(",", petro));
        Assert.Contains("Петро Петинов", petro);

        var chlen = Query("Член%");
        Console.WriteLine("SPROBE chlen=" + string.Join(",", chlen));
        Assert.Contains("Член Мероприятия", chlen);

        var unkn = Query("Случайн%");
        Assert.Empty(unkn);

        try { File.Delete(db); } catch { }
    }

    private static void Exec(SqliteConnection c, string sql, params (string, string)[] ps)
    {
        using var cmd = new SqliteCommand(sql, c);
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
        cmd.ExecuteNonQuery();
    }
}
