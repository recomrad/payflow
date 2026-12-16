using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Payflow.Api.Data;
using Payflow.Api.Models;

namespace Payflow.Api.Services;

/// <summary>
/// Сессия пользователя через защищённые cookie (без JS-доступа к данным):
///  - payflow.oauth.state — одноразовый OAuth state (защита от CSRF), живёт
///    10 минут и удаляется после первого callback'а;
///  - payflow.session — внутренний Id пользователя (GUID), живёт 30 дней.
/// Обе cookie: HttpOnly + SameSite=Lax; Secure — для https-запросов.
/// </summary>
public sealed class OAuthSessionService
{
    public const string StateCookie = "payflow.oauth.state";
    public const string SessionCookie = "payflow.session";

    private static readonly CookieOptions BaseCookieOptions = new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        // Secure подставляется под протокол запроса (см. Append/Delete ниже).
        Secure = false,
        Path = "/",
        IsEssential = true,
    };

    private static CookieOptions WithSecurity(HttpContext ctx, CookieOptions extras)
    {
        var o = new CookieOptions(extras);
        o.Secure = ctx.Request.IsHttps;
        return o;
    }

    private readonly PayflowDbContext _db;
    private readonly IIdentityProvider _identity;
    private readonly YandexOAuthOptions _options;

    public OAuthSessionService(
        PayflowDbContext db,
        IIdentityProvider identity,
        IOptions<YandexOAuthOptions> options)
    {
        _db = db;
        _identity = identity;
        _options = options.Value;
    }

    public bool IsConfigured => _options.IsConfigured;

    /// <summary>
    /// Redirect URI текущего запроса: настроенный RedirectUri (если задан)
    /// либо scheme://host/api/auth/callback. X-Forwarded-Proto учитывается,
    /// чтобы за обратным прокси scheme совпадал с адресом в браузере.
    /// </summary>
    public string RedirectUriFor(HttpContext ctx)
    {
        if (!string.IsNullOrWhiteSpace(_options.RedirectUri))
        {
            return _options.RedirectUri;
        }

        var scheme = ctx.Request.Scheme;
        var forwarded = ctx.Request.Headers["X-Forwarded-Proto"].ToString();
        if (!string.IsNullOrWhiteSpace(forwarded))
        {
            scheme = forwarded.Split(',', 2)[0].Trim();
        }

        return $"{scheme}://{ctx.Request.Host.Value}/api/auth/callback";
    }

    /// <summary>Пользователь текущего запроса по cookie сессии; null — не вошёл.</summary>
    public static User? FindUser(PayflowDbContext db, HttpContext? http)
    {
        var raw = http?.Request.Cookies[SessionCookie];
        if (string.IsNullOrWhiteSpace(raw) || !Guid.TryParse(raw, out var userId))
        {
            return null;
        }

        return db.Users.AsNoTracking().FirstOrDefault(u => u.Id == userId);
    }

    /// <summary>Криптостойкий одноразовый state (32 байта, base64url).</summary>
    public static string NewState()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    public void SetStateCookie(HttpContext ctx, string state)
    {
        ctx.Response.Cookies.Append(StateCookie, state,
            WithSecurity(ctx, new CookieOptions(BaseCookieOptions) { Expires = DateTimeOffset.UtcNow.AddMinutes(10) }));
    }

    /// <summary>Читает и сразу удаляет state (одноразовость).</summary>
    public string? TakeState(HttpContext ctx)
    {
        var state = ctx.Request.Cookies[StateCookie];
        ctx.Response.Cookies.Delete(StateCookie, WithSecurity(ctx, new CookieOptions(BaseCookieOptions)
        {
            Expires = DateTimeOffset.UtcNow.AddSeconds(-10),
        }));
        return state;
    }

    public Uri BuildAuthorizeUrl(string state, string redirectUri)
    {
        var uri = new UriBuilder(_options.AuthorizeEndpoint);
        uri.Query = string.Join("&",
            "client_id=" + Uri.EscapeDataString(_options.ClientId),
            "redirect_uri=" + Uri.EscapeDataString(redirectUri),
            "response_type=code",
            "scope=" + Uri.EscapeDataString(_options.Scope),
            "state=" + Uri.EscapeDataString(state));
        return uri.Uri;
    }

    public void SetSessionCookie(HttpContext ctx, Guid userId)
    {
        ctx.Response.Cookies.Append(SessionCookie, userId.ToString(),
            WithSecurity(ctx, new CookieOptions(BaseCookieOptions) { Expires = DateTimeOffset.UtcNow.AddDays(30) }));
    }

    public void ClearSessionCookie(HttpContext ctx)
    {
        ctx.Response.Cookies.Delete(SessionCookie, WithSecurity(ctx, new CookieOptions(BaseCookieOptions)
        {
            Expires = DateTimeOffset.UtcNow.AddSeconds(-10),
        }));
    }

    /// <summary>
    /// Callback /api/auth/callback: проверяет state, обменивает код на
    /// идентичность, находит или создаёт пользователя (и его мероприятие),
    /// ставит cookie сессии.
    /// Возвращает null при успехе, иначе — текст ошибки для пользователя.
    /// </summary>
    public async Task<string?> HandleCallbackAsync(
        HttpContext ctx, string? code, string? stateParam, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(stateParam))
        {
            return "Неполный ответ авторизации (не переданы code и state). Попробуйте войти ещё раз.";
        }

        var savedState = TakeState(ctx);
        if (string.IsNullOrEmpty(savedState) || !FixedTimeEquals(savedState, stateParam))
        {
            return "Проверка состояния (state) не пройдена. Попробуйте войти ещё раз.";
        }

        ProviderIdentity identity;
        try
        {
            identity = await _identity.ExchangeCodeAsync(code, RedirectUriFor(ctx), ct);
        }
        catch (ValidationException ex)
        {
            return ex.Message;
        }

        var providerKey = _identity.ProviderKey;
        var login = _db.ExternalLogins
            .Include(l => l.User)
            .FirstOrDefault(l => l.Provider == providerKey && l.ProviderUserId == identity.ProviderUserId);

        Guid userId;
        if (login is not null)
        {
            // Повторный вход: имя и email можно обновить из свежего профиля.
            userId = login.UserId;
            var freshName = (identity.DisplayName ?? string.Empty).Trim();
            var freshEmail = (identity.Email ?? string.Empty).Trim();
            if (freshEmail.Length > 254) freshEmail = freshEmail[..254];
            var changed = false;

            if (freshName.Length is >= 1 and <= 100 && freshName != login.User.DisplayName)
            {
                login.User.DisplayName = freshName;
                changed = true;
            }
            if (freshEmail.Length is >= 1 and <= 254 &&
                !string.Equals(freshEmail, login.User.Email, StringComparison.OrdinalIgnoreCase))
            {
                login.User.Email = freshEmail;
                changed = true;
            }
            if (changed)
            {
                await _db.SaveChangesAsync(ct);
            }
        }
        else
        {
            var displayName = FirstNonEmpty(identity.DisplayName, identity.Email) ?? "Пользователь";
            if (displayName.Length > 100) displayName = displayName[..100];

            var email = (identity.Email ?? string.Empty).Trim();
            if (email.Length > 254) email = email[..254];

            var user = new User { DisplayName = displayName, Email = email };
            _db.Users.Add(user);
            await _db.SaveChangesAsync(ct);
            userId = user.Id;

            _db.ExternalLogins.Add(new ExternalLogin
            {
                Provider = providerKey,
                ProviderUserId = identity.ProviderUserId,
                UserId = user.Id,
            });
            var seeded = new ExpenseEvent
            {
                Name = "Совместные расходы",
                OwnerUserId = user.Id,
            };
            _db.ExpenseEvents.Add(seeded);
            await _db.SaveChangesAsync(ct);

            // Автор сразу в списке участников — то же правило, что при создании
            // мероприятия через API (EventService.Create): новое мероприятие не
            // должно выглядеть пустым.
            _db.EventParticipants.Add(new EventParticipant
            {
                EventId = seeded.Id,
                UserId = user.Id,
                Name = displayName,
                PaidAmount = 0,
                NoShare = false,
                Role = "participant",
                Position = 0,
            });
            await _db.SaveChangesAsync(ct);
        }

        SetSessionCookie(ctx, userId);
        return null;
    }

    /// <summary>Сравнение без раннего выхода (защита от timing-атаки на state).</summary>
    private static bool FixedTimeEquals(string a, string b)
    {
        var ba = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        if (ba.Length != bb.Length) return false;
        var diff = 0;
        for (var i = 0; i < ba.Length; i++)
        {
            diff |= ba[i] ^ bb[i];
        }

        return diff == 0;
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}
