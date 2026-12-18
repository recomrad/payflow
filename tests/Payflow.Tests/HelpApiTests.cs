using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Payflow.Tests;

/// <summary>
/// Помощь: GET /api/help отдаёт текст с сервера, поэтому правку текста не нужно
/// разворачивать вместе с фронтом. Эндпоинт публичный (без сессии): помощь нужна
/// и в локальном режиме. Приоритет источников: help.txt рядом с базой данных →
/// встроенный текст (HelpTextService.Default). Файл читается на каждый запрос —
/// правка видна сразу, без перезапуска.
/// </summary>
public sealed class HelpApiTests : IDisposable
{
    private readonly string _dir;
    private readonly WebApplicationFactory<Program> _factory;

    public HelpApiTests()
    {
        // Отдельный каталог на тест: help.txt ищется рядом с базой, а общий
        // temp-каталог мог содержать файл от другого теста.
        _dir = Path.Combine(Path.GetTempPath(), "payflow-help-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _factory = PayflowTestApp.CreateFactory(Path.Combine(_dir, "payflow.db")).Factory;
    }

    public void Dispose()
    {
        _factory.Dispose();
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private sealed record HelpPayload(string Text);

    private async Task<string> HelpTextAsync()
    {
        using var client = _factory.CreateClient(); // без входа: помощь публичная
        var resp = await client.GetAsync("/api/help");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var payload = await resp.Content.ReadFromJsonAsync<HelpPayload>(TestJson.Options);
        Assert.NotNull(payload);
        return payload.Text;
    }

    [Fact]
    public async Task Help_ReturnsBundledText_WithoutSession()
    {
        var text = await HelpTextAsync();
        Assert.False(string.IsNullOrWhiteSpace(text));
        Assert.Contains("совместных расходов", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Пересчитать", text);
    }

    /// <summary>Файл рядом с базой переопределяет встроенный текст.</summary>
    [Fact]
    public async Task Help_OverrideFileNextToDbWins()
    {
        File.WriteAllText(Path.Combine(_dir, "help.txt"), "Правка текста без разворота фронта.");
        Assert.Equal("Правка текста без разворота фронта.", await HelpTextAsync());
    }

    /// <summary>Чтение на каждый запрос: правка видна без перезапуска сервиса.</summary>
    [Fact]
    public async Task Help_OverrideIsReadPerRequest()
    {
        File.WriteAllText(Path.Combine(_dir, "help.txt"), "Первая версия");
        Assert.Equal("Первая версия", await HelpTextAsync());

        File.WriteAllText(Path.Combine(_dir, "help.txt"), "Вторая версия");
        Assert.Equal("Вторая версия", await HelpTextAsync());
    }

    /// <summary>Снятый режим «вверх до 1000 ₽» в помощи упоминаться не должен:
    /// бэкенд его не поддерживает (RoundingModeInfo.TryParseWire → false).</summary>
    [Fact]
    public async Task Help_MentionsOnlySupportedRoundingModes()
    {
        var text = await HelpTextAsync();
        Assert.DoesNotContain("1000", text);
        Assert.Contains("100 ₽", text);
    }

    /// <summary>Пустой файл не остаётся «помощью» — берётся встроенный текст.</summary>
    [Fact]
    public async Task Help_EmptyOverrideFallsBackToBundled()
    {
        File.WriteAllText(Path.Combine(_dir, "help.txt"), "   \n  ");
        var text = await HelpTextAsync();
        Assert.Contains("совместных расходов", text, StringComparison.OrdinalIgnoreCase);
    }
}