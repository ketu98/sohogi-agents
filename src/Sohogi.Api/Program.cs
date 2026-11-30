using System.Text.Json;
using System.Text.Json.Serialization;
using Sohogi.Api;
using Sohogi.Core.Llm;
using Sohogi.Core.Orchestration;
using Sohogi.Core.Search;

var builder = WebApplication.CreateBuilder(args);

// Hosts like Render pass the port in $PORT.
var port = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrWhiteSpace(port))
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

builder.Services.AddSingleton(builder.Configuration.GetSection("Llm").Get<LlmOptions>() ?? new LlmOptions());
builder.Services.AddSingleton(builder.Configuration.GetSection("Orchestrator").Get<OrchestratorOptions>() ?? new OrchestratorOptions());
builder.Services.AddSingleton(builder.Configuration.GetSection("Runs").Get<RunsOptions>() ?? new RunsOptions());

builder.Services.AddHttpClient("llm");
builder.Services.AddHttpClient("search", client =>
{
    client.Timeout = TimeSpan.FromSeconds(30);
    // Wikipedia asks API clients to identify themselves.
    client.DefaultRequestHeaders.UserAgent.ParseAdd("SohogiAgents/1.0 (https://github.com/ketu98/sohogi-agents)");
});

builder.Services.AddSingleton<ILlmClientFactory, LlmClientFactory>();
builder.Services.AddSingleton<ISearchProvider>(sp =>
    new WikipediaSearchProvider(sp.GetRequiredService<IHttpClientFactory>().CreateClient("search")));
builder.Services.AddSingleton<RunStore>();

var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
jsonOptions.Converters.Add(new JsonStringEnumConverter());
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));

app.MapGet("/api/providers", (ILlmClientFactory factory) =>
    Results.Ok(new { defaultProvider = factory.DefaultProvider, providers = factory.List() }));

app.MapPost("/api/runs", (StartRunRequest request, RunStore store) =>
{
    var result = store.Start(request.Question, request.Provider);
    return result.Run is null
        ? Results.Json(new { error = result.Error }, statusCode: result.StatusCode)
        : Results.Accepted($"/api/runs/{result.Run.Id}", new { id = result.Run.Id, provider = result.Run.Provider });
});

app.MapGet("/api/runs/{id:guid}", (Guid id, RunStore store) =>
{
    var run = store.Get(id);
    return run is null
        ? Results.NotFound()
        : Results.Ok(new { run.Id, run.Question, run.Provider, run.Status, Report = run.Result, run.Error });
});

// Server-Sent Events: replays the run's history, then streams new agent events live.
app.MapGet("/api/runs/{id:guid}/events", async (Guid id, RunStore store, HttpContext context, CancellationToken ct) =>
{
    var run = store.Get(id);
    if (run is null)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    context.Response.Headers.ContentType = "text/event-stream";
    context.Response.Headers.CacheControl = "no-cache";
    context.Response.Headers["X-Accel-Buffering"] = "no";

    var index = 0;
    var finished = false;
    while (!finished && !ct.IsCancellationRequested)
    {
        var (events, changed) = run.GetEventsSince(index);
        foreach (var e in events)
        {
            await context.Response.WriteAsync($"data: {JsonSerializer.Serialize(e, jsonOptions)}\n\n", ct);
            index++;
            if (e.Type is RunEventType.RunCompleted or RunEventType.RunFailed) finished = true;
        }
        await context.Response.Body.FlushAsync(ct);

        if (finished) break;

        // Wake on new events, or every 15s to send a keep-alive comment through proxies.
        var woke = await Task.WhenAny(changed, Task.Delay(TimeSpan.FromSeconds(15), ct));
        if (woke != changed)
            await context.Response.WriteAsync(": keep-alive\n\n", ct);
    }
});

app.Run();

public sealed record StartRunRequest(string? Question, string? Provider);

public partial class Program;
