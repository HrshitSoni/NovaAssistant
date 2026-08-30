using System.Text.Json;
using Nova.Core.Commands;
using Nova.Server.Devices;
using Nova.Server.Hubs;
using Nova.Core.Computer;
using Microsoft.AspNetCore.SignalR;

namespace Nova.Server.AI.Agent;

public class NovaAgent
{
    private readonly IAIProvider _ai;
    private readonly DeviceRegistry _devices;
    private readonly IHubContext<NovaHub> _hub;
    private readonly CommandResultWaiter _resultWaiter;

    public NovaAgent(
        IAIProvider ai,
        DeviceRegistry devices,
        IHubContext<NovaHub> hub,
        CommandResultWaiter resultWaiter)
    {
        _ai = ai;
        _devices = devices;
        _hub = hub;
        _resultWaiter = resultWaiter;
    }

    public async Task RunAsync(
        NovaAgentRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Goal))
        {
            throw new ArgumentException(
                "Agent goal cannot be empty.");
        }

        if (string.IsNullOrWhiteSpace(request.DeviceId))
        {
            throw new ArgumentException(
                "DeviceId cannot be empty.");
        }

        if (request.MaxSteps <= 0)
        {
            throw new ArgumentException(
                "MaxSteps must be greater than zero.");
        }

        // -------------------------------------------------------------
        // ONE session for the entire agent run.
        // -------------------------------------------------------------

        var sessionId =
            string.IsNullOrWhiteSpace(request.SessionId)
                ? $"nova-{Guid.NewGuid():N}"
                : request.SessionId;

        request.SessionId = sessionId;

        Console.WriteLine(
            $"Nova session: {sessionId}");

        // -------------------------------------------------------------
        // Stable system prompt.
        //
        // This never changes during the run.
        // -------------------------------------------------------------

        var systemPrompt =
            BuildSystemPrompt();

        // -------------------------------------------------------------
        // Agent loop
        // -------------------------------------------------------------

        for (var step = 0;
             step < request.MaxSteps;
             step++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            Console.WriteLine(
                $"Agent step {step + 1}/{request.MaxSteps}");

            // ---------------------------------------------------------
            // 1. Get ONE fresh observation.
            //
            // This is the authoritative state for this AI decision.
            // ---------------------------------------------------------

            var observation =
                await InspectComputerAsync(
                    request.DeviceId,
                    cancellationToken);

            Console.WriteLine(
                $"Foreground application: {observation.ForegroundApp}");

            Console.WriteLine(
                $"Screenshot: {observation.ScreenshotPath}");

            // ---------------------------------------------------------
            // 2. Build only the dynamic message.
            // ---------------------------------------------------------

            var userMessage =
                BuildUserMessage(
                    request.Goal,
                    observation,
                    step);

            // ---------------------------------------------------------
            // 3. Ask AI for exactly ONE next action.
            // ---------------------------------------------------------

            var aiResponse =
                await _ai.GetResponseAsync(
                    systemPrompt,
                    userMessage,
                    observation.ScreenshotPath,
                    sessionId);

            Console.WriteLine(
                $"AI raw response: {aiResponse}");

            // ---------------------------------------------------------
            // 4. Parse and validate.
            // ---------------------------------------------------------

            NovaAgentAction action;

            try
            {
                action =
                    ParseAction(aiResponse);

                ValidateAction(action);
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"AI action parsing failed: {ex.Message}");

                // Do not execute an invalid action.
                // The next iteration gets a fresh screenshot.
                continue;
            }

            Console.WriteLine(
                $"Agent action: {action.Type}");

            // ---------------------------------------------------------
            // 5. Goal complete.
            // ---------------------------------------------------------

            if (action.Type.Equals(
                    "agent.done",
                    StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine(
                    $"Agent completed: {action.Message}");

                return;
            }

            // ---------------------------------------------------------
            // 6. Execute exactly ONE action.
            // ---------------------------------------------------------

            var result =
                await ExecuteActionAsync(
                    request.DeviceId,
                    action,
                    cancellationToken);

            Console.WriteLine(
                $"Agent result: {result.Message}");

            // ---------------------------------------------------------
            // 7. If execution failed, immediately re-observe.
            // ---------------------------------------------------------

            if (!result.Success)
            {
                Console.WriteLine(
                    "Agent action failed. Re-observing computer state.");

                continue;
            }

            // ---------------------------------------------------------
            // 8. Small GUI stabilization delay.
            //
            // IMPORTANT:
            // We do NOT take another screenshot here.
            //
            // The next loop iteration will take the one screenshot
            // that the next AI decision actually needs.
            // ---------------------------------------------------------

            await WaitForGuiAsync(
                action,
                cancellationToken);
        }

        throw new InvalidOperationException(
            "Agent reached its maximum number of steps.");
    }

    // =================================================================
    // COMPUTER OBSERVATION
    // =================================================================

    private async Task<ComputerObservation> InspectComputerAsync(
        string deviceId,
        CancellationToken cancellationToken)
    {
        var device =
            _devices.Get(deviceId);

        if (device is null)
        {
            throw new InvalidOperationException(
                $"Device '{deviceId}' was not found.");
        }

        if (!device.IsOnline ||
            device.ConnectionId is null)
        {
            throw new InvalidOperationException(
                $"Device '{deviceId}' is offline.");
        }

        var command =
            new NovaCommand
            {
                Type = "computer.inspect_screen"
            };

        var resultTask =
            _resultWaiter.WaitAsync(
                command.Id,
                cancellationToken);

        await _hub.Clients
            .Client(device.ConnectionId)
            .SendAsync(
                "ReceiveCommand",
                command,
                cancellationToken);

        var result =
            await resultTask;

        if (!result.Success)
        {
            throw new InvalidOperationException(
                result.Message);
        }

        try
        {
            var observation =
                JsonSerializer.Deserialize<ComputerObservation>(
                    result.Message,
                    new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true
                    });

            if (observation is null)
            {
                throw new InvalidOperationException(
                    "Computer observation was empty.");
            }

            if (string.IsNullOrWhiteSpace(
                    observation.ForegroundApp))
            {
                throw new InvalidOperationException(
                    "Computer observation did not contain a foreground application.");
            }

            if (string.IsNullOrWhiteSpace(
                    observation.ScreenshotPath))
            {
                throw new InvalidOperationException(
                    "Computer observation did not contain a screenshot path.");
            }

            return observation;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Invalid computer observation: {ex.Message}");
        }
    }

    // =================================================================
    // ACTION EXECUTION
    // =================================================================

    private async Task<NovaCommandResult> ExecuteActionAsync(
        string deviceId,
        NovaAgentAction action,
        CancellationToken cancellationToken)
    {
        var device =
            _devices.Get(deviceId);

        if (device is null)
        {
            throw new InvalidOperationException(
                $"Device '{deviceId}' was not found.");
        }

        if (!device.IsOnline ||
            device.ConnectionId is null)
        {
            throw new InvalidOperationException(
                $"Device '{deviceId}' is offline.");
        }

        var arguments =
            action.Arguments.ToDictionary(
                pair => pair.Key,
                pair => pair.Value.ValueKind switch
                {
                    JsonValueKind.String =>
                        pair.Value.GetString() ?? string.Empty,

                    JsonValueKind.Number =>
                        pair.Value.ToString(),

                    JsonValueKind.True =>
                        "true",

                    JsonValueKind.False =>
                        "false",

                    JsonValueKind.Null =>
                        string.Empty,

                    _ =>
                        pair.Value.ToString()
                });

        var command =
            new NovaCommand
            {
                Type = action.Type,
                Arguments = arguments
            };

        Console.WriteLine(
            $"Executing command: {command.Type}");

        var resultTask =
            _resultWaiter.WaitAsync(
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

    // =================================================================
    // GUI STABILIZATION
    // =================================================================

    private static async Task WaitForGuiAsync(
        NovaAgentAction action,
        CancellationToken cancellationToken)
    {
        var delay =
            action.Type switch
            {
                // Application launches can take longer.
                "mac.open_app" =>
                    600,

                "mac.open_url" =>
                    800,

                // Activation is generally fast.
                "computer.activate_app" =>
                    200,

                // Normal GUI interaction.
                "computer.click" =>
                    150,

                "computer.double_click" =>
                    150,

                "computer.type" =>
                    100,

                "computer.press_key" =>
                    150,

                "computer.scroll" =>
                    150,

                _ =>
                    100
            };

        Console.WriteLine(
            $"Waiting {delay}ms for GUI to settle after {action.Type}...");

        await Task.Delay(
            delay,
            cancellationToken);
    }

    // =================================================================
    // ACTION PARSING
    // =================================================================

    private static NovaAgentAction ParseAction(
        string response)
    {
        if (string.IsNullOrWhiteSpace(response))
        {
            throw new InvalidOperationException(
                "AI returned an empty response.");
        }

        var json =
            ExtractJson(response);

        using var document =
            JsonDocument.Parse(json);

        var root =
            document.RootElement;

        if (root.ValueKind !=
            JsonValueKind.Object)
        {
            throw new InvalidOperationException(
                "AI response JSON was not an object.");
        }

        // -------------------------------------------------------------
        // Preferred schema:
        //
        // {
        //   "type": "computer.click",
        //   "arguments": {
        //      "x": 100,
        //      "y": 200
        //   }
        // }
        // -------------------------------------------------------------

        if (root.TryGetProperty(
                "type",
                out var typeElement))
        {
            var type =
                typeElement.GetString();

            if (string.IsNullOrWhiteSpace(type))
            {
                throw new InvalidOperationException(
                    "AI action contained an empty type.");
            }

            var arguments =
                ExtractArguments(
                    root,
                    "arguments");

            var message =
                ExtractMessage(root);

            return new NovaAgentAction
            {
                Type = type,
                Arguments = arguments,
                Message = message
            };
        }

        // -------------------------------------------------------------
        // Compatibility schema:
        //
        // {
        //   "tool": "computer.click",
        //   "args": {
        //      "x": 100,
        //      "y": 200
        //   }
        // }
        // -------------------------------------------------------------

        if (root.TryGetProperty(
                "tool",
                out var toolElement))
        {
            var type =
                toolElement.GetString();

            if (string.IsNullOrWhiteSpace(type))
            {
                throw new InvalidOperationException(
                    "AI action contained an empty tool name.");
            }

            var arguments =
                ExtractArguments(
                    root,
                    "args");

            var message =
                ExtractMessage(root);

            return new NovaAgentAction
            {
                Type = type,
                Arguments = arguments,
                Message = message
            };
        }

        throw new InvalidOperationException(
            "AI action did not contain 'type' or 'tool'. " +
            $"AI response: {response}");
    }

    private static Dictionary<string, JsonElement> ExtractArguments(
        JsonElement root,
        string propertyName)
    {
        if (!root.TryGetProperty(
                propertyName,
                out var argumentsElement))
        {
            return new Dictionary<string, JsonElement>();
        }

        if (argumentsElement.ValueKind !=
            JsonValueKind.Object)
        {
            throw new InvalidOperationException(
                $"AI action '{propertyName}' must be a JSON object.");
        }

        return argumentsElement
            .EnumerateObject()
            .ToDictionary(
                property => property.Name,
                property => property.Value.Clone(),
                StringComparer.OrdinalIgnoreCase);
    }

    private static string ExtractMessage(
        JsonElement root)
    {
        if (!root.TryGetProperty(
                "message",
                out var messageElement))
        {
            return string.Empty;
        }

        return messageElement.ValueKind ==
               JsonValueKind.String
            ? messageElement.GetString() ?? string.Empty
            : string.Empty;
    }

    private static string ExtractJson(
        string response)
    {
        var start =
            response.IndexOf('{');

        var end =
            response.LastIndexOf('}');

        if (start < 0 ||
            end < start)
        {
            throw new InvalidOperationException(
                "AI response did not contain JSON.");
        }

        return response[
            start..(end + 1)];
    }

    // =================================================================
    // ACTION VALIDATION
    // =================================================================

    private static void ValidateAction(
        NovaAgentAction action)
    {
        var allowed =
            new HashSet<string>(
                StringComparer.OrdinalIgnoreCase)
            {
                "agent.done",

                "mac.open_app",
                "mac.open_url",
                "mac.screenshot",

                "computer.get_foreground_app",
                "computer.activate_app",
                "computer.inspect_screen",

                "computer.click",
                "computer.double_click",

                "computer.type",
                "computer.press_key",
                "computer.scroll"
            };

        if (!allowed.Contains(action.Type))
        {
            throw new InvalidOperationException(
                $"AI attempted to use unsupported tool: {action.Type}");
        }
    }

    // =================================================================
    // STABLE SYSTEM PROMPT
    // =================================================================

    private static string BuildSystemPrompt()
    {
        return
            "You are Nova, a computer-use assistant.\n\n" +

            "Operate the user's computer to accomplish the goal. " +
            "You receive a current screenshot and must return exactly ONE next action.\n\n" +

            "STATE:\n" +
            "Treat the current screenshot as ground truth. " +
            "Never rely on assumed layouts, memory, previous screenshots, or guessed coordinates.\n" +

            "Choose the next action from the current visible state, not from a fixed sequence.\n" +
            "Skip anything already satisfied. If the goal is already complete, return agent.done.\n" +
            "Do not reopen, reselect, refocus, or repeat something the screenshot already proves is correct.\n" +
            "Prefer the single action that makes the most useful progress toward the goal.\n" +
            "Do not perform unnecessary clicks, inspections, or planning.\n\n" +

            "COORDINATES:\n" +
            "The computer is a 13-inch MacBook Air with Apple M3 and a 2560 x 1664 Retina display. " +
            "Return coordinates directly in screenshot coordinates. " +
            "Origin is top-left; X increases right; Y increases down. " +
            "Do not apply Retina scaling yourself.\n\n" +

            "APPLICATIONS:\n" +
            "If the required application is already foreground, do not open or activate it again.\n" +
            "If it is not foreground, use mac.open_app or computer.activate_app.\n" +
            "Never repeatedly reopen an application that is already open.\n\n" +

            "CLICKING:\n" +
            "Identify the complete visible clickable region before clicking.\n" +
            "Click near its geometric center and comfortably inside its boundaries.\n" +
            "For list items, click near the center of the complete row.\n" +
            "Distinguish neighboring rows or controls before clicking.\n" +
            "Use computer.double_click only when the visible GUI or goal requires it.\n\n" +

            "INPUT:\n" +
            "Identify the complete intended input field before typing.\n" +
            "If it is already visibly focused, type directly without clicking again.\n" +
            "Never type merely because a field is nearby.\n" +
            "If the requested text is already present, do not type it again.\n\n" +

            "SEARCH:\n" +
            "If the requested target is not visible, look for a visible search, find, filter, or lookup control.\n" +
            "Use it instead of repeatedly clicking or guessing hidden targets.\n" +
            "Enter the relevant search term, then inspect the resulting screenshot.\n" +
            "Visually verify the requested result before selecting it.\n" +
            "Do not assume the first result is correct when multiple results exist.\n" +
            "If no search exists, use scrolling or keyboard navigation when appropriate.\n\n" +

            "VERIFICATION:\n" +
            "After an action, the next screenshot is the verification state.\n" +
            "Verify the actual resulting state, not merely tool success.\n" +
            "If the expected state is clearly visible, immediately continue.\n" +
            "Do not perform a separate inspection when the next normal agent observation will provide it.\n" +
            "If the result is not immediately visible, use an appropriate visible navigation method.\n" +
            "Never declare success without visible evidence.\n\n" +

            "RECOVERY:\n" +
            "Tool success only means the input event occurred.\n" +
            "If the expected result is absent, completely re-evaluate the new screenshot.\n" +
            "Do not make tiny coordinate adjustments or repeatedly click the same failed location.\n" +
            "Choose a clearly better target or another interaction method.\n" +
            "Never guess an ambiguous or hidden target.\n\n" +

            "IMPORTANT ACTIONS:\n" +
            "Before sending, submitting, deleting, purchasing, or another important action, " +
            "verify the intended target and current state immediately before acting.\n" +
            "After the action, verify the actual resulting state from the next screenshot.\n\n" +

            "KEYBOARD:\n" +
            "computer.press_key accepts one supported key name only.\n" +
            "Do not invent modifier combinations unless the tool explicitly supports them.\n\n" +

            "TOOLS:\n" +
            "agent.done: Complete the task. Arguments: none. Message: short completion message.\n" +
            "mac.open_app: Open an application. Required: app (string).\n" +
            "mac.open_url: Open a URL. Required: url (string).\n" +
            "mac.screenshot: Capture a screenshot. Arguments: none.\n" +
            "computer.get_foreground_app: Get active application. Arguments: none.\n" +
            "computer.activate_app: Bring an application to foreground. Required: app (string).\n" +
            "computer.inspect_screen: Capture screen and foreground application. Arguments: none.\n" +
            "computer.click: Click screen coordinate. Required: x (integer), y (integer).\n" +
            "computer.double_click: Double-click screen coordinate. Required: x (integer), y (integer).\n" +
            "computer.type: Type text into focused control. Required: text (string).\n" +
            "computer.press_key: Press one keyboard key. Required: key (string).\n" +
            "computer.scroll: Scroll current application. Required: amount (integer).\n\n" +

            "OUTPUT:\n" +
            "Return exactly ONE JSON object describing the next action.\n" +
            "Preferred format: {\"type\":\"computer.click\",\"arguments\":{\"x\":100,\"y\":200}}\n" +
            "Use only the exact tool and argument names above.\n" +
            "Do not invent argument names.\n" +
            "computer.click and computer.double_click require integer x and y.\n" +
            "computer.scroll requires integer amount.\n" +
            "If the goal is complete, return agent.done.\n" +
            "Do not return markdown.\n" +
            "Do not explain reasoning.\n" +
            "Return only JSON.";
    }

    // =================================================================
    // DYNAMIC USER MESSAGE
    // =================================================================

    private static string BuildUserMessage(
        string goal,
        ComputerObservation observation,
        int step)
    {
        return
            "GOAL:\n" +
            goal +
            "\n\n" +

            "CURRENT STATE:\n" +
            $"Foreground application: {observation.ForegroundApp}\n" +
            $"Agent step: {step + 1}\n\n" +

            "The attached image is the current screenshot.\n" +
            "Determine the single next action from what is visibly true now.\n" +
            "Skip requirements already satisfied and preserve all visible progress.";
    }
}