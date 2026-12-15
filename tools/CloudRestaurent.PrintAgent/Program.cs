using CloudRestaurent.PrintAgent;

// A small program that runs on the till's PC and prints slips on the printers Windows
// knows about. The POS web page cannot choose a printer itself — no browser allows that —
// so it hands the slip to this agent, which can. It listens on this PC only.

var builder = WebApplication.CreateBuilder(args);
var port = builder.Configuration.GetValue("Agent:Port", 17777);
var origins = builder.Configuration.GetSection("Agent:AllowedOrigins").Get<string[]>() ?? [];

builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
    .WithOrigins(origins).AllowAnyHeader().AllowAnyMethod()));

var app = builder.Build();

// Chrome asks permission before a website may talk to this PC ("private network
// access"); answering the question is what lets the POS reach the agent at all.
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Headers.ContainsKey("Access-Control-Request-Private-Network"))
        ctx.Response.Headers["Access-Control-Allow-Private-Network"] = "true";
    await next();
});
app.UseCors();

app.MapGet("/status", () => Results.Ok(new { ok = true, version = "1.0", printers = Printers.Installed() }));

app.MapPost("/print", async (PrintJob job, ILogger<Program> log, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(job.Printer)) return Results.BadRequest(new { detail = "No printer was named." });
    if (job.Lines is null || job.Lines.Count == 0) return Results.BadRequest(new { detail = "There is nothing to print." });
    try
    {
        await Printers.SendAsync(job.Printer.Trim(), EscPos.Build(job), ct);
        log.LogInformation("Printed {Lines} lines on {Printer}", job.Lines.Count, job.Printer);
        return Results.Ok(new { ok = true });
    }
    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
    {
        log.LogWarning(ex, "Print to {Printer} failed", job.Printer);
        var detail = ex is OperationCanceledException or System.Net.Sockets.SocketException
            ? $"Could not reach the printer at {job.Printer}. Is it switched on and on the network?"
            : ex.Message;
        return Results.Json(new { detail }, statusCode: 502);
    }
});

app.Logger.LogInformation("CloudRestaurent print agent listening on http://127.0.0.1:{Port} for {Origins}",
    port, origins.Length == 0 ? "(no sites allowed - set Agent:AllowedOrigins)" : string.Join(", ", origins));
app.Run();
