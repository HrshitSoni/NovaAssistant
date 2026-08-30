using Microsoft.AspNetCore.SignalR;
using Nova.Core.Commands;
using Nova.Core.Workflows;
using Nova.Server.Devices;
using Nova.Server.Hubs;

namespace Nova.Server.Services;

public class CommandOrchestrator
{
    private readonly DeviceRegistry _devices;
    private readonly CommandResultWaiter _resultWaiter;
    private readonly IHubContext<NovaHub> _hub;

    public CommandOrchestrator(
        DeviceRegistry devices,
        CommandResultWaiter resultWaiter,
        IHubContext<NovaHub> hub)
    {
        _devices = devices;
        _resultWaiter = resultWaiter;
        _hub = hub;
    }

    public async Task<IReadOnlyList<NovaCommandResult>> ExecuteAsync(
        string deviceId,
        NovaWorkflow workflow,
        CancellationToken cancellationToken)
    {
        ValidateWorkflow(workflow);

        var results = new List<NovaCommandResult>();
        var completed = new HashSet<string>();
        var running = new Dictionary<
            string,
            Task<NovaCommandResult>>();

        while (completed.Count < workflow.Steps.Count)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var readySteps = workflow.Steps
                .Where(step =>
                    !completed.Contains(step.Id) &&
                    !running.ContainsKey(step.Id) &&
                    step.DependsOn.All(completed.Contains))
                .ToList();

            foreach (var step in readySteps)
            {
                running[step.Id] = ExecuteStepAsync(
                    deviceId,
                    step.Command,
                    cancellationToken);
            }

            if (running.Count == 0)
            {
                throw new InvalidOperationException(
                    "Workflow cannot make progress. " +
                    "Check for circular or unresolved dependencies.");
            }

            var completedTask =
                await Task.WhenAny(running.Values);

            var completedEntry = running
                .First(pair => pair.Value == completedTask);

            var result = await completedTask;

            running.Remove(completedEntry.Key);
            completed.Add(completedEntry.Key);
            results.Add(result);

            if (!result.Success)
            {
                foreach (var task in running.Values)
                {
                    // The cancellation token supplied by the caller
                    // controls the overall workflow lifetime.
                }

                break;
            }
        }

        return results;
    }

    private async Task<NovaCommandResult> ExecuteStepAsync(
        string deviceId,
        NovaCommand command,
        CancellationToken cancellationToken)
    {
        var device = _devices.Get(deviceId);

        if (device is null)
        {
            throw new InvalidOperationException(
                $"Device '{deviceId}' was not found.");
        }

        if (!device.IsOnline || device.ConnectionId is null)
        {
            throw new InvalidOperationException(
                $"Device '{deviceId}' is offline.");
        }

        var resultTask = _resultWaiter.WaitAsync(
            command.Id,
            cancellationToken);

        await _hub.Clients
            .Client(device.ConnectionId)
            .SendAsync(
                "ReceiveCommand",
                command,
                cancellationToken);

        return await resultTask;
    }

    private static void ValidateWorkflow(
        NovaWorkflow workflow)
    {
        if (workflow.Steps.Count == 0)
        {
            throw new InvalidOperationException(
                "Workflow contains no steps.");
        }

        var stepIds = workflow.Steps
            .Select(step => step.Id)
            .ToHashSet();

        foreach (var step in workflow.Steps)
        {
            foreach (var dependency in step.DependsOn)
            {
                if (!stepIds.Contains(dependency))
                {
                    throw new InvalidOperationException(
                        $"Step '{step.Id}' depends on " +
                        $"unknown step '{dependency}'.");
                }

                if (dependency == step.Id)
                {
                    throw new InvalidOperationException(
                        $"Step '{step.Id}' cannot depend on itself.");
                }
            }
        }

        DetectCycles(workflow);
    }

    private static void DetectCycles(
        NovaWorkflow workflow)
    {
        var steps = workflow.Steps
            .ToDictionary(step => step.Id);

        var visiting = new HashSet<string>();
        var visited = new HashSet<string>();

        foreach (var step in workflow.Steps)
        {
            Visit(
                step.Id,
                steps,
                visiting,
                visited);
        }
    }

    private static void Visit(
        string stepId,
        Dictionary<string, NovaWorkflowStep> steps,
        HashSet<string> visiting,
        HashSet<string> visited)
    {
        if (visited.Contains(stepId))
        {
            return;
        }

        if (!visiting.Add(stepId))
        {
            throw new InvalidOperationException(
                "Workflow contains a circular dependency.");
        }

        foreach (var dependency in steps[stepId].DependsOn)
        {
            Visit(
                dependency,
                steps,
                visiting,
                visited);
        }

        visiting.Remove(stepId);
        visited.Add(stepId);
    }
}