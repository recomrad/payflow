using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Payflow.Api.Migrations
{
    /// <inheritdoc />
    /// <summary>
    /// Переход от «одного мероприятия на пользователя + настройки per-user»
    /// к «нескольким мероприятиям + настройки per-мероприятие».
    ///
    /// Данные: существующие строки Settings ссылались на пользователя
    /// (Settings.UserId). Привязываем их к первому (по CreatedAtUtc)
    /// мероприятию этого пользователя — именно в него при входе переносились
    /// данные. Строки, у которых нет ни пользователя, ни мероприятия
    /// (настройки «глобальной» эпохи, UserId = 0000…0), удаляем:
    /// привязать их к мероприятию невозможно.
    ///
    /// Ограничивающий FK-конstraint создаётся отдельной миграцией
    /// (на SQLite он требует пересборки таблицы, которая не выполняется
    /// в транзакции — см. рекомендацию EF Core).
    /// </summary>
    public partial class MultiEventSupport : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // 1) Данные: сначала удаляем настройки без владельца (глобальная
            //    эпоха) — они не принадлежат ни одному мероприятию.
            //    ВАЖНО: до backfill-UPDATE — после него UserId указывает на
            //    мероприятие, и проверка по OwnerUserId их уже не находит.
            migrationBuilder.Sql(
                """
                DELETE FROM Settings
                WHERE NOT EXISTS (
                    SELECT 1 FROM ExpenseEvents e
                    WHERE e.OwnerUserId = Settings.UserId
                );
                """);

            // 2) Данные: переносим настройки пользователей в их первое
            //    мероприятие — ДО переименования колонки (она ещё UserId).
            migrationBuilder.Sql(
                """
                UPDATE Settings
                SET UserId = (
                    SELECT e.Id FROM ExpenseEvents e
                    WHERE e.OwnerUserId = Settings.UserId
                    ORDER BY e.CreatedAtUtc
                    LIMIT 1
                )
                WHERE EXISTS (
                    SELECT 1 FROM ExpenseEvents e
                    WHERE e.OwnerUserId = Settings.UserId
                );
                """);

            // 2) Структура: Settings.UserId -> Settings.EventId (ссылка на
            //    мероприятие; FK-констрейнт — в следующей миграции) и метка
            //    изменения у мероприятий — для сортировки списка.
            migrationBuilder.RenameColumn(
                name: "UserId",
                table: "Settings",
                newName: "EventId");

            migrationBuilder.AddColumn<DateTime>(
                name: "UpdatedAtUtc",
                table: "ExpenseEvents",
                type: "TEXT",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Обратный перенос: сначала удаляем настройки, у которых
            // мероприятие уже отсутствует (VAЖНО: до UPDATE — иначе
            // EventId будет указывать на пользователя и проверка не сработает).
            migrationBuilder.Sql(
                """
                DELETE FROM Settings
                WHERE NOT EXISTS (
                    SELECT 1 FROM ExpenseEvents e
                    WHERE e.Id = Settings.EventId
                );
                """);

            // Настройки мероприятий -> пользователь-владелец.
            migrationBuilder.Sql(
                """
                UPDATE Settings
                SET EventId = (
                    SELECT e.OwnerUserId FROM ExpenseEvents e
                    WHERE e.Id = Settings.EventId
                    LIMIT 1
                )
                WHERE EXISTS (
                    SELECT 1 FROM ExpenseEvents e
                    WHERE e.Id = Settings.EventId
                );
                """);

            migrationBuilder.DropColumn(
                name: "UpdatedAtUtc",
                table: "ExpenseEvents");

            migrationBuilder.RenameColumn(
                name: "EventId",
                table: "Settings",
                newName: "UserId");
        }
    }
}