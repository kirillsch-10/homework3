using Dapper;
using Npgsql;
using VyshBuild;

var builder = WebApplication.CreateBuilder(args);
builder.Database();
builder.Peer("Store");
builder.Services.AddSingleton<IArtifactAnalyzer, CSharpAnalyzer>();
builder.Services.AddSingleton<Reports>();
var app = builder.Build();
app.UseErrors();
await using (var db = await app.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync())
    await db.ExecuteAsync("""
        CREATE TABLE IF NOT EXISTS reports(submissionid uuid PRIMARY KEY, version text NOT NULL,
            completedat timestamptz NOT NULL, report jsonb NOT NULL)
        """);
app.MapGet("/reports/{id:guid}", async (Guid id, Reports reports, CancellationToken ct) =>
    await reports.Find(id, ct) ?? throw new Failure(404, "Отчёт ещё не сохранён."));
app.MapPost("/reports/{id:guid}", async (Guid id, string assignmentId, Reports reports, CancellationToken ct) =>
{
    var report = await reports.GetOrCreate(id, assignmentId, ct);
    return new Summary(id, report.Success, report.Score);
});
app.Run();
