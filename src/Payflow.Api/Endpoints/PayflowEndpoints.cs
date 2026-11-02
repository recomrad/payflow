using Payflow.Api.Models;
using Payflow.Api.Services;

namespace Payflow.Api;

/// <summary>
/// REST-эндпоинты приложения. Все проверки прав и валидация — на сервере:
/// доступ к данным ограничен владельцем мероприятия (IAppScope);
/// лимит 100 участников, допустимые имена и суммы проверяются в сервисах.
/// </summary>
public static class PayflowEndpoints
{
    public static IEndpointRouteBuilder MapPayflow(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api").WithTags("Payflow");

        // ---- Состояние сессии: авторизован ли пользователь ----
        // v1: внешняя авторизация (Яндекс ID, OAuth 2.0) не настроена —
        // режим разработки, данные хранит клиент в localStorage браузера.
        // После включения OAuth этот же эндпоинт будет отдавать
        // authenticated=true и данные будут жить в базе (см. /api/sync).
        api.MapGet("/session", () =>
        {
            var info = new SessionInfo
            {
                Authenticated = false,
                Mode = "dev",
                UserId = null,
                UserName = null,
            };
            return Results.Ok(info);
        })
        .WithName("Session")
        .Produces<SessionInfo>(StatusCodes.Status200OK);

        // ---- Синхронизация снапшота localStorage → база ----
        api.MapPost("/sync", (SyncRequest payload, IAppScope scope, SyncService svc) =>
        {
            var s = scope.Resolve(default);
            var result = svc.Import(s, payload);
            return Results.Ok(result);
        })
        .WithName("Sync")
        .Produces<SyncResponse>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest);

        // ---- Сводка: мероприятие + участники (для отображения списка) ----
        api.MapGet("/participants", (IAppScope scope, ParticipantService svc) =>
        {
            var s = scope.Resolve(default);
            var list = svc.List(s.Event.Id)
                .Select(p => new ParticipantDto(p.Id, p.Name, p.PaidAmount, p.NoShare, p.Position))
                .ToList();

            return Results.Ok(new
            {
                Event = new { s.Event.Id, s.Event.Name },
                Count = list.Count,
                MaxParticipants = Payflow.Core.ParticipantInput.MaxParticipants,
                Participants = list,
            });
        })
        .WithName("ListParticipants")
        .Produces(StatusCodes.Status200OK);

        // ---- Создание участника ----
        api.MapPost("/participants", (CreateParticipantPayload payload, IAppScope scope, ParticipantService svc) =>
        {
            var s = scope.Resolve(default);
            var p = svc.Create(s, payload);
            return Results.Created($"/api/participants/{p.Id}", ToDto(p));
        })
        .WithName("CreateParticipant")
        .Produces(StatusCodes.Status201Created)
        .ProducesProblem(StatusCodes.Status400BadRequest);

        // ---- Обновление участника ----
        api.MapPatch("/participants/{participantId:guid}",
            (Guid participantId, UpdateParticipantPayload payload, IAppScope scope, ParticipantService svc) =>
            {
                var s = scope.Resolve(default);
                var p = svc.Update(s.Event.Id, participantId, payload);
                return Results.Ok(ToDto(p));
            })
            .WithName("UpdateParticipant")
            .Produces(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        // ---- Удаление участника ----
        api.MapDelete("/participants/{participantId:guid}",
            (Guid participantId, IAppScope scope, ParticipantService svc) =>
            {
                var s = scope.Resolve(default);
                svc.Delete(s.Event.Id, participantId);
                return Results.NoContent();
            })
            .WithName("DeleteParticipant")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound);

        // ---- Расчёт: доли, балансы, минимизированные переводы ----
        api.MapPost("/split", (SplitRequest request, IAppScope scope, SplitService svc) =>
        {
            var s = scope.Resolve(default);
            var result = svc.Compute(s.Event.Id, request);
            return Results.Ok(result);
        })
        .WithName("Split")
        .Produces(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest);

        // ---- Настройки (режим округления сохраняется между сессиями) ----
        api.MapGet("/settings", (SettingsService svc) =>
        {
            var dto = new SettingsDto { RoundingMode = svc.GetRoundingMode() };
            return Results.Ok(dto);
        })
        .WithName("GetSettings")
        .Produces(StatusCodes.Status200OK);

        api.MapPut("/settings", (UpdateSettingsPayload payload, SettingsService svc) =>
        {
            var mode = svc.SetRoundingMode(payload.RoundingMode);
            return Results.Ok(new SettingsDto { RoundingMode = mode });
        })
        .WithName("PutSettings")
        .Produces(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest);

        return app;
    }

    private static ParticipantDto ToDto(Data.EventParticipant p) =>
        new(p.Id, p.Name, p.PaidAmount, p.NoShare, p.Position);
}
