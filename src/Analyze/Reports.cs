using System.Collections.Concurrent;
using System.Text.Json;
using Dapper;
using Npgsql;
using VyshBuild;

sealed class Reports(NpgsqlDataSource source, IHttpClientFactory clients, IConfiguration config,
    IEnumerable<IArtifactAnalyzer> analyzers, IHostApplicationLifetime lifetime)
{
    private readonly Dictionary<string, IArtifactAnalyzer> profiles = analyzers.ToDictionary(a => a.Profile);
    private readonly ConcurrentDictionary<Guid, Lazy<Task<BuildReport>>> running = new();

    public async Task<BuildReport?> Find(Guid id, CancellationToken ct)
    {
        await using var db = await source.OpenConnectionAsync(ct);
        var json = await db.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT report::text FROM reports WHERE submissionid=@id", new { id }, cancellationToken: ct));
        return json == null ? null : JsonSerializer.Deserialize<BuildReport>(json, Hosting.JsonOptions);
    }

    public async Task<BuildReport> GetOrCreate(Guid id, string assignment, CancellationToken ct)
    {
        var existing = await Find(id, ct);
        if (existing != null) return existing;
        var job = running.GetOrAdd(id, _ => new Lazy<Task<BuildReport>>(() => Run(id, assignment)));
        return await job.Value.WaitAsync(ct);
    }

    private async Task<BuildReport> Run(Guid id, string assignment)
    {
        var ct = lifetime.ApplicationStopping;
        try
        {
            var existing = await Find(id, ct);
            if (existing != null) return existing;
            var profile = config.GetSection("Assignments").GetChildren()
                .FirstOrDefault(section => section.Key == assignment)?.Value;
            if (profile == null || !profiles.TryGetValue(profile, out var analyzer))
                throw new Failure(503, "Для задания не настроен профиль проверки.");
            using var store = clients.CreateClient("Store");
            using var response = await store.GetAsync($"files/{id}/content", HttpCompletionOption.ResponseHeadersRead, ct);
            await response.RequireSuccess(ct);
            var disposition = response.Content.Headers.ContentDisposition;
            var name = disposition?.FileNameStar ?? disposition?.FileName?.Trim('"') ?? throw new Failure(502, "Store не вернул имя файла.");
            using var data = TempFile.Open();
            await response.Content.CopyToAsync(data, ct);
            data.Position = 0;
            var result = analyzer.Analyze(id, name, data, ct);
            await using var db = await source.OpenConnectionAsync(ct);
            await db.ExecuteAsync("""
                INSERT INTO reports VALUES (@id,@RuleVersion,@CompletedAt,CAST(@json AS jsonb))
                ON CONFLICT DO NOTHING
                """, new { id, result.RuleVersion, result.CompletedAt, json = JsonSerializer.Serialize(result, Hosting.JsonOptions) });
            return (await Find(id, ct))!;
        }
        finally { running.TryRemove(id, out _); }
    }
}
