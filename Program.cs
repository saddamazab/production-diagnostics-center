using Diagnostics;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole();
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Services.AddSingleton<TraceBuffer>();
builder.Services.AddSingleton<Telemetry>();
builder.Services.AddSingleton<QuoteLab>();
var app = builder.Build();

app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers.ContentSecurityPolicy =
        "default-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'none'";
    await next();
});

// Embedded assets keep the published app self-contained. No arbitrary file path is accepted.
foreach (var (path, file, type) in new[]
{
    ("/", "index.html", "text/html"),
    ("/style.css", "style.css", "text/css"),
    ("/app.js", "app.js", "text/javascript")
})
{
    app.MapGet(path, () => Results.Stream(
        typeof(QuoteLab).Assembly.GetManifestResourceStream("Diagnostics." + file)!,
        type + "; charset=utf-8"));
}

app.MapGet("/api/traces", (TraceBuffer buffer) => Results.Ok(new
{
    capacity = TraceBuffer.Capacity,
    traces = buffer.List()
}));

app.MapGet("/api/traces/{reference}", IResult (string reference, TraceBuffer buffer) =>
    buffer.Find(reference) is { } trace ? Results.Ok(trace) : Results.NotFound());

app.MapPost("/api/simulations/{scenario}", async Task<IResult> (
    string scenario, QuoteLab lab, HttpContext context) =>
{
    if (!QuoteLab.Scenarios.Contains(scenario, StringComparer.Ordinal))
        return Results.BadRequest(new { allowed = QuoteLab.Scenarios });

    var trace = await lab.RunAsync(scenario, context.RequestAborted);
    return trace is null
        ? Results.StatusCode(StatusCodes.Status429TooManyRequests)
        : Results.Created($"/api/traces/{trace.Summary.Reference}", trace);
});

// Warm up the explorer with actual measured executions, never invented timestamps.
var simulation = app.Services.GetRequiredService<QuoteLab>();
foreach (string scenario in new[] { "normal", "network", "declined", "normal", "declined", "network", "normal", "slow" })
    await simulation.RunAsync(scenario, app.Lifetime.ApplicationStopping);

app.Run();
