using Microsoft.EntityFrameworkCore;
using Payflow.Api.Services;
using Payflow.Core;

namespace Payflow.Api.Data;

/// <summary>
/// Контекст EF Core (SQLite). Структурные изменения — только через миграции.
/// </summary>
public class PayflowDbContext : DbContext
{
    public PayflowDbContext(DbContextOptions<PayflowDbContext> options) : base(options)
    {
    }

    public DbSet<User> Users => Set<User>();
    public DbSet<ExternalLogin> ExternalLogins => Set<ExternalLogin>();
    public DbSet<ExpenseEvent> ExpenseEvents => Set<ExpenseEvent>();
    public DbSet<EventParticipant> EventParticipants => Set<EventParticipant>();
    public DbSet<AppSetting> Settings => Set<AppSetting>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<User>(e =>
        {
            e.Property(x => x.DisplayName).HasMaxLength(100).IsRequired();
        });

        b.Entity<ExternalLogin>(e =>
        {
            e.Property(x => x.Provider).HasMaxLength(50).IsRequired();
            e.Property(x => x.ProviderUserId).HasMaxLength(200).IsRequired();
            e.HasIndex(x => new { x.Provider, x.ProviderUserId })
                .IsUnique()
                .HasDatabaseName("ux_external_logins_provider_user");
            e.HasOne(x => x.User)
                .WithMany(u => u.ExternalLogins)
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade); // логин принадлежит пользователю
        });

        b.Entity<ExpenseEvent>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.HasOne(x => x.Owner)
                .WithMany(u => u.OwnedEvents)
                .HasForeignKey(x => x.OwnerUserId)
                .OnDelete(DeleteBehavior.Restrict);
                // не удаляем пользователя с мероприятиями: не хотим
                // неожиданной потери данных о расходах
        });

        b.Entity<EventParticipant>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.HasIndex(x => new { x.EventId, x.Position })
                .HasDatabaseName("ix_participants_event_position");
            e.HasOne(x => x.Event)
                .WithMany(ev => ev.Participants)
                .HasForeignKey(x => x.EventId)
                .OnDelete(DeleteBehavior.Cascade); // участник живёт внутри мероприятия
        });

        b.Entity<AppSetting>(e =>
        {
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(100);
            e.Property(x => x.Value).HasMaxLength(200);
        });
    }

    /// <summary>
    /// Разовый seed: локальный пользователь и событие по умолчанию.
    /// Режим разработки (до появления внешней авторизации) — документирован
    /// в README: приложение работает с одним локальным владельцем данных.
    /// </summary>
    public void Seed()
    {
        if (!Users.Any())
        {
            Users.Add(new User { DisplayName = "Локальный пользователь" });
            SaveChanges();
        }

        var owner = Users.OrderBy(u => u.CreatedAtUtc).First();
        if (!ExpenseEvents.Any(e => e.OwnerUserId == owner.Id))
        {
            ExpenseEvents.Add(new ExpenseEvent
            {
                Name = "Совместные расходы",
                OwnerUserId = owner.Id,
            });
            SaveChanges();
        }

        if (!Settings.Any(s => s.Key == SettingsService.RoundingModeKey))
        {
            Settings.Add(new AppSetting
            {
                Key = SettingsService.RoundingModeKey,
                Value = RoundingModeInfo.ToWire(RoundingModeInfo.Default),
            });
            SaveChanges();
        }
    }
}
