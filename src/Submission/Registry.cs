using System.Text.RegularExpressions;
using Dapper;
using Npgsql;
using VyshBuild;

sealed class Registry(NpgsqlDataSource source, IHttpClientFactory clients)
{
    private static readonly Regex Name = new(@"\A[A-ZА-ЯЁ][a-zа-яё]*(?:[ -][A-ZА-ЯЁ][a-zа-яё]*)*\z", RegexOptions.CultureInvariant);
    private record StudentName(string FirstName, string LastName, string Patronymic);
    private const string Fields = "submissionid,studentid,assignmentid,submittedat,registrationnumber,reportstatus,success,score";
    public async Task<IResult> Student(Identity data, CancellationToken ct)
    {
        await using var db = await source.OpenConnectionAsync(ct);
        var lookup = "SELECT firstname,lastname,patronymic FROM students WHERE studentid=@StudentId";
        var existing = await db.QuerySingleOrDefaultAsync<StudentName>(lookup, data);
        if (existing == null)
        {
            if (data.FirstName == null || data.LastName == null)
                throw new Failure(422, "Для нового студента нужны имя и фамилия.");
            var patronymic = data.Patronymic ?? "-";
            if (!Name.IsMatch(data.FirstName) || !Name.IsMatch(data.LastName) || (patronymic != "-" && !Name.IsMatch(patronymic)))
                throw new Failure(422, "Проверьте ФИО: каждая часть начинается с заглавной буквы.");
            await db.ExecuteAsync("""
                INSERT INTO students VALUES (@StudentId,@FirstName,@LastName,@patronymic)
                ON CONFLICT DO NOTHING
                """, new { data.StudentId, data.FirstName, data.LastName, patronymic });
            existing = await db.QuerySingleAsync<StudentName>(lookup, data);
        }
        if (data.FirstName != null && data.FirstName != existing.FirstName) throw new Failure(409, "Конфликт поля firstName.");
        if (data.LastName != null && data.LastName != existing.LastName) throw new Failure(409, "Конфликт поля lastName.");
        if (data.Patronymic != null && data.Patronymic != existing.Patronymic) throw new Failure(409, "Конфликт поля patronymic.");
        return Results.NoContent();
    }

    public async Task<Attempt> Register(Guid id, Identity data, CancellationToken ct)
    {
        await using var db = await source.OpenConnectionAsync(ct);
        await db.ExecuteAsync("""
            INSERT INTO submissions(submissionid,studentid,assignmentid) VALUES (@id,@StudentId,@AssignmentId)
            ON CONFLICT DO NOTHING
            """, new { id, data.StudentId, data.AssignmentId });
        var attempt = await Read(db, id);
        if (attempt.StudentId != data.StudentId) throw new Failure(409, "Конфликт поля studentId.");
        if (attempt.AssignmentId != data.AssignmentId) throw new Failure(409, "Конфликт поля assignmentId.");
        return attempt;
    }
    private static async Task<Attempt> Read(NpgsqlConnection db, Guid id) =>
        await db.QuerySingleOrDefaultAsync<Attempt>($"SELECT {Fields} FROM submissions WHERE submissionid=@id", new { id })
            ?? throw new Failure(404, "Попытка ещё не зарегистрирована.");

    public async Task<Attempt> Get(Guid id, CancellationToken ct)
    {
        await using var db = await source.OpenConnectionAsync(ct);
        return await Read(db, id);
    }

    public async Task<Attempt> Complete(Guid id, CancellationToken ct)
    {
        var attempt = await Get(id, ct);
        if (attempt.ReportStatus == "Done") return attempt;
        using var analyze = clients.CreateClient("Analyze");
        using var response = await analyze.PostAsync($"reports/{id}?assignmentId={Uri.EscapeDataString(attempt.AssignmentId)}", null, ct);
        var summary = await response.Value<Summary>(ct);
        if (summary.SubmissionId != id) throw new Failure(502, "Analyze вернул результат другой попытки.");
        await using var db = await source.OpenConnectionAsync(ct);
        await db.ExecuteAsync("UPDATE submissions SET reportstatus='Done',success=@Success,score=@Score WHERE submissionid=@id AND reportstatus='Pending'",
            new { id, summary.Success, summary.Score });
        return await Read(db, id);
    }

    public async Task<IEnumerable<Attempt>> List(string? student, string? assignment, string? mode, string? scope,
        DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
    {
        mode ??= "all"; scope ??= "student";
        if (mode is not ("all" or "last" or "best") || scope is not ("student" or "overall"))
            throw new Failure(400, "Допустимы mode=all|last|best и scope=student|overall.");
        if (mode != "all" && student != null && assignment == null)
            throw new Failure(400, "Для last/best укажите assignmentId.");
        if (from > to) throw new Failure(400, "Начало периода позже окончания.");
        string order = (mode == "best" ? "score DESC," : "") + "submittedat DESC,registrationnumber DESC";
        var partition = scope == "student" ? "PARTITION BY studentid" : "";
        var sql = $"""
            SELECT {Fields} FROM (
              SELECT {Fields},row_number() OVER ({partition} ORDER BY {order}) AS rank
              FROM submissions WHERE (CAST(@student AS text) IS NULL OR studentid=@student)
                AND (CAST(@assignment AS text) IS NULL OR assignmentid=@assignment)
                AND (CAST(@start AS timestamptz) IS NULL OR submittedat>=@start)
                AND (CAST(@finish AS timestamptz) IS NULL OR submittedat<=@finish)
                AND (@mode<>'best' OR reportstatus='Done')
            ) ranked WHERE (@mode='all' OR rank=1) ORDER BY {order}
            """;
        await using var db = await source.OpenConnectionAsync(ct);
        return await db.QueryAsync<Attempt>(new CommandDefinition(sql, new { student, assignment, start = from?.UtcDateTime, finish = to?.UtcDateTime, mode }, cancellationToken: ct));
    }
}
