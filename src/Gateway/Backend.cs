using VyshBuild;

sealed class Backend(IHttpClientFactory clients)
{
    private async Task<HttpResponseMessage> Send(string peer, HttpMethod method, string path, HttpContent? content, CancellationToken ct)
    {
        using var client = clients.CreateClient(peer);
        using var request = new HttpRequestMessage(method, path) { Content = content };
        try { return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (HttpRequestException) { throw new Failure(503, $"Сервис {peer} недоступен."); }
    }

    public async Task EnsureFile(Guid id, IFormFile? file, CancellationToken ct)
    {
        if (file != null)
        {
            if (file.Length > Hosting.MaxFile) throw new Failure(413, "Файл превышает 100 000 000 байт.");
            using var bytes = new StreamContent(file.OpenReadStream());
            bytes.Headers.ContentLength = file.Length;
            var name = Path.GetFileName(file.FileName.Replace('\\', '/'));
            using var upload = await Send("Store", HttpMethod.Put, $"files/{id}?name={Uri.EscapeDataString(name)}", bytes, ct);
            await upload.RequireSuccess(ct);
            return;
        }
        using var response = await Send("Store", HttpMethod.Get, $"files/{id}", null, ct);
        if ((int)response.StatusCode == 404) throw new Failure(428, "Store подтвердил отсутствие файла. Приложите исходный файл.");
        if ((await response.Value<Artifact>(ct)).State != "Done")
            throw new Failure(428, "Файл ещё не готов. Повторите передачу с тем же ID.");
    }

    public async Task<Attempt> Register(Guid id, Identity data, CancellationToken ct)
    {
        using var student = await Send("Submission", HttpMethod.Put, "students", JsonContent.Create(data), ct);
        await student.RequireSuccess(ct);
        using var attempt = await Send("Submission", HttpMethod.Put, $"submissions/{id}", JsonContent.Create(data), ct);
        return await attempt.Value<Attempt>(ct);
    }
    public async Task<Attempt> GetAttempt(Guid id, CancellationToken ct)
    {
        using var response = await Send("Submission", HttpMethod.Get, $"submissions/{id}", null, ct);
        return await response.Value<Attempt>(ct);
    }
    public async Task<Attempt> Complete(Guid id, CancellationToken ct)
    {
        using var response = await Send("Submission", HttpMethod.Post, $"submissions/{id}/report", null, ct);
        return await response.Value<Attempt>(ct);
    }
    public async Task Copy(string peer, string path, HttpContext ctx)
    {
        var ct = ctx.RequestAborted;
        using var response = await Send(peer, HttpMethod.Get, path, null, ct);
        await response.RequireSuccess(ct);
        ctx.Response.ContentType = response.Content.Headers.ContentType?.ToString();
        ctx.Response.ContentLength = response.Content.Headers.ContentLength;
        if (response.Content.Headers.ContentDisposition is { } disposition)
            ctx.Response.Headers.ContentDisposition = disposition.ToString();
        await response.Content.CopyToAsync(ctx.Response.Body, ct);
    }
}
