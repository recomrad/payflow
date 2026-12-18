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
/// Модель данных: у пользователя может быть несколько мероприятий (расчётов).
/// У каждого — свои участники и настройки. Данные мероприятия доступны по
/// маршрутам /api/events/{id}/...; мероприятие должно принадлежать
/// пользователю из сессии, иначе 404 (без раскрытия существования).
///
/// Доступ:
///  - GET /api/session, GET /api/auth/login, GET /api/auth/callback,
///    POST /api/auth/logout — публичные;
///  - POST /api/split — с явным списком участников (локальный режим) работает
///    без сессии; по eventId — только для владельца мероприятия;
///  - остальное (/api/events, участники, настройки, /api/sync) — только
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

        // ---------- Помощь ----------

        // Текст помощи приходит с сервера, чтобы правку текста не нужно было
        // разворачивать вместе с фронтом. Публичный (без сессии): помощь нужна
        // и в локальном режиме. Приоритет — help.txt рядом с базой, иначе
        // встроенный текст (HelpTextService.Default).
        g.MapGet("/help", (IConfiguration config) =>
            Results.Ok(new { text = HelpTextService.Load(config) }));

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

        // ---------- Друзья (только вошедшие) ----------

        // Друзья + входящие/исходящие запросы дружбы.
        g.MapGet("/friends", (IAppScope scope, FriendService svc) => Results.Ok(svc.List(scope.User.Id)));

        // Запрос дружбы: только друзья/участники ваших мероприятий не видны —
        // целевой пользователь не существует → «Пользователь не найден» (400).
        g.MapPost("/friends/request", async (IAppScope scope, FriendService svc, UserService users, AddFriendPayload? payload) =>
        {
            var toUserId = payload?.ToUserId;
            if (toUserId is null || toUserId == Guid.Empty)
            {
                var byEmail = await users.FindUserIdByTextAsync(payload?.Email, scope.User.Id);
                if (byEmail is null)
                {
                    return Results.BadRequest(new { message = "Укажите toUserId, email или имя зарегистрированного пользователя." });
                }

                toUserId = byEmail;
            }

            svc.Request(scope.User.Id, toUserId.Value);
            return Results.Ok(new { status = "sent" });
        });

        // Принять входящий запрос (fromUserId — кто зовёт).
        g.MapPost("/friends/{fromUserId:guid}/accept", (IAppScope scope, Guid fromUserId, FriendService svc) =>
            Results.Ok(svc.Accept(scope.User.Id, fromUserId)));

        // Отклонить входящий запрос (строка остаётся declined — история).
        g.MapPost("/friends/{fromUserId:guid}/decline", (IAppScope scope, Guid fromUserId, FriendService svc) =>
            Results.Ok(svc.Decline(scope.User.Id, fromUserId)));

        // Убрать из друзей (для обоих направлений).
        g.MapDelete("/friends/{otherUserId:guid}", (IAppScope scope, Guid otherUserId, FriendService svc) =>
            Results.Ok(svc.Remove(scope.User.Id, otherUserId)));

        // Отменить свой исходящий запрос дружбы (pending) — строка удаляется.
        g.MapDelete("/friends/request/{toUserId:guid}", (IAppScope scope, Guid toUserId, FriendService svc) =>
            Results.Ok(svc.Cancel(scope.User.Id, toUserId)));

        // Поиск пользователей: совпадение по имени или email среди зарегистрированных
        // (кандидаты ограничены UserService.SearchCandidateLimit), приоритет — совпадение
        // с начала строки, затем друзья; не более 10. Пустой q — пустой список.
        // Каталога всех пользователей нет: UI показывает только найденное.
        g.MapGet("/users", async (IAppScope scope, UserService users, [FromQuery] string? q) =>
            Results.Ok(await users.SearchPeopleAsync(q, scope.User.Id)));

        // ---------- Мероприятия (только вошедшие) ----------

        // Список мероприятий пользователя (в порядке создания).
        // Страница мероприятия: видит владелец и член (зритель — чтение, без «менять»); посторонний — 404.
        g.MapGet("/events/{id:guid}", (IAppScope scope, Guid id, EventService svc, SettingsService settings) =>
        {
            var ev = svc.GetOwnedOrMember(scope.User.Id, id);
            if (ev is null) return Results.NotFound(new { message = "Мероприятие не найдено." });
            var canEdit = svc.CanEdit(scope.User.Id, id);
            return Results.Ok(new
            {
                id = ev.Id,
                name = ev.Name,
                canEdit,
                defaultParticipantRole = ev.DefaultParticipantRole ?? "viewer",
                updatedAtUtc = ev.UpdatedAtUtc
            });
        });

        g.MapGet("/events", (IAppScope scope, EventService svc) =>
            Results.Ok(svc.List(scope.User.Id)));

        // Мероприятия, куда можно пригласить пользователя: у меня есть право
        // редактирования (владелец или член-редактор), а у него ещё нет строки
        // участника. Список для окна «Пригласить на мероприятие» в панели «Друзья».
        g.MapGet("/events/invitable", (IAppScope scope, EventService svc, [FromQuery] Guid? userId) =>
        {
            if (userId is null)
            {
                return Results.Json(new { message = "Укажите пользователя (userId)." }, statusCode: 400);
            }

            return Results.Ok(svc.Invitable(scope.User.Id, userId.Value));
        });

        // Создание мероприятия (название опциональное, до 100 символов).
        g.MapPost("/events", (IAppScope scope, EventService svc, CreateEventPayload? payload) =>
        {
            var ev = svc.Create(scope.User.Id, payload?.Name, payload?.DefaultParticipantRole);
            return Results.Created($"/api/events/{ev.Id}", ev);
        });

        // Переименование мероприятия.
        g.MapPatch("/events/{id:guid}", (IAppScope scope, Guid id, EventService svc, RenameEventPayload? payload) =>
            Results.Ok(svc.Rename(scope.User.Id, id, payload?.Name)));

        // Список членов мероприятия (шаринг): владелец + назначенные роли; 404 несуществующее,
        // 403 не владелец/не член. Видят владелец и любой член (роли возвращаются для решения UI).
        g.MapGet("/events/{id:guid}/members", (IAppScope scope, Guid id, EventService svc) =>
        {
            try
            {
                if (!svc.ExistsForUser(scope.User.Id, id))
                {
                    return Results.NotFound(new { message = "Мероприятие не найдено." });
                }

                return Results.Ok(svc.ListMembers(scope.User.Id, id));
            }
            catch (Exception ex)
            {
                return Results.Problem(ex.Message);
            }
        });

        // Выдать/сменить роль члена (только владелец): { userId, role: viewer|editor }.
        // roles: числовой ID существующего пользователя; owner-роль и self-demote защищены сервисом.
        g.MapPost("/events/{id:guid}/members", (IAppScope scope, Guid id, EventService svc, AddEventMemberPayload? payload) =>
        {
            var deny = svc.RequireEditAccess(scope.User.Id, id);
            if (deny.HasValue) return Results.Json(new { message = deny.Value.Message }, statusCode: deny.Value.Code);
            var target = payload?.UserId;
            if (target is null || target == Guid.Empty)
            {
                return Results.BadRequest(new { message = "userId обязателен." });
            }

            try
            {
                var role = svc.AddOrUpdateMember(scope.User.Id, id, target.Value, payload?.Role);
                return Results.Ok(new { role });
            }
            catch (ValidationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        });

        // Отозвать доступ члена (только владелец; sole-owner себя не снять).
        g.MapDelete("/events/{id:guid}/members/{userId:guid}", (IAppScope scope, Guid id, Guid userId, EventService svc) =>
        {
            if (!svc.ExistsForUser(scope.User.Id, id))
            {
                return Results.NotFound(new { message = "Мероприятие не найдено." });
            }

            try
            {
                svc.RemoveMember(scope.User.Id, id, userId);
                return Results.NoContent();
            }
            catch (ValidationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        });

        // Добавить друга (или пользователя с доступом) участником: снимок UserId + роль по умолчанию.
        g.MapPost("/events/{id:guid}/participants/from-user", (IAppScope scope, Guid id, EventService svc, ParticipantFromUserPayload? payload) =>
        {
            var target = payload?.UserId;
            if (target is null || target == Guid.Empty)
            {
                return Results.BadRequest(new { message = "userId обязателен." });
            }

            try
            {
                var pid = svc.AddParticipantFromUser(scope.User.Id, id, target.Value);
                return Results.Created($"/api/events/{id}/participants/{pid}", pid);
            }
            catch (ValidationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        });

        // Удаление мероприятия вместе с его участниками и настройками.
        g.MapDelete("/events/{id:guid}", (IAppScope scope, Guid id, EventService svc) =>
        {
            svc.Delete(scope.User.Id, id);
            return Results.NoContent();
        });

        // Пригласить по email/логину: { email, role: viewer|editor } (владелец/редактор).
        g.MapPost("/events/{id:guid}/share", (IAppScope scope, Guid id, EventService svc, UserService users, ShareEventPayload? payload) =>
        {
            var deny = svc.RequireEditAccess(scope.User.Id, id);
            if (deny.HasValue) return Results.Json(new { message = deny.Value.Message }, statusCode: deny.Value.Code);
            var target = users.GetByEmailOrDisplay(payload?.Email ?? string.Empty);
            if (target is null) return Results.NotFound(new { message = "Пользователь не найден." });
            try { svc.InviteShare(scope.User.Id, id, target.Id, payload?.Role); }
            catch (ValidationException ex) { return Results.BadRequest(new { message = ex.Message }); }
            return Results.Ok(new { role = payload?.Role ?? "viewer" });
        });

        // Мои ожидающие приглашения (строки EventMembers.Pending для меня): для панели «Друзья → Приглашения».
        g.MapGet("/events/mine/pending", (IAppScope scope, EventService svc) =>
        {
            return Results.Ok(svc.ListPendingFor(scope.User.Id));
        });

        // Принять приглашение (вступить в мероприятие по факту наличия строки роли).
        g.MapPost("/events/{id:guid}/share/accept", (IAppScope scope, Guid id, EventService svc) =>
        {
            try { svc.AcceptShare(scope.User.Id, id); return Results.Ok(new { joined = true }); }
            catch (ValidationException ex) { return Results.BadRequest(new { message = ex.Message }); }
        });

        // Отклонить приглашение (удалить строку-приглашение; действующего члена не выгоняет).
        g.MapPost("/events/{id:guid}/share/decline", (IAppScope scope, Guid id, EventService svc) =>
        {
            svc.RemoveShare(scope.User.Id, id, onlyPending: true);
            return Results.Ok(new { declined = true });
        });

        // Покинуть мероприятие (отозвать своё вступление; владелец не может — он владелец).
        g.MapDelete("/events/{id:guid}/share/me", (IAppScope scope, Guid id, EventService svc) =>
        {
            svc.RemoveShare(scope.User.Id, id);
            return Results.NoContent();
        });

        // ---------- Участники мероприятия (только вошедшие) ----------

        g.MapGet("/events/{eventId:guid}/participants", (IAppScope scope, Guid eventId, EventService events, ParticipantService svc) =>
        {
            var ev = events.GetOwnedOrMember(scope.User.Id, eventId);
            if (ev is null) return Results.NotFound(new { message = "Мероприятие не найдено." });
            var list = svc.List(eventId);
            return Results.Ok(new
            {
                @event = new { id = ev.Id, name = ev.Name, ownerUserId = ev.OwnerUserId },
                // myUserId — чтобы каждый зритель/гость видел свою строку в списке.
                myUserId = scope.User.Id,
                count = list.Count,
                maxParticipants = ParticipantInput.MaxParticipants,
                participants = list
                    .Select(p => new { id = p.Id, name = p.Name, paidAmount = p.PaidAmount, noShare = p.NoShare, position = p.Position, role = p.Role, userId = p.UserId })
                    .ToList(),
            });
        });

        // Добавить участника. С userId — привязка к аккаунту (друг): строка видна
        // добавившему сразу, пользователю уходит приглашение (pending); отклонение
        // приглашения не удаляет его из списка участников.
        g.MapPost("/events/{eventId:guid}/participants", (IAppScope scope, Guid eventId, EventService events, ParticipantService svc, CreateParticipantPayload payload) =>
        {
            var deny = events.RequireEditAccess(scope.User.Id, eventId);
            if (deny.HasValue)
            {
                return Results.Json(new { message = deny.Value.Message }, statusCode: deny.Value.Code);
            }

            var (p, invited) = svc.Create(eventId, payload, scope.User.Id, payload.UserId);
            return Results.Created($"/api/events/{eventId}/participants/{p.Id}",
                new ParticipantDto(p.Id, p.Name, p.PaidAmount, p.NoShare, p.Position, p.Role, p.UserId, invited));
        });

        g.MapPatch("/events/{eventId:guid}/participants/{id:guid}", (IAppScope scope, Guid eventId, Guid id, EventService events, ParticipantService svc, UpdateParticipantPayload payload) =>
        {
            var deny = events.RequireEditAccess(scope.User.Id, eventId);
            if (deny.HasValue)
            {
                return Results.Json(new { message = deny.Value.Message }, statusCode: deny.Value.Code);
            }

            var p = svc.Update(eventId, id, payload);
            return Results.Ok(new ParticipantDto(p.Id, p.Name, p.PaidAmount, p.NoShare, p.Position, p.Role, p.UserId));
        });

        g.MapDelete("/events/{eventId:guid}/participants/{id:guid}", (IAppScope scope, Guid eventId, Guid id, EventService events, ParticipantService svc) =>
        {
            var deny = events.RequireEditAccess(scope.User.Id, eventId);
            if (deny.HasValue)
            {
                return Results.Json(new { message = deny.Value.Message }, statusCode: deny.Value.Code);
            }

            svc.Delete(eventId, id);
            return Results.NoContent();
        });

        // ---------- Настройки мероприятия (только вошедшие) ----------

        g.MapGet("/events/{eventId:guid}/settings", (IAppScope scope, Guid eventId, EventService events, SettingsService settings) =>
        {
            events.GetOwned(scope.User.Id, eventId);
            return Results.Ok(new SettingsDto { RoundingMode = settings.GetRoundingMode(eventId) });
        });

        g.MapPut("/events/{eventId:guid}/settings", (IAppScope scope, Guid eventId, EventService events, SettingsService settings, UpdateSettingsPayload payload) =>
        {
            events.GetOwned(scope.User.Id, eventId);
            var mode = settings.SetRoundingMode(eventId, payload.RoundingMode);
            return Results.Ok(new SettingsDto { RoundingMode = mode });
        });

        // ---------- Синхронизация локальных данных (только вошедшие) ----------

        // Снапшот из localStorage: ДОБАВЛЯЕТ мероприятия в профиль
        // (существующие не удаляются); пустой снапшот — 400.
        

        g.MapPost("/me/display-name", async (IAppScope scope, UserService users, DisplayNamePayload payload) =>
        {
            try
            {
                var name = await users.SetDisplayNameAsync(scope.User.Id, payload.Name);
                return Results.Ok(new { displayName = name });
            }
            catch (ValidationException e)
            {
                return Results.BadRequest(new { error = e.Message });
            }
        });

        g.MapPost("/sync", (IAppScope scope, SyncService svc, SyncRequest payload) =>
            Results.Ok(svc.Import(scope, payload)));

        // ---------- Расчёт ----------

        // Явный список (локальный режим, нет сессии) — чистый расчёт без
        // базы. По eventId — данные мероприятия владельца (иначе 401/404).
        g.MapPost("/split", (SplitService svc, IServiceProvider sp, SplitRequest request) =>
        {
            if (request.Participants is not null)
            {
                return Results.Ok(svc.Compute(Guid.Empty, request));
            }

            if (request.EventId is null || request.EventId == Guid.Empty)
            {
                throw new ValidationException("Укажите список участников или eventId мероприятия.");
            }

            var scope = sp.GetRequiredService<IAppScope>(); // 401 без сессии
            var events = sp.GetRequiredService<EventService>();
            events.GetOwned(scope.User.Id, request.EventId.Value); // 404, если чужое
            return Results.Ok(svc.Compute(request.EventId.Value, request));
        });

        return app;
    }
}
