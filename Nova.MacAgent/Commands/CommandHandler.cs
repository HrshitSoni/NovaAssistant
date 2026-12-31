using System.Text.Json;
using Nova.Core.Commands;
using Nova.MacAgent.Computer.Bluetooth;
using Nova.MacAgent.Computer.Web;
using Nova.MacAgent.Computer.Workspace;
using Nova.MacAgent.Computer;
using Nova.MacAgent.Computer.Accessibility;
using Nova.MacAgent.Computer.Accessibility.Queries;
using Nova.MacAgent.Tools;

namespace Nova.MacAgent.Commands;

public class CommandHandler
{
    private readonly MacAppLauncher _appLauncher;
    private readonly MacUrlLauncher _urlLauncher;
    private readonly MacScreenshot _screenshot;
    private readonly MacScreenRecorder _screenRecorder;
    private readonly MacApplicationController _applicationController;
    private readonly MacInputController _inputController;
    private readonly MacScreenInspector _screenInspector;
    private readonly MacAccessibilityInspector _accessibilityInspector;
    private readonly AccessibilityQueryEngine _accessibilityQueryEngine;
    private readonly MacAccessibilityActionInvoker _accessibilityActionInvoker;
    private readonly MacAccessibilityValueSetter _accessibilityValueSetter;
    private readonly MacBluetoothController _bluetooth;
    private readonly MacWebController _web;
    private readonly MacWorkspaceInspector _workspace;

    public CommandHandler(WebExtensionBridge? webBridge = null)
    {
        _appLauncher = new MacAppLauncher();
        _urlLauncher = new MacUrlLauncher();
        _screenshot = new MacScreenshot();
        _screenRecorder = new MacScreenRecorder();
        _applicationController = new MacApplicationController();
        _inputController = new MacInputController();

        _screenInspector =
            new MacScreenInspector(
                _applicationController,
                _screenshot);

        _accessibilityInspector =
            new MacAccessibilityInspector();

        _accessibilityQueryEngine =
            new AccessibilityQueryEngine();

        _accessibilityActionInvoker =
            new MacAccessibilityActionInvoker();

        _accessibilityValueSetter =
            new MacAccessibilityValueSetter();

        _bluetooth = new MacBluetoothController();
        _web = new MacWebController(bridge: webBridge);
        _workspace = new MacWorkspaceInspector(_web);
    }

    public Task<NovaCommandResult> HandleAsync(
        NovaCommand command)
    {
        Console.WriteLine(
            $"Command received: {command.Type}");

        try
        {
            switch (command.Type)
            {
                case "mac.open_app":
                    return Task.FromResult(
                        OpenApp(command));

                case "mac.open_url":
                    return Task.FromResult(
                        OpenUrl(command));

                case "mac.screenshot":
                    return Task.FromResult(
                        TakeScreenshot(command));

                case "mac.record_screen":
                    return RecordScreenAsync(command);

                case "mac.record_start":
                    return RecordStartAsync(command);

                case "mac.record_stop":
                    return RecordStopAsync(command);

                case "mac.verify_video_motion":
                    return VerifyVideoMotionAsync(command);

                case "mac.capture_storyboard":
                    return CaptureStoryboardAsync(command);

                case "mac.sync_contacts":
                    return SyncContactsAsync(command);

                case "mac.capture_guide_frame":
                    return CaptureGuideFrameAsync(command);

                case "mac.capture_visual_frame":
                    return CaptureVisualFrameAsync(command);

                case "mac.focus_view":
                    return Task.FromResult(
                        FocusView(command));

                case "computer.get_foreground_app":
                    return Task.FromResult(
                        GetForegroundApp(command));

                case "computer.activate_app":
                    return Task.FromResult(
                        ActivateApp(command));

                case "computer.click":
                    return Task.FromResult(
                        Click(command));

                case "computer.double_click":
                    return Task.FromResult(
                        DoubleClick(command));

                case "computer.right_click":
                    return Task.FromResult(
                        RightClick(command));

                case "computer.hover":
                    return Task.FromResult(
                        Hover(command));

                case "computer.type":
                    return Task.FromResult(
                        Type(command));

                case "computer.press_key":
                    return Task.FromResult(
                        PressKey(command));

                case "computer.scroll":
                    return Task.FromResult(
                        Scroll(command));

                case "computer.inspect_screen":
                    return Task.FromResult(
                        InspectScreen(command));

                case "computer.inspect_accessibility":
                    return Task.FromResult(
                        InspectAccessibility(command));

                case "computer.query_accessibility":
                    return Task.FromResult(
                        QueryAccessibility(command));

                case "computer.press_accessibility":
                    return Task.FromResult(
                        PressAccessibility(command));

                case "computer.find_and_press":
                    return Task.FromResult(
                        PressAccessibility(command));

                case "computer.set_accessibility_value":
                    return Task.FromResult(
                        SetAccessibilityValue(command));

                case "computer.edit_accessibility_value":
                    return Task.FromResult(
                        EditAccessibilityValue(command));

                case "computer.bluetooth":
                    return BluetoothAsync(command);

                case "computer.workspace_context":
                    return WorkspaceContextAsync(command);

                case "web.status":
                case "web.navigate":
                case "web.inspect":
                case "web.click":
                case "web.select":
                case "web.type":
                case "web.read":
                case "web.switch_tab":
                case "web.back":
                case "web.forward":
                case "web.scroll":
                    return WebAsync(command);

                default:
                    return Task.FromResult(
                        new NovaCommandResult
                        {
                            CommandId = command.Id,
                            Success = false,
                            Message =
                                $"Unknown command: {command.Type}"
                        });
            }
        }
        catch (Exception ex)
        {
            return Task.FromResult(
                new NovaCommandResult
                {
                    CommandId = command.Id,
                    Success = false,
                    Message = ex.Message
                });
        }
    }

    private NovaCommandResult OpenApp(
        NovaCommand command)
    {
        if (!command.Arguments.TryGetValue(
                "app",
                out var appName))
        {
            return new NovaCommandResult
            {
                CommandId = command.Id,
                Success = false,
                Message =
                    "Missing required argument: app"
            };
        }

        if (string.IsNullOrWhiteSpace(appName))
        {
            return new NovaCommandResult
            {
                CommandId = command.Id,
                Success = false,
                Message = "App name is empty."
            };
        }

        _appLauncher.OpenApp(appName);

        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = true,
            Message =
                $"Application '{appName}' opened successfully."
        };
    }

    private NovaCommandResult OpenUrl(
        NovaCommand command)
    {
        if (!command.Arguments.TryGetValue(
                "url",
                out var url))
        {
            return new NovaCommandResult
            {
                CommandId = command.Id,
                Success = false,
                Message =
                    "Missing required argument: url"
            };
        }

        if (string.IsNullOrWhiteSpace(url))
        {
            return new NovaCommandResult
            {
                CommandId = command.Id,
                Success = false,
                Message = "URL is empty."
            };
        }

        _urlLauncher.OpenUrl(url);

        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = true,
            Message =
                $"URL opened successfully: {url}"
        };
    }

    private NovaCommandResult TakeScreenshot(
        NovaCommand command)
    {
        var filePath =
            _screenshot.Capture();

        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = true,
            Message =
                $"Screenshot captured: {filePath}"
        };
    }

    private NovaCommandResult GetForegroundApp(
        NovaCommand command)
    {
        var app =
            _applicationController.GetForegroundApp();

        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = true,
            Message = app
        };
    }

    private NovaCommandResult ActivateApp(
        NovaCommand command)
    {
        if (!command.Arguments.TryGetValue(
                "app",
                out var app))
        {
            return new NovaCommandResult
            {
                CommandId = command.Id,
                Success = false,
                Message =
                    "Missing required argument: app"
            };
        }

        var foregroundApp =
            _applicationController.ActivateApp(app);

        var success =
            string.Equals(
                foregroundApp,
                app,
                StringComparison.OrdinalIgnoreCase);

        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = success,
            Message = success
                ? $"Foreground application is '{foregroundApp}'."
                : $"Requested '{app}', but foreground application is '{foregroundApp}'."
        };
    }

    private NovaCommandResult FocusView(NovaCommand command)
    {
        var mode = command.Arguments.TryGetValue("mode", out var m) && !string.IsNullOrWhiteSpace(m)
            ? m.Trim()
            : "focus_app";
        command.Arguments.TryGetValue("app", out var app);
        var message = _applicationController.FocusView(mode, app);
        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = true,
            Message = message
        };
    }

    private NovaCommandResult Click(
        NovaCommand command)
    {
        if (!command.Arguments.TryGetValue(
                "x",
                out var xValue) ||
            !command.Arguments.TryGetValue(
                "y",
                out var yValue) ||
            !int.TryParse(
                xValue,
                out var x) ||
            !int.TryParse(
                yValue,
                out var y))
        {
            return new NovaCommandResult
            {
                CommandId = command.Id,
                Success = false,
                Message =
                    "click requires integer x and y arguments."
            };
        }

        var coordSpace = command.Arguments.TryGetValue("coordSpace", out var cs) && !string.IsNullOrWhiteSpace(cs)
            ? cs.Trim()
            : "screenshot";
        _inputController.Click(x, y, coordSpace);

        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = true,
            Message =
                $"Clicked at ({x}, {y}) [{coordSpace}]."
        };
    }

    private NovaCommandResult RightClick(NovaCommand command)
    {
        if (!command.Arguments.TryGetValue("x", out var xValue) ||
            !command.Arguments.TryGetValue("y", out var yValue) ||
            !int.TryParse(xValue, out var x) ||
            !int.TryParse(yValue, out var y))
        {
            return new NovaCommandResult
            {
                CommandId = command.Id,
                Success = false,
                Message = "right_click requires integer x and y arguments."
            };
        }

        var coordSpace = command.Arguments.TryGetValue("coordSpace", out var cs) && !string.IsNullOrWhiteSpace(cs)
            ? cs.Trim()
            : "normalized";
        _inputController.RightClick(x, y, coordSpace);
        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = true,
            Message = $"Right-clicked at ({x}, {y}) [{coordSpace}]."
        };
    }

    private NovaCommandResult Hover(NovaCommand command)
    {
        if (!command.Arguments.TryGetValue("x", out var xValue) ||
            !command.Arguments.TryGetValue("y", out var yValue) ||
            !int.TryParse(xValue, out var x) ||
            !int.TryParse(yValue, out var y))
        {
            return new NovaCommandResult
            {
                CommandId = command.Id,
                Success = false,
                Message = "hover requires integer x and y arguments."
            };
        }

        var coordSpace = command.Arguments.TryGetValue("coordSpace", out var cs) && !string.IsNullOrWhiteSpace(cs)
            ? cs.Trim()
            : "normalized";
        _inputController.Hover(x, y, coordSpace);
        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = true,
            Message = $"Hovered at ({x}, {y}) [{coordSpace}]."
        };
    }

    private async Task<NovaCommandResult> CaptureVisualFrameAsync(NovaCommand command)
    {
        var foregroundApp = string.Empty;
        try { foregroundApp = _applicationController.GetForegroundApp(); } catch { }

        var (ok, path, w, h, error) = await _screenshot.CaptureVisualGridFrameAsync();
        if (!ok || string.IsNullOrWhiteSpace(path))
        {
            return new NovaCommandResult
            {
                CommandId = command.Id,
                Success = false,
                Message = JsonSerializer.Serialize(new { success = false, error = error ?? "Visual frame capture failed." })
            };
        }

        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = true,
            Message = JsonSerializer.Serialize(new
            {
                success = true,
                path,
                logicalWidth = w,
                logicalHeight = h,
                foregroundApp
            })
        };
    }

    private NovaCommandResult Type(
        NovaCommand command)
    {
        if (!command.Arguments.TryGetValue(
                "text",
                out var text))
        {
            return new NovaCommandResult
            {
                CommandId = command.Id,
                Success = false,
                Message =
                    "type requires a text argument."
            };
        }

        if (command.Arguments.TryGetValue("replace", out var replaceVal) &&
            replaceVal.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            _inputController.ClearFocusedField();
        }

        _inputController.Type(text);

        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = true,
            Message = "Text typed successfully."
        };
    }

    private NovaCommandResult DoubleClick(
        NovaCommand command)
    {
        if (!command.Arguments.TryGetValue(
                "x",
                out var xValue) ||
            !command.Arguments.TryGetValue(
                "y",
                out var yValue) ||
            !int.TryParse(
                xValue,
                out var x) ||
            !int.TryParse(
                yValue,
                out var y))
        {
            return new NovaCommandResult
            {
                CommandId = command.Id,
                Success = false,
                Message =
                    "double_click requires integer x and y arguments."
            };
        }

        var coordSpace = command.Arguments.TryGetValue("coordSpace", out var cs) && !string.IsNullOrWhiteSpace(cs)
            ? cs.Trim()
            : "screenshot";
        _inputController.DoubleClick(x, y, coordSpace);

        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = true,
            Message =
                $"Double-clicked at ({x}, {y}) [{coordSpace}]."
        };
    }

    private NovaCommandResult PressKey(
        NovaCommand command)
    {
        if (!command.Arguments.TryGetValue(
                "key",
                out var key))
        {
            return new NovaCommandResult
            {
                CommandId = command.Id,
                Success = false,
                Message =
                    "press_key requires a key argument."
            };
        }

        _inputController.PressKey(key);

        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = true,
            Message =
                $"Pressed key '{key}'."
        };
    }

    private NovaCommandResult Scroll(
        NovaCommand command)
    {
        if (!command.Arguments.TryGetValue(
                "amount",
                out var amountValue) ||
            !int.TryParse(
                amountValue,
                out var amount))
        {
            return new NovaCommandResult
            {
                CommandId = command.Id,
                Success = false,
                Message =
                    "scroll requires an integer amount."
            };
        }

        _inputController.Scroll(amount);

        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = true,
            Message =
                $"Scrolled by {amount}."
        };
    }

    private NovaCommandResult InspectScreen(
        NovaCommand command)
    {
        var observation =
            _screenInspector.Inspect();

        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = true,
            Message =
                JsonSerializer.Serialize(
                    observation)
        };
    }


    private NovaCommandResult QueryAccessibility(
        NovaCommand command)
    {
        var query =
            new AccessibilityQuery
            {
                Role = GetArgument(command, "role"),
                TitleEquals = GetArgument(command, "titleEquals"),
                TitleContains = GetArgument(command, "titleContains"),
                DescriptionContains = GetArgument(command, "descriptionContains"),
                ValueContains = GetArgument(command, "valueContains"),
                Action = GetArgument(command, "action"),
                MaxDepth = int.TryParse(GetArgument(command, "maxDepth"), out var requestedDepth)
                    ? Math.Clamp(requestedDepth, 0, 30)
                    : 8
            };

        if (bool.TryParse(
                GetArgument(command, "focused"),
                out var focused))
        {
            query.Focused = focused;
        }

        if (bool.TryParse(
                GetArgument(command, "enabled"),
                out var enabled))
        {
            query.Enabled = enabled;
        }

        if (bool.TryParse(
                GetArgument(command, "selected"),
                out var selected))
        {
            query.Selected = selected;
        }

        if (int.TryParse(
                GetArgument(command, "maxResults"),
                out var maxResults))
        {
            query.MaxResults = maxResults;
        }

        var appName = GetArgument(command, "app");
        var maxDepth = int.TryParse(GetArgument(command, "maxDepth"), out var depthValue)
            ? Math.Clamp(depthValue, 0, 40)
            : 12;
        var maxElements = int.TryParse(GetArgument(command, "maxElements"), out var elementLimit)
            ? Math.Clamp(elementLimit, 1, 5000)
            : 2500;

        var elements =
            _accessibilityInspector
                .InspectAsync(appName, maxDepth, maxElements)
                .GetAwaiter()
                .GetResult();

        var matches =
            _accessibilityQueryEngine.Find(
                elements,
                query);

        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = true,
            Message =
                JsonSerializer.Serialize(
                    matches)
        };
    }

    private static string GetArgument(
        NovaCommand command,
        string key)
    {
        return command.Arguments.TryGetValue(
            key,
            out var value)
            ? value
            : string.Empty;
    }



    private NovaCommandResult PressAccessibility(
        NovaCommand command)
    {
        var output =
            _accessibilityActionInvoker
                .PressAsync(command.Arguments)
                .GetAwaiter()
                .GetResult();

        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = IsAccessibilityOperationSuccessful(output),
            Message = output
        };
    }

    private NovaCommandResult SetAccessibilityValue(
        NovaCommand command)
    {
        if (!command.Arguments.ContainsKey("value"))
        {
            return new NovaCommandResult
            {
                CommandId = command.Id,
                Success = false,
                Message =
                    "set_accessibility_value requires a value argument."
            };
        }

        var output =
            _accessibilityValueSetter
                .SetValueAsync(command.Arguments)
                .GetAwaiter()
                .GetResult();

        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = IsAccessibilityOperationSuccessful(output),
            Message = output
        };
    }

    private NovaCommandResult EditAccessibilityValue(
        NovaCommand command)
    {
        if (!command.Arguments.ContainsKey("text"))
        {
            return new NovaCommandResult
            {
                CommandId = command.Id,
                Success = false,
                Message =
                    "edit_accessibility_value requires a text argument."
            };
        }

        var mode = GetArgument(command, "mode");

        var validModes = new[]
        {
            "replace",
            "append",
            "clear_then_type",
            "only_if_empty",
            "stop_if_non_empty"
        };

        if (!string.IsNullOrWhiteSpace(mode) &&
            !validModes.Contains(
                mode,
                StringComparer.OrdinalIgnoreCase))
        {
            return new NovaCommandResult
            {
                CommandId = command.Id,
                Success = false,
                Message = $"Unsupported edit mode: {mode}."
            };
        }

        var output =
            _accessibilityValueSetter
                .SetValueAsync(command.Arguments)
                .GetAwaiter()
                .GetResult();

        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = IsAccessibilityOperationSuccessful(output),
            Message = output
        };
    }

    private async Task<NovaCommandResult> BluetoothAsync(
        NovaCommand command)
    {
        var action = GetArgument(command, "action");
        if (string.IsNullOrWhiteSpace(action))
            action = "status";

        var (success, message) =
            await _bluetooth.RunAsync(
                action,
                GetArgument(command, "name"),
                GetArgument(command, "address"));

        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = success,
            Message = message
        };
    }

    private async Task<NovaCommandResult> WebAsync(NovaCommand command)
    {
        var (success, payload) = await _web.ExecuteAsync(command.Type, command.Arguments);
        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = success,
            Message = payload
        };
    }

    private async Task<NovaCommandResult> WorkspaceContextAsync(NovaCommand command)
    {
        var includePageText = string.Equals(
            GetArgument(command, "includePageText"),
            "true",
            StringComparison.OrdinalIgnoreCase);
        var (ok, payload) = await _workspace.CaptureAsync(includePageText);
        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = ok,
            Message = payload
        };
    }

    private async Task<NovaCommandResult> RecordScreenAsync(NovaCommand command)
    {
        var duration = int.TryParse(GetArgument(command, "duration"), out var secs) ? secs : 10;
        var path = GetArgument(command, "path");
        var (ok, payload) = await _screenRecorder.RecordFixedAsync(duration, path);
        return new NovaCommandResult { CommandId = command.Id, Success = ok, Message = payload };
    }

    private async Task<NovaCommandResult> RecordStartAsync(NovaCommand command)
    {
        var path = GetArgument(command, "path");
        var warmupMs = int.TryParse(GetArgument(command, "warmupMs"), out var w) ? w : MacScreenRecorder.DefaultWarmupMs;
        var (ok, payload) = await _screenRecorder.StartRecordingAsync(path, warmupMs);
        return new NovaCommandResult { CommandId = command.Id, Success = ok, Message = payload };
    }

    private async Task<NovaCommandResult> RecordStopAsync(NovaCommand command)
    {
        var postRollMs = int.TryParse(GetArgument(command, "postRollMs"), out var pr) ? pr : MacScreenRecorder.DefaultPostRollMs;
        var minDurationMs = int.TryParse(GetArgument(command, "minDurationMs"), out var md) ? md : MacScreenRecorder.DefaultMinConfirmationMs;
        var (ok, payload) = await _screenRecorder.StopRecordingAsync(postRollMs, minDurationMs);
        return new NovaCommandResult { CommandId = command.Id, Success = ok, Message = payload };
    }

    private async Task<NovaCommandResult> VerifyVideoMotionAsync(NovaCommand command)
    {
        var duration = int.TryParse(GetArgument(command, "duration"), out var secs) ? secs : 4;
        var (ok, payload) = await _screenRecorder.VerifyMotionAsync(duration);
        return new NovaCommandResult { CommandId = command.Id, Success = ok, Message = payload };
    }

    private async Task<NovaCommandResult> CaptureStoryboardAsync(NovaCommand command)
    {
        var duration = int.TryParse(GetArgument(command, "duration"), out var secs) ? secs : 4;
        var (ok, payload) = await _screenRecorder.CaptureStoryboardAsync(duration);
        return new NovaCommandResult { CommandId = command.Id, Success = ok, Message = payload };
    }

    private async Task<NovaCommandResult> CaptureGuideFrameAsync(NovaCommand command)
    {
        var (ok, path, thumbB64, error) = await _screenshot.CaptureGuideFrameAsync();
        if (!ok)
        {
            return new NovaCommandResult
            {
                CommandId = command.Id,
                Success = false,
                Message = JsonSerializer.Serialize(new { success = false, error = error ?? "Guide capture failed." })
            };
        }

        var fgApp = string.Empty;
        try { fgApp = _applicationController.GetForegroundApp(); } catch { }
        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = true,
            Message = JsonSerializer.Serialize(new
            {
                success = true,
                path,
                app = fgApp,
                thumbBase64 = thumbB64
            })
        };
    }

    private async Task<NovaCommandResult> SyncContactsAsync(NovaCommand command)
    {
        var scriptPath = Path.Combine(AppContext.BaseDirectory, "contacts_sync.swift");
        if (!File.Exists(scriptPath))
        {
            return new NovaCommandResult
            {
                CommandId = command.Id,
                Success = false,
                Message = "{\"success\":false,\"error\":\"contacts_sync.swift was not found.\"}"
            };
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var process = new System.Diagnostics.Process
        {
            StartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "/usr/bin/swift",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        process.StartInfo.ArgumentList.Add(scriptPath);
        try
        {
            process.Start();
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
            await process.WaitForExitAsync(cts.Token);
            var stdout = (await stdoutTask).Trim();
            var stderr = (await stderrTask).Trim();
            if (string.IsNullOrWhiteSpace(stdout))
            {
                return new NovaCommandResult
                {
                    CommandId = command.Id,
                    Success = false,
                    Message = JsonSerializer.Serialize(new { success = false, error = string.IsNullOrWhiteSpace(stderr) ? "Contacts sync returned no output." : stderr })
                };
            }
            var ok = stdout.Contains("\"success\":true", StringComparison.OrdinalIgnoreCase);
            return new NovaCommandResult { CommandId = command.Id, Success = ok, Message = stdout };
        }
        catch (Exception ex)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            return new NovaCommandResult
            {
                CommandId = command.Id,
                Success = false,
                Message = JsonSerializer.Serialize(new { success = false, error = ex.Message })
            };
        }
    }

    private static bool IsAccessibilityOperationSuccessful(
        string output)
    {
        // The last JSON line is the helper's verdict (see AccessibilityResultInterpreter).
        return AccessibilityResultInterpreter.Interpret(output).Success;
    }


    private NovaCommandResult InspectAccessibility(
        NovaCommand command)
    {
        var appName = GetArgument(command, "app");
        var maxDepth = int.TryParse(GetArgument(command, "maxDepth"), out var depthValue)
            ? Math.Clamp(depthValue, 0, 40)
            : 12;
        var maxElements = int.TryParse(GetArgument(command, "maxElements"), out var elementLimit)
            ? Math.Clamp(elementLimit, 1, 5000)
            : 80;

        var elements =
            _accessibilityInspector
                .InspectAsync(appName, maxDepth, maxElements)
                .GetAwaiter()
                .GetResult();

        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = true,
            Message = JsonSerializer.Serialize(elements)
        };
    }
}
