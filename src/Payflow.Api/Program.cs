using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Payflow.Api;
using Payflow.Api.Data;
using Payflow.Api.Models;
using Payflow.Api.Services;
using Payflow.Core;

var builder = WebApplication.CreateBuilder(args);

// Ожидаемые ошибки API (401 без сессии, 400 валидации, 404) проходят через
// ExceptionHandlerMiddleware, а тот пишет каждое такое исключение со всем
// стеком на уровне Error: на каждой загрузке страницы без входа лог забивается
// «анонимным» шумом. Фильтр убирает шум этой категории; настоящие
// необработанные исключения по-прежнему пишутся через LogError в обработчике
// ниже — у него своя категория (Program), фильтр на него не действует.
builder.Logging.AddFilter(
    "Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware", LogLevel.Critical);

builder.Services.AddSystemd();

var connectionString = builder.Configuration.GetConnectionString("Payflow")
                       ?? "Data Source=payflow.db";

builder.Services.AddDbContext<PayflowDbContext>(o => o.UseSqlite(connectionString));

builder.Services.AddHttpContextAccessor();
builder.Services.AddHttpClient();

// OAuth 2.0 (Яндекс ID): секция "YandexOAuth" в appsettings.json.
builder.Services.Configure<YandexOAuthOptions>(builder.Configuration.GetSection("YandexOAuth"));
builder.Services.AddSingleton<IIdentityProvider, YandexIdentityProvider>();
builder.Services.AddScoped<OAuthSessionService>();

builder.Services.AddScoped<EventService>();
builder.Services.AddScoped<ParticipantService>();
builder.Services.AddScoped<SplitService>();
builder.Services.AddScoped<SettingsService>();
    builder.Services.AddScoped<SyncService>();
    builder.Services.AddScoped<FriendService>();

// Данные — только для вошедшего: пользователь из cookie-сессии.
builder.Services.AddScoped<IAppScope, SessionAppScope>();
builder.Services.AddScoped<UserService>();

builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new RoundingModeJsonConverter()));

var app = builder.Build();

// Чистая база: применяем миграции. Пользователей и seed-данных нет:
// учётные записи создаются при первой авторизации через провайдера.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<PayflowDbContext>();
    db.Database.Migrate();
}

// Понятные ошибки API на русском; необработанные — 500 без деталей.
app.UseExceptionHandler(err =>
{
    err.Run(async ctx =>
    {
        var ex = ctx.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
        (int status, string message) = ex switch
        {
            SessionRequiredException => (StatusCodes.Status401Unauthorized, "Требуется вход в аккаунт."),
            ValidationException ve => (StatusCodes.Status400BadRequest, ve.Message),
            NotFoundException nf => (StatusCodes.Status404NotFound, nf.Message),
            BadHttpRequestException => (StatusCodes.Status400BadRequest, "Некорректный запрос."),
            _ => (StatusCodes.Status500InternalServerError, "Внутренняя ошибка приложения. Попробуйте ещё раз."),
        };

        if (ex is not (SessionRequiredException or ValidationException or NotFoundException or BadHttpRequestException))
        {
            ctx.RequestServices.GetRequiredService<ILogger<Program>>().LogError(ex, "Необработанная ошибка: {Path}", ctx.Request.Path);
        }

        ctx.Response.Clear();
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        await ctx.Response.WriteAsJsonAsync(new { error = message });
    });
});

app.UseStaticFiles();
app.MapPayflow();
app.MapFallbackToFile("index.html");

app.Run();

/// <summary>RoundingMode в JSON — стабильная строка («up1», «nearest1», …), а не число.</summary>
public sealed class RoundingModeJsonConverter : JsonConverter<RoundingMode>
{
    public override RoundingMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number)
        {
            return reader.GetInt32() switch
            {
                0 => RoundingMode.NoRounding,
                1 => RoundingMode.UpTo1Rouble,
                2 => RoundingMode.Nearest1Rouble,
                3 => RoundingMode.UpTo10Roubles,
                4 => RoundingMode.UpTo100Roubles,
                _ => throw new JsonException("Недопустимое значение режима округления."),
            };
        }

        var raw = reader.GetString();
        if (RoundingModeInfo.TryParseWire(raw, out var mode))
        {
            return mode;
        }

        throw new JsonException($"Недопустимое значение режима округления: {raw}.");
    }

    public override void Write(Utf8JsonWriter writer, RoundingMode value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(RoundingModeInfo.ToWire(value));
    }
}

/// <summary>Точка входа для WebApplicationFactory в тестах.</summary>
public partial class Program;
