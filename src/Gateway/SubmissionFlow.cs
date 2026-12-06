using VyshBuild;

sealed class SubmissionFlow(Backend backend)
{
    public async Task<IResult> Upload(Guid? routeId, HttpContext context)
    {
        var request = context.Request;
        var ct = context.RequestAborted;
        if (!request.HasFormContentType) throw new Failure(415, "Требуется multipart/form-data.");
        IFormCollection form;
        try { form = await request.ReadFormAsync(ct); }
        catch (InvalidDataException e) { throw new Failure(e.Message.Contains("limit", StringComparison.OrdinalIgnoreCase) ? 413 : 400, "Проверьте размер файла и формат multipart."); }
        string? Field(string key) => form[key].ToString() is { Length: > 0 } value ? value : null;
        Guid id;
        if (Field("submissionId") is { } submitted)
        {
            if (!Guid.TryParse(submitted, out id)) throw new Failure(400, "submissionId должен быть UUID.");
            if (routeId.HasValue && id != routeId) throw new Failure(409, "Конфликт submissionId в пути и форме.");
        }
        else id = routeId ?? throw new Failure(400, "Укажите submissionId.");
        string step = "None";
        try
        {
            if (Field("studentId") is not { } student || Field("assignmentId") is not { } assignment ||
                string.IsNullOrWhiteSpace(student) || string.IsNullOrWhiteSpace(assignment))
                throw new Failure(400, "Нужны studentId и assignmentId.");
            var file = form.Files.GetFile("file");
            if (form.Files.Count != (file == null ? 0 : 1) || (routeId == null && file == null))
                throw new Failure(400, "Передайте один файл в поле file.");
            await backend.EnsureFile(id, file, ct);
            step = "FileStored";
            var attempt = await backend.Register(id, new(student, assignment, Field("firstName"), Field("lastName"), Field("patronymic")), ct);
            return await Check(attempt, context);
        }
        catch (Exception e) when (e is Failure or OperationCanceledException or HttpRequestException or IOException)
        {
            Hosting.RestoreClientToken(context);
            var status = e is Failure f ? f.Status : e is OperationCanceledException ? 504 : 503;
            return Results.Json(new
            {
                submissionId = id,
                lastConfirmedStep = step,
                message = e.Message,
                nextAction = $"POST /submissions/{id}/continue"
            }, statusCode: status);
        }
    }

    public async Task<IResult> Check(Attempt attempt, HttpContext context)
    {
        if (attempt.ReportStatus == "Done") return Results.Ok(Card(attempt));
        try { return Results.Ok(Card(await backend.Complete(attempt.SubmissionId, context.RequestAborted))); }
        catch (Exception e) when (e is Failure or OperationCanceledException or HttpRequestException or IOException)
        {
            Hosting.RestoreClientToken(context);
            return Results.Json(new
            {
                attempt.SubmissionId,
                attempt.ReportStatus,
                attempt.Success,
                attempt.Score,
                lastConfirmedStep = "Registered",
                message = "Ожидается результат проверки",
                reason = e.Message,
                nextAction = $"POST /submissions/{attempt.SubmissionId}/report"
            }, statusCode: 202);
        }
    }

    public static object Card(Attempt a) => new
    {
        a.SubmissionId,
        a.StudentId,
        a.AssignmentId,
        a.SubmittedAt,
        a.RegistrationNumber,
        a.ReportStatus,
        a.Success,
        a.Score,
        lastConfirmedStep = a.ReportStatus == "Done" ? "ReportSaved" : "Registered",
        message = a.Success switch { true => "Проверка комплектности пройдена", false => "Проверка комплектности не пройдена", null => "Ожидается результат проверки" },
        file = $"/submissions/{a.SubmissionId}/file",
        report = a.ReportStatus == "Done" ? $"/submissions/{a.SubmissionId}/report" : null,
        card = $"/?id={a.SubmissionId}"
    };
}
