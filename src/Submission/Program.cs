using Dapper;
using Npgsql;
using VyshBuild;

var builder = WebApplication.CreateBuilder(args);
builder.Database();
builder.Peer("Analyze");
builder.Services.AddSingleton<Registry>();
var app = builder.Build();
app.UseErrors();
await using (var db = await app.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync())
    await db.ExecuteAsync("""
        CREATE TABLE IF NOT EXISTS students(studentid text PRIMARY KEY,firstname text NOT NULL,lastname text NOT NULL,patronymic text NOT NULL);
        CREATE TABLE IF NOT EXISTS submissions(
          submissionid uuid PRIMARY KEY,studentid text NOT NULL REFERENCES students, assignmentid text NOT NULL,
          submittedat timestamptz NOT NULL DEFAULT clock_timestamp(), registrationnumber bigint GENERATED ALWAYS AS IDENTITY UNIQUE,
          reportstatus text NOT NULL DEFAULT 'Pending', success boolean, score integer,
          CHECK ((reportstatus='Pending' AND success IS NULL AND score IS NULL) OR
                 (reportstatus='Done' AND success IS NOT NULL AND score IS NOT NULL AND score BETWEEN 0 AND 100)));
        CREATE INDEX IF NOT EXISTS by_assignment ON submissions(assignmentid,submittedat DESC,registrationnumber DESC);
        CREATE INDEX IF NOT EXISTS by_student ON submissions(studentid,assignmentid,submittedat DESC,registrationnumber DESC);
        """);
app.MapPut("/students", (Identity data, Registry registry, CancellationToken ct) => registry.Student(data, ct));
app.MapPut("/submissions/{id:guid}", (Guid id, Identity data, Registry registry, CancellationToken ct) => registry.Register(id, data, ct));
app.MapGet("/submissions/{id:guid}", (Guid id, Registry registry, CancellationToken ct) => registry.Get(id, ct));
app.MapPost("/submissions/{id:guid}/report", (Guid id, Registry registry, CancellationToken ct) => registry.Complete(id, ct));
app.MapGet("/students/{id}/submissions", (string id, string? assignmentId, string? mode, DateTimeOffset? from, DateTimeOffset? to, Registry registry, CancellationToken ct) =>
    registry.List(id, assignmentId, mode, null, from, to, ct));
app.MapGet("/assignments/{id}/reports", (string id, string? mode, string? scope, DateTimeOffset? from, DateTimeOffset? to, Registry registry, CancellationToken ct) =>
    registry.List(null, id, mode, scope, from, to, ct));
app.Run();
