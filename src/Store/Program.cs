using Dapper;
using Npgsql;
using VyshBuild;

var builder = WebApplication.CreateBuilder(args);
builder.Database();
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = Hosting.MaxFile);
builder.Services.AddSingleton<IArtifactStorage, ArtifactStorage>();
var app = builder.Build();
app.UseErrors();
await using (var db = await app.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync())
    await db.ExecuteAsync("""
        CREATE TABLE IF NOT EXISTS files (
          submissionid uuid PRIMARY KEY, filename text NOT NULL, path text NOT NULL,
          state text NOT NULL CHECK(state IN ('Uploading','Done')), size bigint, sha256 text)
        """);
app.MapPut("/files/{id:guid}", async (Guid id, string name, HttpRequest request, IArtifactStorage storage, CancellationToken ct) =>
    await storage.Save(id, name, request.Body, ct));
app.MapGet("/files/{id:guid}", async (Guid id, IArtifactStorage storage, CancellationToken ct) =>
    await storage.Metadata(id, ct));
app.MapGet("/files/{id:guid}/content", async (Guid id, IArtifactStorage storage, CancellationToken ct) =>
{
    var (file, stream) = await storage.Open(id, ct);
    return Results.File(stream, "application/octet-stream", file.FileName);
});
app.Run();
