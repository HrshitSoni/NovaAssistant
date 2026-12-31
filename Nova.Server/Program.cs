using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Nova.Core.Commands;
using Nova.Server.AI;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.AI.GenericAgent;
using Nova.Server.AI.Providers;
using Nova.Server.Devices;
using Nova.Server.Diagnostics;
using Nova.Server.Execution;
using Nova.Server.Execution.Contacts;
using Nova.Server.Execution.Context;
using Nova.Server.Execution.Memory;
using Nova.Server.Execution.Runs;
using Nova.Server.Execution.Sessions;
using Nova.Server.Hubs;
using Nova.Server.Knowledge.Applications;
using Nova.Server.Services;

var builder =
    WebApplication.CreateBuilder(args);

// =============================================================
// MODEL PROVIDER (any OpenAI-compatible endpoint)
// =============================================================

builder.Services.AddHttpClient<
    IChatModelProvider,
    OpenAiCompatibleProvider>(client =>
    {
        client.Timeout =
            TimeSpan.FromMinutes(5);
    });

builder.Services.AddHttpClient<
    IToolChatModelProvider,
    OpenAiCompatibleProvider>(client =>
    {
        client.Timeout =
            TimeSpan.FromMinutes(5);
    });

builder.Services.AddHttpClient<
    VoiceTranscriptionService>(client =>
    {
        client.Timeout =
            TimeSpan.FromSeconds(45);
    });

// =============================================================
// SIGNALR
// =============================================================

builder.Services.AddSignalR(options =>
{
    options.MaximumReceiveMessageSize = 10 * 1024 * 1024; // 10 MB for full AXUIElement trees
    options.KeepAliveInterval = TimeSpan.FromSeconds(15);
    options.ClientTimeoutInterval = TimeSpan.FromMinutes(10);
    options.HandshakeTimeout = TimeSpan.FromSeconds(30);
    options.EnableDetailedErrors = true;
});
// =============================================================
// CORE SERVICES
// =============================================================

builder.Services.AddSingleton<
    DeviceRegistry>();

builder.Services.AddSingleton<
    CommandResultWaiter>();

builder.Services.AddSingleton<
    CommandOrchestrator>();

// =============================================================
// NOVA AGENT
// =============================================================

builder.Services.AddSingleton<
    NovaAgent>();

// -------------------------------------------------------------
// CAPABILITIES: recipes, routing, learning
// -------------------------------------------------------------

builder.Services.AddSingleton<
    Nova.Server.Execution.Recipes.IRecipeStore,
    Nova.Server.Execution.Recipes.FileRecipeStore>();

builder.Services.AddSingleton<
    Nova.Server.Execution.Recipes.ITraceStore,
    Nova.Server.Execution.Recipes.FileTraceStore>();

builder.Services.AddSingleton(services =>
{
    var config = services.GetRequiredService<IConfiguration>();
    var fastModel = config["Model:FastModel"];
    if (!string.IsNullOrWhiteSpace(fastModel))
    {
        var httpFactory = services.GetRequiredService<IHttpClientFactory>();
        var client = httpFactory.CreateClient(nameof(OpenAiCompatibleProvider));
        client.Timeout = TimeSpan.FromMinutes(2);
        var fastProvider = new OpenAiCompatibleProvider(client, config, fastModel);
        return new Nova.Server.Execution.Routing.CapabilityRouter(fastProvider);
    }

    return new Nova.Server.Execution.Routing.CapabilityRouter(
        services.GetRequiredService<IChatModelProvider>());
});

builder.Services.AddSingleton<
    Nova.Server.Execution.Recipes.RecipeLearningService>();

builder.Services.AddSingleton<
    Nova.Server.Execution.Recipes.IProcessRunner,
    Nova.Server.Execution.Recipes.SystemProcessRunner>();

builder.Services.AddSingleton<
    Nova.Server.Execution.Recipes.IPermissionService,
    Nova.Server.Execution.Recipes.MacPermissionService>();

builder.Services.AddSingleton<
    Nova.Server.Execution.Recipes.IRecipeRepairService,
    Nova.Server.Execution.Recipes.AxSelectorRepairService>();

builder.Services.AddSingleton<
    Nova.Server.Execution.Recipes.IMechanism,
    Nova.Server.Execution.Recipes.UrlMechanism>();

builder.Services.AddSingleton<
    Nova.Server.Execution.Recipes.IMechanism,
    Nova.Server.Execution.Recipes.CliMechanism>();

builder.Services.AddSingleton<
    Nova.Server.Execution.Recipes.IMechanism,
    Nova.Server.Execution.Recipes.AppleScriptMechanism>();

builder.Services.AddSingleton<
    Nova.Server.Execution.Recipes.IMechanism,
    Nova.Server.Execution.Recipes.ShortcutMechanism>();

builder.Services.AddSingleton<
    Nova.Server.Execution.Recipes.IMechanism,
    Nova.Server.Execution.Recipes.AxMechanism>();

builder.Services.AddHttpClient<
    Nova.Server.Execution.Web.IWebSearchService,
    Nova.Server.Execution.Web.WebSearchService>(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(12);
    });

builder.Services.AddSingleton<
    Nova.Server.Execution.Recipes.IMechanism,
    Nova.Server.Execution.Recipes.SearchMechanism>();

builder.Services.AddSingleton<
    Nova.Server.Execution.Recipes.IMechanism,
    Nova.Server.Execution.Recipes.MathMechanism>();

builder.Services.AddSingleton<
    Nova.Server.Execution.Recipes.IMechanism,
    Nova.Server.Execution.Recipes.ReasonMechanism>();

builder.Services.AddSingleton<
    Nova.Server.Execution.Recipes.IMechanism,
    Nova.Server.Execution.Recipes.DeviceMechanism>();

builder.Services.AddSingleton<
    Nova.Server.Execution.Recipes.IMechanism,
    Nova.Server.Execution.Recipes.WorkspaceSummaryMechanism>();

builder.Services.AddSingleton<
    Nova.Server.Execution.Recipes.IMechanism,
    Nova.Server.Execution.Recipes.DraftMechanism>();

builder.Services.AddSingleton<
    Nova.Server.AI.Agent.Engine.IDeviceCommandGateway>(
    services => new Nova.Server.AI.Agent.Engine.HubDeviceCommandGateway(
        services.GetRequiredService<DeviceRegistry>(),
        services.GetRequiredService<Microsoft.AspNetCore.SignalR.IHubContext<NovaHub>>(),
        services.GetRequiredService<CommandResultWaiter>()));

builder.Services.AddSingleton<
    Nova.Server.Execution.Recipes.MechanismRegistry>();

builder.Services.AddSingleton<
    Nova.Server.Execution.Recipes.IRecipeCheckEvaluator,
    Nova.Server.Execution.Recipes.DefaultRecipeCheckEvaluator>();

builder.Services.AddSingleton(
    services => new Nova.Server.Execution.Recipes.RecipeRunner(
        services.GetRequiredService<Nova.Server.Execution.Recipes.MechanismRegistry>(),
        services.GetRequiredService<Nova.Server.Execution.Recipes.IRecipeCheckEvaluator>(),
        async (id, token) => await services
            .GetRequiredService<Nova.Server.Execution.Recipes.IRecipeStore>()
            .GetAsync(id, token),
        services.GetRequiredService<Nova.Server.Execution.Recipes.IPermissionService>()));

builder.Services.AddSingleton<
    Nova.Server.Execution.Recipes.CapabilityService>();

builder.Services.AddSingleton<
    Nova.Server.Execution.Routing.CompoundPlanner>();

builder.Services.AddSingleton<
    IRunStore,
    FileRunStore>();

builder.Services.AddSingleton<
    ISessionStore,
    FileSessionStore>();

builder.Services.AddSingleton<IRecentContextStore>(services =>
{
    var config = services.GetRequiredService<IConfiguration>();
    var minutes = double.TryParse(config["Agent:ContextWindowMinutes"], out var m) && m > 0 ? m : 5.0;
    var maxCommands = int.TryParse(config["Agent:ContextWindowMaxCommands"], out var c) && c > 0 ? c : 10;
    return new FileRecentContextStore(
        windowDuration: TimeSpan.FromMinutes(minutes),
        maxEntries: maxCommands);
});

builder.Services.AddSingleton<
    IMemoryStore,
    FileMemoryStore>();

builder.Services.AddSingleton<
    IContactBook,
    FileContactBook>();

builder.Services.AddHttpClient<
    IConfirmationNotifier,
    WebhookConfirmationNotifier>(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(10);
    });

builder.Services.AddSingleton<
    IUiMemoryStore,
    FileUiMemoryStore>();

builder.Services.AddSingleton<
    Nova.Server.Execution.Routing.ConversationNormalizer>();

builder.Services.AddSingleton<DoctorService>();
builder.Services.AddSingleton<GuideCoachService>();
builder.Services.AddSingleton<VoiceSynthesisService>();
builder.Services.AddSingleton<TokenUsageTracker>();

builder.Services.AddSingleton(services => new GenericToolRegistry(
    services.GetRequiredService<Nova.Server.AI.Agent.Engine.IDeviceCommandGateway>(),
    services.GetRequiredService<Nova.Server.Execution.Recipes.CapabilityService>(),
    services.GetRequiredService<Nova.Server.Execution.Recipes.IRecipeStore>(),
    services.GetRequiredService<Nova.Server.Execution.Web.IWebSearchService>(),
    services.GetRequiredService<IMemoryStore>(),
    services.GetRequiredService<IChatModelProvider>(),
    services.GetRequiredService<IContactBook>()));

builder.Services.AddSingleton(services => new VisualScreenFallbackRunner(
    services.GetRequiredService<Nova.Server.AI.Agent.Engine.IDeviceCommandGateway>(),
    services.GetRequiredService<IChatModelProvider>()));

builder.Services.AddSingleton(services =>
{
    var config = services.GetRequiredService<IConfiguration>();
    var agent = new GenericNovaAgent(
        services.GetRequiredService<IToolChatModelProvider>(),
        services.GetRequiredService<GenericToolRegistry>(),
        services.GetRequiredService<IMemoryStore>(),
        services.GetRequiredService<Nova.Server.Execution.Recipes.IRecipeStore>(),
        services.GetRequiredService<Nova.Server.Execution.Recipes.ITraceStore>(),
        services.GetRequiredService<IRecentContextStore>(),
        services.GetRequiredService<VisualScreenFallbackRunner>());
    if (int.TryParse(config["Agent:MaxWaitSeconds"], out var maxWait) && maxWait >= 10)
        agent.MaxIdleWaitSeconds = maxWait;
    if (int.TryParse(config["Agent:MaxTotalWaitSeconds"], out var maxTotalWait) && maxTotalWait >= agent.MaxIdleWaitSeconds)
        agent.MaxTotalWaitSeconds = maxTotalWait;
    return agent;
});

builder.Services.AddSingleton(services =>
{
    var config = services.GetRequiredService<IConfiguration>();
    var useLegacy = string.Equals(config["Agent:Engine"], "legacy", StringComparison.OrdinalIgnoreCase);
    return new AgentRequestHandler(
        services.GetRequiredService<Nova.Server.Execution.Recipes.CapabilityService>(),
        services.GetRequiredService<Nova.Server.Execution.Routing.CompoundPlanner>(),
        (req, ct) => services.GetRequiredService<NovaAgent>().RunWithResultAsync(req, ct),
        services.GetRequiredService<IRunStore>(),
        () => services.GetRequiredService<DeviceRegistry>()
            .GetAll()
            .Where(d => d.IsOnline)
            .Select(d => d.DeviceId)
            .ToList(),
        services.GetRequiredService<ISessionStore>(),
        services.GetRequiredService<IMemoryStore>(),
        services.GetRequiredService<Nova.Server.Execution.Recipes.IRecipeStore>(),
        services.GetRequiredService<Nova.Server.Execution.Routing.ConversationNormalizer>(),
        services.GetRequiredService<Nova.Server.AI.Agent.Engine.IDeviceCommandGateway>(),
        useLegacy ? null : services.GetRequiredService<GenericNovaAgent>(),
        services.GetRequiredService<IConfirmationNotifier>(),
        services.GetRequiredService<IRecentContextStore>());
});

// Per-subgoal bridge: compound requests use recipes for the parts they cover.
builder.Services.AddSingleton<
    Nova.Server.AI.Agent.ISubgoalCapabilityRunner,
    Nova.Server.AI.Agent.SubgoalCapabilityRunner>();

// Prompt/limit tuning, overridable per provider via "Agent:*" (env: Agent__*).
builder.Services.AddSingleton(
    AgentOptions.FromConfiguration(builder.Configuration));

builder.Services.AddSingleton<Nova.Server.Knowledge.Applications.AccessibilityObservationStore>();

// One canonical recipe store; the capability store is a compatibility view over it.
builder.Services.AddSingleton<
    Nova.Server.Knowledge.Applications.ApplicationCapabilityStore>();
builder.Services.AddSingleton<
    IApplicationCapabilityStore>(
    services => services.GetRequiredService<
        Nova.Server.Knowledge.Applications.ApplicationCapabilityStore>());

builder.Services.AddSingleton<
    IMacApplicationRegistry,
    MacApplicationRegistry>();

builder.Services.AddSingleton<
    ICapabilityExecutor,
    CapabilityExecutor>();

// =============================================================
// BUILD APP
// =============================================================

var app =
    builder.Build();

// =============================================================
// MODEL
// =============================================================

// Print the endpoint that will actually be used, so a restart without the environment
// cannot silently fall back to a different model.
var modelBaseUrl = app.Configuration["Model:BaseUrl"];
var modelName = app.Configuration["Model:Model"];
Console.WriteLine($"Model endpoint: {modelBaseUrl ?? "(not configured)"} / {modelName ?? "(not configured)"}");

// Name the key source, never the key, so a stale Groq key cannot silently be sent to Gemini.
var novaKey = Environment.GetEnvironmentVariable("NOVA_API_KEY");
var geminiKey = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
var groqKey = Environment.GetEnvironmentVariable("GROQ_API_KEY");
var envKey = OpenAiCompatibleProvider.ChooseEnvironmentKey(modelBaseUrl, novaKey, geminiKey, groqKey);
var keySource =
    !string.IsNullOrWhiteSpace(app.Configuration["Model:ApiKey"]) ? "Model:ApiKey" :
    string.IsNullOrWhiteSpace(envKey) ? "(missing)" :
    envKey == novaKey ? "NOVA_API_KEY" :
    envKey == geminiKey ? "GEMINI_API_KEY" :
    "GROQ_API_KEY";
Console.WriteLine($"Model API key: {keySource}");
if (string.IsNullOrWhiteSpace(modelBaseUrl) || string.IsNullOrWhiteSpace(modelName))
{
    Console.WriteLine("FATAL: no model is configured. Set Model__BaseUrl and Model__Model (defaults are in Nova.Server/appsettings.json) and start again.");
    return 1;
}
var isLocalHost =
    modelBaseUrl.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
    modelBaseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase);
if (string.IsNullOrWhiteSpace(envKey) && string.IsNullOrWhiteSpace(app.Configuration["Model:ApiKey"]) && !isLocalHost)
{
    Console.WriteLine(
       "FATAL: no API key for a cloud model. Export GROQ_API_KEY or GEMINI_API_KEY " +
"in the shell that starts the server, or set Model__ApiKey. Nova will not call a local model instead.");
    return 1;
}

// =============================================================
// ONE-STORE MIGRATION
// =============================================================

// Old learned capabilities lived in Knowledge/Applications/*.json. Import them into
// the recipe store once, so the compound-task router can see them too.
try
{
    var migrated = app.Services
        .GetRequiredService<Nova.Server.Knowledge.Applications.ApplicationCapabilityStore>()
        .MigrateLegacyAsync()
        .GetAwaiter()
        .GetResult();

    if (migrated > 0)
        Console.WriteLine($"Migrated {migrated} learned app capability(ies) into Knowledge/Recipes.");
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
{
    Console.WriteLine($"Could not migrate legacy app capabilities: {ex.Message}");
}

Console.WriteLine($"Nova.Server build: {BuildInfo.Describe()}");
try
{
    var startupRecipes = app.Services
        .GetRequiredService<Nova.Server.Execution.Recipes.IRecipeStore>()
        .ListAsync()
        .GetAwaiter()
        .GetResult();
    Console.WriteLine($"Recipes loaded: {startupRecipes.Count(r => !r.Draft)} active, {startupRecipes.Count(r => r.Draft)} draft");
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
{
    Console.WriteLine($"Could not count recipes at startup: {ex.Message}");
}

app.Lifetime.ApplicationStarted.Register(() =>
    Console.WriteLine($"Listening on: {string.Join(", ", app.Urls)}"));

// =============================================================
// HEALTH
// =============================================================

app.MapGet("/", () =>
{
    return Results.Ok(
        new
        {
            assistant = "Nova",
            status = "online"
        });
});

// =============================================================
// SIGNALR
// =============================================================

app.MapHub<NovaHub>(
    "/nova");

// =============================================================
// DIRECT COMMAND
// =============================================================

app.MapPost(
    "/command",
    async (
        SendCommandRequest request,
        DeviceRegistry devices,
        CommandResultWaiter resultWaiter,
        IHubContext<NovaHub> hub,
        CancellationToken cancellationToken) =>
    {
        var device =
            devices.Get(
                request.DeviceId);

        if (device is null)
        {
            return Results.NotFound(
                new
                {
                    error = "Device not found"
                });
        }

        if (!device.IsOnline ||
            device.ConnectionId is null)
        {
            return Results.BadRequest(
                new
                {
                    error = "Device is offline"
                });
        }

        var command =
            request.Command;

        var resultTask =
            resultWaiter.WaitAsync(
                command.Id,
                cancellationToken);

        await hub.Clients
            .Client(device.ConnectionId)
            .SendAsync(
                "ReceiveCommand",
                command,
                cancellationToken);

        var result =
            await resultTask;

        return Results.Ok(
            result);
    });

// =============================================================
// DEVICES
// =============================================================

app.MapGet(
    "/devices",
    (DeviceRegistry devices) =>
    {
        return Results.Ok(
            devices.GetAll());
    });

// =============================================================
// APPLICATION DISCOVERY
// =============================================================

app.MapGet(
    "/applications",
    async (
        IMacApplicationRegistry applications,
        CancellationToken cancellationToken) =>
    {
        var result =
            await applications.GetApplicationsAsync(
                cancellationToken);

        return Results.Ok(result);
    });

// =============================================================
// DIAGNOSTICS & RUN LEDGER
// =============================================================

app.MapGet(
    "/doctor",
    async (
        DoctorService doctor,
        CancellationToken cancellationToken) =>
    {
        var report = await doctor.CheckAsync(app.Urls.ToArray(), cancellationToken: cancellationToken);
        return Results.Ok(report);
    });

app.MapGet(
    "/runs",
    async (
        int? limit,
        IRunStore runs,
        CancellationToken cancellationToken) =>
    {
        var list = await runs.ListAsync(limit ?? 20, cancellationToken);
        return Results.Ok(list);
    });

app.MapGet(
    "/runs/{id}",
    async (
        string id,
        IRunStore runs,
        CancellationToken cancellationToken) =>
    {
        var run = await runs.GetAsync(id, cancellationToken);
        return run is null
            ? Results.NotFound(new { error = $"Run '{id}' not found." })
            : Results.Ok(run);
    });

app.MapPost(
    "/runs/{id}/stop-recording",
    async (
        string id,
        AgentRequestHandler handler,
        CancellationToken cancellationToken) =>
    {
        var (ok, path, durationSeconds, error) = await handler.StopPendingRecordingAsync(id, cancellationToken);
        return ok
            ? Results.Ok(new { success = true, path, durationSeconds })
            : Results.BadRequest(new { success = false, error });
    });

// =============================================================
// RECIPES (LIST, INSPECT, PROMOTE, REJECT)
// =============================================================

app.MapGet(
    "/recipes",
    async (
        Nova.Server.Execution.Recipes.IRecipeStore recipes,
        Nova.Server.Execution.Recipes.ITraceStore traces,
        CancellationToken cancellationToken) =>
    {
        var all = await recipes.ListAsync(cancellationToken);
        var allTraces = await traces.ListAsync(cancellationToken: cancellationToken);
        var byId = allTraces.GroupBy(t => t.RecipeId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var result = all.Select(r =>
        {
            var list = byId.TryGetValue(r.Id, out var t) ? t : new List<Nova.Server.Execution.Recipes.RecipeTrace>();
            var okCount = list.Count(x => x.Ok);
            return new
            {
                r.Id,
                r.Title,
                r.App,
                r.Risk,
                r.Draft,
                r.Unverifiable,
                r.Params,
                stepCount = r.Steps.Count,
                postCount = r.Post.Count,
                traceCount = list.Count,
                successRate = list.Count == 0 ? r.SuccessRate : (double)okCount / list.Count
            };
        });
        return Results.Ok(result);
    });

app.MapGet(
    "/recipes/{id}",
    async (
        string id,
        Nova.Server.Execution.Recipes.IRecipeStore recipes,
        Nova.Server.Execution.Recipes.ITraceStore traces,
        CancellationToken cancellationToken) =>
    {
        var recipe = await recipes.GetAsync(id, cancellationToken);
        if (recipe is null) return Results.NotFound(new { error = $"Recipe '{id}' not found." });
        var history = await traces.ListAsync(id, cancellationToken);
        var okCount = history.Count(t => t.Ok);
        return Results.Ok(new
        {
            recipe,
            traces = history,
            traceCount = history.Count,
            successRate = history.Count == 0 ? recipe.SuccessRate : (double)okCount / history.Count
        });
    });

app.MapPost(
    "/recipes/{id}/promote",
    async (
        string id,
        Nova.Server.Execution.Recipes.IRecipeStore recipes,
        CancellationToken cancellationToken) =>
    {
        var recipe = await recipes.GetAsync(id, cancellationToken);
        if (recipe is null) return Results.NotFound(new { error = $"Recipe '{id}' not found." });
        recipe.Draft = false;
        await recipes.SaveAsync(recipe, cancellationToken);
        return Results.Ok(new { promoted = true, id = recipe.Id, draft = recipe.Draft });
    });

app.MapPost(
    "/recipes/{id}/reject",
    async (
        string id,
        Nova.Server.Execution.Recipes.IRecipeStore recipes,
        CancellationToken cancellationToken) =>
    {
        var recipe = await recipes.GetAsync(id, cancellationToken);
        if (recipe is null) return Results.NotFound(new { error = $"Recipe '{id}' not found." });
        if (!recipe.Draft)
            return Results.BadRequest(new { error = $"Recipe '{id}' is active, not a draft. Refusing to delete." });
        await recipes.DeleteAsync(id, cancellationToken);
        return Results.Ok(new { rejected = true, id });
    });

// =============================================================
// PERSONAL MEMORY
// =============================================================

app.MapGet(
    "/memory",
    async (IMemoryStore memory, CancellationToken cancellationToken) =>
        Results.Ok(await memory.ListAsync(cancellationToken)));

app.MapPost(
    "/memory",
    async (MemorySetRequest req, IMemoryStore memory, CancellationToken cancellationToken) =>
    {
        if (string.IsNullOrWhiteSpace(req.Key) || string.IsNullOrWhiteSpace(req.Value))
            return Results.BadRequest(new { error = "Both 'key' and 'value' are required." });
        await memory.SetAsync(req.Key, req.Value, req.Category ?? "fact", cancellationToken);
        return Results.Ok(new { saved = true, key = req.Key, value = req.Value, category = req.Category ?? "fact" });
    });

app.MapDelete(
    "/memory/{key}",
    async (string key, IMemoryStore memory, CancellationToken cancellationToken) =>
    {
        var removed = await memory.DeleteAsync(key, cancellationToken);
        return removed
            ? Results.Ok(new { deleted = true, key })
            : Results.NotFound(new { error = $"Memory key '{key}' not found." });
    });

// =============================================================
// ROLLING SHORT-TERM CONTEXT WINDOW (last 5 minutes / 10 commands)
// =============================================================

app.MapGet(
    "/context",
    async (IRecentContextStore recentContext, CancellationToken cancellationToken) =>
    {
        var now = DateTime.UtcNow;
        var entries = await recentContext.GetRecentAsync(cancellationToken);
        return Results.Ok(new
        {
            windowMinutes = Math.Round(recentContext.WindowDuration.TotalMinutes, 2),
            maxCommands = recentContext.MaxEntries,
            count = entries.Count,
            entries = entries.Select(e => new
            {
                e.RunId,
                e.SessionId,
                e.Channel,
                e.Path,
                e.Goal,
                e.Status,
                e.Success,
                e.Reply,
                e.ActiveApp,
                e.ActiveUrl,
                e.ActiveTitle,
                e.ActiveContact,
                e.Actions,
                e.AtUtc,
                ageSeconds = Math.Max(0, (int)Math.Round((now - e.AtUtc).TotalSeconds))
            })
        });
    });

app.MapDelete(
    "/context",
    async (IRecentContextStore recentContext, CancellationToken cancellationToken) =>
    {
        await recentContext.ClearAsync(cancellationToken);
        return Results.Ok(new { cleared = true });
    });

// =============================================================
// SYNCED CONTACTS (code-side filter; full list never sent to LLM)
// =============================================================

app.MapGet(
    "/contacts",
    async (string? q, IContactBook contacts, IMemoryStore memory, CancellationToken cancellationToken) =>
    {
        var snap = await contacts.GetSnapshotAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var aliases = await memory.ListAsync(cancellationToken);
            var resolved = await contacts.ResolveAsync(q, aliases, cancellationToken);
            return Results.Ok(new
            {
                count = snap.Contacts.Count,
                source = snap.Source,
                syncedAtUtc = snap.SyncedAtUtc,
                resolution = resolved
            });
        }
        return Results.Ok(new
        {
            count = snap.Contacts.Count,
            source = snap.Source,
            syncedAtUtc = snap.SyncedAtUtc,
            sample = snap.Contacts.Take(25).Select(c => new { c.Name, c.Nickname, phones = c.Phones.Count, emails = c.Emails.Count })
        });
    });

app.MapPost(
    "/contacts/sync",
    async (
        IContactBook contacts,
        DeviceRegistry devices,
        Nova.Server.AI.Agent.Engine.IDeviceCommandGateway gateway,
        CancellationToken cancellationToken) =>
    {
        var online = devices.GetAll().FirstOrDefault(d => d.IsOnline);
        if (online is null)
            return Results.Json(new { success = false, error = "No Mac agent is connected." }, statusCode: 503);

        var (ok, count, message) = await contacts.SyncFromMacAsync(online.DeviceId, gateway, cancellationToken);
        return ok
            ? Results.Ok(new { success = true, count, message })
            : Results.Json(new { success = false, count, error = message }, statusCode: 400);
    });

app.MapPost(
    "/contacts/import-google-csv",
    async (ContactCsvImportRequest req, IContactBook contacts, CancellationToken cancellationToken) =>
    {
        if (string.IsNullOrWhiteSpace(req.Csv))
            return Results.BadRequest(new { success = false, error = "csv content is required." });

        var (ok, count, message) = await contacts.ImportGoogleCsvAsync(req.Csv, cancellationToken);
        return ok
            ? Results.Ok(new { success = true, count, message })
            : Results.BadRequest(new { success = false, count, error = message });
    });

app.MapPost(
    "/contacts/upload",
    async (ContactUploadRequest req, IContactBook contacts, CancellationToken cancellationToken) =>
    {
        var list = req.Contacts ?? new List<ContactRecord>();
        await contacts.SaveContactsAsync(list, string.IsNullOrWhiteSpace(req.Source) ? "macos-contacts" : req.Source, merge: true, cancellationToken);
        var snap = await contacts.GetSnapshotAsync(cancellationToken);
        return Results.Ok(new
        {
            success = true,
            count = snap.Contacts.Count,
            uploaded = list.Count,
            message = $"Synced {list.Count} contact(s) into Nova (total: {snap.Contacts.Count})."
        });
    });

// =============================================================
// LIVE READ-ONLY SCREEN GUIDE ("Guide Me" mode)
// =============================================================

app.MapPost(
    "/guide/step",
    async (
        GuideStepRequest req,
        GuideCoachService guide,
        DeviceRegistry devices,
        CancellationToken cancellationToken) =>
    {
        var deviceId = !string.IsNullOrWhiteSpace(req.DeviceId)
            ? req.DeviceId.Trim()
            : devices.GetAll().FirstOrDefault(d => d.IsOnline)?.DeviceId ?? string.Empty;

        var res = await guide.NextStepAsync(req, deviceId, cancellationToken);
        return res.Success
            ? Results.Ok(res)
            : Results.Json(res, statusCode: 400);
    });

app.MapPost(
    "/guide/stop/{sessionId}",
    (string sessionId, GuideCoachService guide) =>
    {
        var stopped = guide.StopSession(sessionId);
        return Results.Ok(new { success = true, stopped, sessionId });
    });

app.MapGet(
    "/ping",
    async (DeviceRegistry devices, IMemoryStore memory, CancellationToken cancellationToken) =>
    {
        var name = await AssistantProfile.GetNameAsync(memory, cancellationToken);
        var macOnline = devices.GetAll().Any(d => d.IsOnline);
        return Results.Ok(new
        {
            ok = true,
            assistantName = name,
            macAgentConnected = macOnline,
            host = Environment.MachineName
        });
    });

app.MapGet(
    "/usage",
    (TokenUsageTracker usage) => Results.Ok(usage.GetSummary()));

app.MapGet(
    "/assistant/profile",
    async (IMemoryStore memory, CancellationToken cancellationToken) =>
    {
        var name = await AssistantProfile.GetNameAsync(memory, cancellationToken);
        return Results.Ok(new { name, defaultName = AssistantProfile.DefaultName });
    });

app.MapPost(
    "/assistant/name",
    async (AssistantNameRequest req, IMemoryStore memory, CancellationToken cancellationToken) =>
    {
        try
        {
            var saved = await AssistantProfile.SetNameAsync(memory, req.Name, cancellationToken);
            return Results.Ok(new { success = true, name = saved });
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { success = false, error = ex.Message });
        }
    });

// =============================================================
// VOICE TRANSCRIPTION (Gemini multimodal input_audio)
// =============================================================

app.MapPost(
    "/voice/transcribe",
    async (
        VoiceTranscribeRequest request,
        VoiceTranscriptionService voice,
        IMemoryStore memory,
        CancellationToken cancellationToken) =>
    {
        if (string.IsNullOrWhiteSpace(request.AudioBase64))
            return Results.BadRequest(new { success = false, error = "audioBase64 is required." });

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(request.AudioBase64);
        }
        catch (FormatException)
        {
            return Results.BadRequest(new { success = false, error = "audioBase64 is not valid base64." });
        }

        var assistantName = await AssistantProfile.GetNameAsync(memory, cancellationToken);
        var result = await voice.TranscribeWavAsync(bytes, request.Format ?? "wav", cancellationToken, assistantName);
        return result.Success
            ? Results.Ok(new { success = true, text = result.Text, engine = result.Engine, model = result.Model })
            : Results.Json(
                new { success = false, text = string.Empty, engine = result.Engine, model = result.Model, error = result.Error },
                statusCode: 503);
    });

// Single-shot voice command pipeline for mobile clients:
// accepts raw audio once -> transcribes via Gemini on Mac -> executes immediately -> returns transcript + reply.
app.MapPost(
    "/voice/command",
    async (
        VoiceCommandRequest request,
        VoiceTranscriptionService voice,
        AgentRequestHandler handler,
        VoiceSynthesisService tts,
        IMemoryStore memory,
        CancellationToken cancellationToken) =>
    {
        if (string.IsNullOrWhiteSpace(request.AudioBase64))
            return Results.BadRequest(new { success = false, error = "audioBase64 is required." });

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(request.AudioBase64);
        }
        catch (FormatException)
        {
            return Results.BadRequest(new { success = false, error = "audioBase64 is not valid base64." });
        }

        var assistantName = await AssistantProfile.GetNameAsync(memory, cancellationToken);
        var stt = await voice.TranscribeWavAsync(bytes, request.Format ?? "wav", cancellationToken, assistantName);
        var transcript = stt.Success ? stt.Text.Trim() : string.Empty;
        if (string.IsNullOrWhiteSpace(transcript) && !string.IsNullOrWhiteSpace(request.FallbackText))
            transcript = VoiceTranscriptionService.CleanTranscript(request.FallbackText, assistantName);

        if (string.IsNullOrWhiteSpace(transcript))
        {
            return Results.Ok(new
            {
                success = false,
                status = "EmptyTranscript",
                transcript = string.Empty,
                assistantName,
                message = string.Empty
            });
        }

        var agentReq = new NovaAgentRequest
        {
            Goal = transcript,
            SessionId = request.SessionId ?? string.Empty,
            Confirm = request.Confirm,
            InputChannel = "voice"
        };
        var reply = await handler.HandleAsync(agentReq, cancellationToken);
        reply.Body["transcript"] = transcript;

        if (request.IncludeAudio &&
            !string.Equals(reply.Record.Status, "Cancelled", StringComparison.OrdinalIgnoreCase))
        {
            var isPending = reply.Record.Status is "NeedsConfirmation" or "NeedsArguments" or "NeedsClarification";
            var spokenText = (isPending ? reply.Body.GetValueOrDefault("prompt")?.ToString() : null)
                             ?? reply.Record.Message;
            if (!string.IsNullOrWhiteSpace(spokenText))
            {
                var audio = await tts.SynthesizeMp3Async(spokenText, request.Voice, cancellationToken: cancellationToken);
                if (audio.Success && audio.AudioBytes.Length >= 128)
                    reply.Body["audioBase64"] = Convert.ToBase64String(audio.AudioBytes);
            }
        }

        return Results.Json(reply.Body, statusCode: reply.StatusCode);
    });

// =============================================================
// NEURAL VOICE SYNTHESIS (Microsoft Edge Neural Indian/Human Voices)
// =============================================================

app.MapGet(
    "/voice/voices",
    (VoiceSynthesisService tts) =>
    {
        return Results.Ok(new
        {
            available = tts.IsAvailable,
            defaultVoice = VoiceSynthesisService.DefaultVoice,
            voices = VoiceSynthesisService.CuratedVoices.Select(v => new
            {
                id = $"neural:{v.Id}",
                rawId = v.Id,
                displayName = v.DisplayName,
                locale = v.Locale,
                engine = v.Engine
            })
        });
    });

app.MapPost(
    "/voice/speak",
    async (
        VoiceSpeakRequest request,
        VoiceSynthesisService tts,
        CancellationToken cancellationToken) =>
    {
        if (string.IsNullOrWhiteSpace(request.Text))
            return Results.BadRequest(new { success = false, error = "text is required." });

        var result = await tts.SynthesizeMp3Async(request.Text, request.Voice, request.Rate, cancellationToken, request.Pitch);
        if (!result.Success)
        {
            return Results.Json(
                new { success = false, voice = result.VoiceUsed, engine = result.Engine, error = result.Error },
                statusCode: 503);
        }

        return Results.File(result.AudioBytes, result.ContentType);
    });

// =============================================================
// ACCESSIBILITY AGENT
// =============================================================

app.MapPost(
    "/agent",
    async (
        NovaAgentRequest request,
        AgentRequestHandler handler,
        CancellationToken cancellationToken) =>
    {
        var reply = await handler.HandleAsync(request, cancellationToken);
        return Results.Json(reply.Body, statusCode: reply.StatusCode);
    });

app.MapPost(
    "/agent/stop",
    (AgentRequestHandler handler) =>
    {
        var stopped = handler.CancelActiveRuns();
        var message = stopped > 0
            ? $"Stopped {stopped} active execution(s)."
            : "Nothing is currently running.";
        return Results.Ok(new { success = true, stoppedCount = stopped, message });
    });

// =============================================================
// RUN
// =============================================================

app.Run();

return 0;


// =============================================================
// REQUEST MODELS
// =============================================================

public record SendCommandRequest(
    string DeviceId,
    NovaCommand Command);

public record MemorySetRequest(
    string Key,
    string Value,
    string? Category = null);

public record VoiceTranscribeRequest(
    string AudioBase64,
    string? Format = "wav");

public record VoiceCommandRequest(
    string AudioBase64,
    string? Format = "wav",
    string? SessionId = null,
    bool Confirm = false,
    string? FallbackText = null,
    bool IncludeAudio = false,
    string? Voice = null);

public record VoiceSpeakRequest(
    string Text,
    string? Voice = null,
    string? Rate = null,
    string? Pitch = null);

public record ContactCsvImportRequest(
    string Csv);

public record ContactUploadRequest(
    List<ContactRecord>? Contacts,
    string? Source = "macos-contacts");

public record AssistantNameRequest(
    string Name);
