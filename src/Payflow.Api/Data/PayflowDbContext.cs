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
    public DbSet<Friend> Friends => Set<Friend>();
    public DbSet<FriendRequest> FriendRequests => Set<FriendRequest>();
    public DbSet<EventMember> EventMembers => Set<EventMember>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<User>(e =>
        {
            e.Property(x => x.DisplayName).HasMaxLength(100).IsRequired();
        });

        b.Entity<Friend>(e =>
        {
            e.HasKey(x => new { x.UserId, x.FriendUserId });
            e.HasIndex(x => new { x.UserId, x.FriendUserId })
                .IsUnique()
                .HasDatabaseName("ix_friends_pair");
            // Каноничный порядок пары: оба направления — одна строка.
            e.HasCheckConstraint("ck_friends_canonical", "\"UserId\" < \"FriendUserId\"");
            e.Property(x => x.CreatedAtUtc).IsRequired();
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Restrict); // пользователя с дружбами не удаляем
            e.HasOne<User>().WithMany().HasForeignKey(x => x.FriendUserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<FriendRequest>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Status).HasMaxLength(20).IsRequired();
            e.HasIndex(x => new { x.FromUserId, x.ToUserId })
                .IsUnique()
                .HasDatabaseName("ix_friend_requests_pair");
            e.HasIndex(x => x.ToUserId).HasDatabaseName("ix_friend_requests_to");
            e.HasCheckConstraint("ck_friend_requests_status", "\"Status\" IN ('pending','accepted','declined')");
            e.Property(x => x.CreatedAtUtc).IsRequired();
            e.HasOne<User>().WithMany().HasForeignKey(x => x.FromUserId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.ToUserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<EventMember>(e =>
        {
            e.HasKey(x => new { x.EventId, x.UserId });
            e.Property(x => x.Role).HasMaxLength(20).IsRequired();
            e.HasIndex(x => x.UserId).HasDatabaseName("ix_event_members_user");
            e.HasCheckConstraint("ck_event_members_role", "\"Role\" IN ('owner','editor','viewer')");
            e.HasOne(x => x.Event)
                .WithMany()
                .HasForeignKey(x => x.EventId)
                .OnDelete(DeleteBehavior.Cascade); // членство живёт внутри мероприятия
            e.HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Restrict); // пользователя с членством не удаляем
        });

        b.Entity<EventParticipant>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.HasIndex(x => new { x.EventId, x.Position })
                .HasDatabaseName("ix_participants_event_position");
            // Один пользователь — не более одной строки участника в мероприятии;
            // несколько NULL (текстовые участники) уникальность не нарушает.
            e.HasIndex(x => new { x.EventId, x.UserId })
                .IsUnique()
                .HasDatabaseName("ix_participants_event_user");
            e.HasOne(x => x.Event)
                .WithMany(ev => ev.Participants)
                .HasForeignKey(x => x.EventId)
                .OnDelete(DeleteBehavior.Cascade); // участник живёт внутри мероприятия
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
            // Пер-мероприятие настройки: составной ключ (EventId, Key);
            // удаляются вместе с мероприятием.
            e.HasKey(x => new { x.EventId, x.Key });
            e.Property(x => x.Key).HasMaxLength(100);
            e.Property(x => x.Value).HasMaxLength(200);
            e.HasOne<ExpenseEvent>()
                .WithMany()
                .HasForeignKey(x => x.EventId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
