using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Payflow.Api.Data;
using Payflow.Api.Models;
using Payflow.Api.Services;
using Payflow.Core;

namespace Payflow.Api;

/// <summary>
/// HTTP-эндпоинты Payflow (Minimal API, без MVC-атрибутов).
///
/// Доступ:
///  - GET /api/session, GET /api/auth/login, GET /api/auth/callback,
///    POST /api/auth/logout — публичные;
///  - POST /api/split — с явным списком участников (локальный режим) работает
///    без сессии; без списка — только для вошедшего (данные из базы);
///  - остальное (/api/participants, /api/settings, /api/sync) — только
///    вошедший, иначе 401 (SessionRequiredException → обработчик Program).
/// </summary>
public static class PayflowEndpoints
{
    public static IEndpointRouteBuilder MapPayflow(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api");

        // ---------- Сессия ----------

        // Состояние сессии для клиента. authenticated=false — локальный режим
        // (данные в localStorage браузера); authConfigured=false — OAuth не
        // настроен на сервере (кнопку входа фронтенд прячет).
        g.MapGet("/session", (HttpContext ctx, PayflowDbContext db, IOptions<YandexOAuthOptions> options) =>
        {
            var user = OAuthSessionService.FindUser(db, ctx);
            var configured = options.Value.IsConfigured;
            return Results.Ok(user is null
                ? new SessionInfo { Authenticated = false, Mode = "local", AuthConfigured = configured }
                : new SessionInfo
                {
                    Authenticated = true,
                    Mode = "auth",
                    UserId = user.Id,
                    UserName = user.DisplayName,
                    AuthConfigured = configured,
                });
        });

        // ---------- Авторизация (OAuth 2.0, Яндекс ID) ----------

        // Шаг 1: редирект к странице входа Яндекса (state — в HttpOnly-cookie).
        g.MapGet("/auth/login", (HttpContext ctx, OAuthSessionService oauth) =>
        {
            if (!oauth.IsConfigured)
            {
                return Results.Json(
                    new
                    {
                        error = "Авторизация не настроена: укажите YandexOAuth:ClientId и " +
                                "YandexOAuth:ClientSecret в appsettings.json.",
                    },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var state = OAuthSessionService.NewState();
            oauth.SetStateCookie(ctx, state);
            return Results.Redirect(oauth.BuildAuthorizeUrl(state, oauth.RedirectUriFor(ctx)).ToString());
        });

        // Шаг 2: Яндекс возвращает code+state (или error). Успех — cookie
        // сессии и редирект на /; ошибка — редирект на /?auth_error=<текст>,
        // который фронтенд показывает баннером.
        g.MapGet("/auth/callback", async (
            HttpContext ctx,
            OAuthSessionService oauth,
            [FromQuery] string? code,
            [FromQuery] string? state,
            [FromQuery] string? error,
            [FromQuery(Name = "error_description")] string? errorDescription,
            CancellationToken ct) =>
        {
            string? failure = null;

            if (!string.IsNullOrEmpty(error))
            {
                failure = string.IsNullOrWhiteSpace(errorDescription)
                    ? "Яндекс ID: вход отменён."
                    : $"Яндекс ID: {errorDescription}";
            }
            else
            {
                failure = await oauth.HandleCallbackAsync(ctx, code, state, ct);
            }

            return failure is null
                ? Results.Redirect("/")
                : Results.Redirect("/?auth_error=" + Uri.EscapeDataString(failure));
        });

        // Выход: сбрасываем cookie сессии; данные, уже перенесённые на сервер,
        // остаются в базе; локальный снапшот (если не перенесён) доступен снова.
        g.MapPost("/auth/logout", (HttpContext ctx, OAuthSessionService oauth) =>
        {
            oauth.ClearSessionCookie(ctx);
            return Results.NoContent();
        });

        // ---------- Участники (только вошедшие) ----------

        g.MapGet("/participants", (IAppScope scope, ParticipantService svc) =>
        {
            var list = svc.List(scope.Event.Id);
            return Results.Ok(new
            {
                @event = new { id = scope.Event.Id, name = scope.Event.Name },
                count = list.Count,
                maxParticipants = ParticipantInput.MaxParticipants,
                participants = list
                    .Select(p => new ParticipantDto(p.Id, p.Name, p.PaidAmount, p.NoShare, p.Position))
                    .ToList(),
            });
        });

        g.MapPost("/participants", (IAppScope scope, ParticipantService svc, CreateParticipantPayload payload) =>
        {
            var p = svc.Create(scope, payload);
            return Results.Created($"/api/participants/{p.Id}",
                new ParticipantDto(p.Id, p.Name, p.PaidAmount, p.NoShare, p.Position));
        });

        g.MapPatch("/participants/{id:guid}", (IAppScope scope, Guid id, ParticipantService svc, UpdateParticipantPayload payload) =>
        {
            var p = svc.Update(scope.Event.Id, id, payload);
            return Results.Ok(new ParticipantDto(p.Id, p.Name, p.PaidAmount, p.NoShare, p.Position));
        });

        g.MapDelete("/participants/{id:guid}", (IAppScope scope, Guid id, ParticipantService svc) =>
        {
            svc.Delete(scope.Event.Id, id);
            return Results.NoContent();
        });

        // ---------- Настройки (только вошедшие; per-user) ----------

        g.MapGet("/settings", (IAppScope scope, SettingsService settings) =>
            Results.Ok(new SettingsDto { RoundingMode = settings.GetRoundingMode(scope.User.Id) }));

        g.MapPut("/settings", (IAppScope scope, SettingsService settings, UpdateSettingsPayload payload) =>
        {
            var mode = settings.SetRoundingMode(scope.User.Id, payload.RoundingMode);
            return Results.Ok(new SettingsDto { RoundingMode = mode });
        });

        // ---------- Синхронизация локальных данных (только вошедшие) ----------

        g.MapPost("/sync", (IAppScope scope, SyncService svc, SyncRequest payload) =>
            Results.Ok(svc.Import(scope, payload)));

        // ---------- Расчёт ----------

        // Явный список (локальный режим, нет сессии) — чистый расчёт без
        // базы и без сессии. Список из базы (вошедший) — данные мероприятия
        // пользователя; без сессии — 401.
        g.MapPost("/split", (SplitService svc, IServiceProvider sp, SplitRequest request) =>
        {
            var response = request.Participants is not null
                ? svc.Compute(Guid.Empty, request)
                : svc.Compute(sp.GetRequiredService<IAppScope>().Event.Id, request);

            return Results.Ok(response);
        });

        return app;
    }
}
