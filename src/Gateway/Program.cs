using Microsoft.AspNetCore.Http.Features;
using VyshBuild;

var builder = WebApplication.CreateBuilder(args);
foreach (var peer in new[] { "Store", "Submission", "Analyze" }) builder.Peer(peer);
builder.Services.AddSingleton<Backend>();
builder.Services.AddSingleton<SubmissionFlow>();
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = Hosting.MaxFile + 1_000_000);
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = Hosting.MaxFile);
var app = builder.Build();
app.UseErrors();
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapPost("/submissions", (HttpContext context, SubmissionFlow flow) => flow.Upload(null, context));
app.MapPost("/submissions/{id:guid}/continue", (Guid id, HttpContext context, SubmissionFlow flow) => flow.Upload(id, context));
app.MapGet("/submissions/{id:guid}", async (Guid id, Backend backend, CancellationToken ct) =>
    SubmissionFlow.Card(await backend.GetAttempt(id, ct)));
app.MapPost("/submissions/{id:guid}/report", async (Guid id, Backend backend, SubmissionFlow flow, HttpContext context) =>
    await flow.Check(await backend.GetAttempt(id, context.RequestAborted), context));
app.MapGet("/submissions/{id:guid}/file", (Guid id, Backend api, HttpContext ctx) => api.Copy("Store", $"files/{id}/content", ctx));
app.MapGet("/submissions/{id:guid}/report", (Guid id, Backend api, HttpContext ctx) => api.Copy("Analyze", $"reports/{id}", ctx));
app.MapGet("/students/{id}/submissions", (string id, Backend api, HttpContext ctx) =>
    api.Copy("Submission", $"students/{Uri.EscapeDataString(id)}/submissions{ctx.Request.QueryString}", ctx));
app.MapGet("/assignments/{id}/reports", (string id, Backend api, HttpContext ctx) =>
    api.Copy("Submission", $"assignments/{Uri.EscapeDataString(id)}/reports{ctx.Request.QueryString}", ctx));
app.Run();
