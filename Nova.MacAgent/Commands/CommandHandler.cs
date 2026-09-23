using System.Text.Json;
using Nova.Core.Commands;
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
    private readonly MacApplicationController _applicationController;
    private readonly MacInputController _inputController;
    private readonly MacScreenInspector _screenInspector;
    private readonly MacAccessibilityInspector _accessibilityInspector;
    private readonly AccessibilityQueryEngine _accessibilityQueryEngine;
    private readonly MacAccessibilityActionInvoker _accessibilityActionInvoker;

    public CommandHandler()
    {
        _appLauncher = new MacAppLauncher();
        _urlLauncher = new MacUrlLauncher();
        _screenshot = new MacScreenshot();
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

        _inputController.Click(x, y);

        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = true,
            Message =
                $"Clicked at ({x}, {y})."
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

        _inputController.DoubleClick(x, y);

        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = true,
            Message =
                $"Double-clicked at ({x}, {y})."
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
                TitleContains = GetArgument(command, "titleContains"),
                DescriptionContains = GetArgument(command, "descriptionContains"),
                ValueContains = GetArgument(command, "valueContains"),
                Action = GetArgument(command, "action")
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

        var elements =
            _accessibilityInspector
                .InspectAsync()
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
            Success = true,
            Message = output
        };
    }


    private NovaCommandResult InspectAccessibility(
        NovaCommand command)
    {
        var elements =
            _accessibilityInspector
                .InspectAsync()
                .GetAwaiter()
                .GetResult();

        return new NovaCommandResult
        {
            CommandId = command.Id,
            Success = true,
            Message =
                JsonSerializer.Serialize(
                    elements)
        };
    }
}
