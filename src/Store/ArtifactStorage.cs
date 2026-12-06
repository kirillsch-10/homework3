using Dapper;
using Npgsql;
using System.Security.Cryptography;
using VyshBuild;

interface IArtifactStorage
{
    Task<Artifact> Save(Guid id, string name, Stream body, CancellationToken ct);
    Task<Artifact> Metadata(Guid id, CancellationToken ct);
    Task<(Artifact, Stream)> Open(Guid id, CancellationToken ct);
}

sealed class ArtifactStorage(NpgsqlDataSource source, IConfiguration configuration) : IArtifactStorage
{
    private readonly string root = Directory.CreateDirectory(configuration["StoragePath"] ?? "artifacts").FullName;
    private static Task<Artifact?> Find(NpgsqlConnection db, Guid id) =>
        db.QuerySingleOrDefaultAsync<Artifact>("SELECT submissionid, filename, state, size, sha256 FROM files WHERE submissionid=@id", new { id });

    private static async Task<bool> TryLock(NpgsqlConnection db, Guid id) =>
        await db.ExecuteScalarAsync<bool>("SELECT pg_try_advisory_lock(hashtextextended(CAST(@id AS text), 0))", new { id });

    private sealed class UploadLock(NpgsqlConnection db, Guid id) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() =>
            await db.ExecuteAsync("SELECT pg_advisory_unlock(hashtextextended(CAST(@id AS text), 0))", new { id });
    }

    private string PathFor(Guid id) => Path.Combine(root, id.ToString("N"));

    private async Task<Artifact> Recover(NpgsqlConnection db, Artifact file, CancellationToken ct)
    {
        if (file.State == "Done" || file.Sha256 == null || !File.Exists(PathFor(file.SubmissionId))) return file;
        using var stream = File.OpenRead(PathFor(file.SubmissionId));
        if (stream.Length != file.Size || Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)) != file.Sha256)
            throw new Failure(503, "Требуется восстановление файла из хранилища.");
        return await Confirm(db, file);
    }

    private static async Task<Artifact> Confirm(NpgsqlConnection db, Artifact file)
    {
        await db.ExecuteAsync("UPDATE files SET state='Done' WHERE submissionid=@SubmissionId", file);
        return file with { State = "Done" };
    }

    public async Task<Artifact> Metadata(Guid id, CancellationToken ct)
    {
        await using var db = await source.OpenConnectionAsync(ct);
        var file = await Find(db, id) ?? throw new Failure(404, "Файл ещё не загружен.");
        if (file.State == "Done" || !await TryLock(db, id)) return file;
        await using var lease = new UploadLock(db, id);
        return await Recover(db, (await Find(db, id))!, ct);
    }

    public async Task<(Artifact, Stream)> Open(Guid id, CancellationToken ct)
    {
        var file = await Metadata(id, ct);
        if (file.State != "Done") throw new Failure(409, "Передача файла не завершена.");
        return (file, File.OpenRead(PathFor(id)));
    }

    public async Task<Artifact> Save(Guid id, string name, Stream body, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.Any(char.IsControl) ||
            name.Contains('/') || name.Contains('\\')) throw new Failure(400, "Некорректное имя файла.");
        await using var db = await source.OpenConnectionAsync(ct);
        if (!await TryLock(db, id)) throw new Failure(409, "Файл занят другой передачей. Продолжите с тем же ID.");
        await using var lease = new UploadLock(db, id);
        var path = PathFor(id);
        await db.ExecuteAsync("""
            INSERT INTO files(submissionid,filename,path,state) VALUES (@id,@name,@path,'Uploading')
            ON CONFLICT DO NOTHING
            """, new { id, name, path });
        var file = await Recover(db, (await Find(db, id))!, ct);
        if (file.FileName != name) throw new Failure(409, "Конфликт поля fileName.");
        var temporary = path + ".part";
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long size = 0;
            await using (var output = file.State == "Done" ? Stream.Null : File.Create(temporary))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await body.ReadAsync(buffer, ct)) != 0)
                {
                    size += read;
                    if (size > Hosting.MaxFile) throw new Failure(413, "Файл превышает 100 000 000 байт.");
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                }
                if (output is FileStream disk) disk.Flush(true);
            }
            var sha = Convert.ToHexString(hash.GetHashAndReset());
            if (file.State == "Done")
            {
                if (file.Size != size || file.Sha256 != sha) throw new Failure(409, "Конфликт содержимого файла.");
                return file;
            }
            await db.ExecuteAsync("UPDATE files SET size=@size,sha256=@sha WHERE submissionid=@id", new { id, size, sha });
            File.Move(temporary, path);
            return await Confirm(db, file with { Size = size, Sha256 = sha });
        }
        finally { File.Delete(temporary); }
    }
}
