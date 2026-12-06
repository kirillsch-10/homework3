using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using System.Net.Http.Json;

namespace VyshBuild;

public static class Hosting
{
    public const long MaxFile = 100_000_000;
    public static void Database(this WebApplicationBuilder builder) =>
        builder.Services.AddSingleton(NpgsqlDataSource.Create(builder.Configuration.GetConnectionString("Database")
            ?? throw new InvalidOperationException("Не задана ConnectionStrings:Database")));

    public static void Peer(this WebApplicationBuilder builder, string name) =>
        builder.Services.AddHttpClient(name, client =>
        {
            client.BaseAddress = new Uri(builder.Configuration[$"Services:{name}"] ?? $"http://{name.ToLowerInvariant()}:8080/");
            client.Timeout = Timeout.InfiniteTimeSpan;
        });

    public static void UseErrors(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            context.Items[typeof(Hosting)] = context.RequestAborted;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            context.RequestAborted = timeout.Token;
            try { await next(); }
            catch (Exception e) when (!context.Response.HasStarted)
            {
                RestoreClientToken(context);
                var (code, message) = e switch
                {
                    Failure f => (f.Status, f.Message),
                    BadHttpRequestException b => (b.StatusCode, "Некорректный запрос."),
                    OperationCanceledException => (504, "Истекло время ожидания."),
                    HttpRequestException or NpgsqlException or IOException => (503, "Зависимый сервис или хранилище недоступны."),
                    _ => (500, "Внутренняя ошибка сервиса.")
                };
                if (code >= 500) app.Logger.LogError(e, "Ошибка при обработке {Path}", context.Request.Path);
                context.Response.StatusCode = code;
                await context.Response.WriteAsJsonAsync(new Problem(message), CancellationToken.None);
            }
        });
        app.MapGet("/health", () => Results.Ok());
    }

    public static void RestoreClientToken(HttpContext context) =>
        context.RequestAborted = (CancellationToken)context.Items[typeof(Hosting)]!;

    public static async Task RequireSuccess(this HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var body = await response.Content.ReadAsStringAsync(ct);
        string? message = null;
        try { message = System.Text.Json.JsonSerializer.Deserialize<Problem>(body, JsonOptions)?.Message; }
        catch (System.Text.Json.JsonException) { }
        throw new Failure((int)response.StatusCode, message ?? $"Сервис вернул HTTP {(int)response.StatusCode}.");
    }

    public static readonly System.Text.Json.JsonSerializerOptions JsonOptions = new(System.Text.Json.JsonSerializerDefaults.Web);
    public static async Task<T> Value<T>(this HttpResponseMessage response, CancellationToken ct)
    {
        await response.RequireSuccess(ct);
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct) ?? throw new Failure(502, "Пустой ответ сервиса.");
    }
}
