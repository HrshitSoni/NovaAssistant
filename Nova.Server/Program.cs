using Microsoft.AspNetCore.SignalR;
using Nova.Server.Hubs;
using Nova.Server.AI;
using Nova.Server.AI.Providers;
using Nova.Server.Devices;
using Nova.Core.Commands;
using Nova.Server.Services;
using Nova.Core.Workflows;
using Nova.Server.AI.Agent;

var builder = WebApplication.CreateBuilder(args);

// -------------------------------------------------------------
// AI Provider
// -------------------------------------------------------------

var aiProvider =
    builder.Configuration["AI:Provider"] ?? "Gemini";

if (aiProvider.Equals(
        "Gemini",
        StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddHttpClient<
        IAIProvider,
        GeminiProvider>();
}
else if (aiProvider.Equals(
             "OpenRouter",
             StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddHttpClient<
        IAIProvider,
        OpenRouterProvider>();
}
else
{
    throw new InvalidOperationException(
        $"Unsupported AI provider: {aiProvider}");
}

// -------------------------------------------------------------
// Services
// -------------------------------------------------------------

builder.Services.AddSignalR();

builder.Services.AddSingleton<DeviceRegistry>();

builder.Services.AddSingleton<CommandResultWaiter>();

builder.Services.AddSingleton<CommandOrchestrator>();

builder.Services.AddSingleton<NovaAgent>();

// -------------------------------------------------------------
// Application
// -------------------------------------------------------------

var app = builder.Build();

// -------------------------------------------------------------
// Health
// -------------------------------------------------------------

app.MapGet("/", () =>
{
    return Results.Ok(new
    {
        assistant = "Nova",
        status = "online"
    });
});

// -------------------------------------------------------------
// SignalR
// -------------------------------------------------------------

app.MapHub<NovaHub>("/nova");

// -------------------------------------------------------------
// Direct command endpoint
// -------------------------------------------------------------

app.MapPost("/command", async (
    SendCommandRequest request,
    DeviceRegistry devices,
    CommandResultWaiter resultWaiter,
    IHubContext<NovaHub> hub,
    CancellationToken cancellationToken) =>
{
    var device =
        devices.Get(request.DeviceId);

    if (device is null)
    {
        return Results.NotFound(new
        {
            error = "Device not found"
        });
    }

    if (!device.IsOnline ||
        device.ConnectionId is null)
    {
        return Results.BadRequest(new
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

    return Results.Ok(result);
});

// -------------------------------------------------------------
// Simple assistant endpoint
//
// This endpoint is separate from NovaAgent.
// It now uses the new IAIProvider signature.
// -------------------------------------------------------------

app.MapPost("/assistant", async (
    AssistantRequest request,
    IAIProvider ai,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(request.Message))
    {
        return Results.BadRequest(new
        {
            error = "Message cannot be empty."
        });
    }

    const string systemPrompt =
        "You are Nova, a helpful AI assistant.";

    var response =
        await ai.GetResponseAsync(
            systemPrompt,
            request.Message,
            null,
            null);

    return Results.Ok(new
    {
        response
    });
});

// -------------------------------------------------------------
// Devices
// -------------------------------------------------------------

app.MapGet("/devices", (DeviceRegistry devices) =>
{
    return Results.Ok(
        devices.GetAll());
});

// -------------------------------------------------------------
// Workflow endpoint
// -------------------------------------------------------------

app.MapPost("/workflow", async (
    WorkflowRequest request,
    CommandOrchestrator orchestrator,
    CancellationToken cancellationToken) =>
{
    try
    {
        var results =
            await orchestrator.ExecuteAsync(
                request.DeviceId,
                request.Workflow,
                cancellationToken);

        return Results.Ok(new
        {
            success = results.All(
                r => r.Success),

            results
        });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new
        {
            success = false,
            error = ex.Message
        });
    }
});

// -------------------------------------------------------------
// Nova Agent endpoint
// -------------------------------------------------------------

app.MapPost("/agent", async (
    NovaAgentRequest request,
    NovaAgent agent,
    CancellationToken cancellationToken) =>
{
    try
    {
        await agent.RunAsync(
            request,
            cancellationToken);

        return Results.Ok(new
        {
            success = true
        });
    }
    catch (OperationCanceledException)
    {
        return Results.BadRequest(new
        {
            success = false,
            error = "Agent operation was canceled."
        });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new
        {
            success = false,
            error = ex.Message
        });
    }
});

// -------------------------------------------------------------
// Run
// -------------------------------------------------------------

app.Run();

// -------------------------------------------------------------
// Request models
// -------------------------------------------------------------

public record AssistantRequest(
    string Message);

public record SendCommandRequest(
    string DeviceId,
    NovaCommand Command);

public record WorkflowRequest(
    string DeviceId,
    NovaWorkflow Workflow);