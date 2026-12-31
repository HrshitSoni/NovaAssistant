using System.Text.Json;
using Nova.Core.Commands;
using Nova.Core.Computer;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.Execution.Recipes;
using Xunit;

namespace Nova.Tests;

public class RecipeCheckTests
{
    private sealed class NoProcesses : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(
            string file,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken) =>
            Task.FromResult(new ProcessResult(0, string.Empty, string.Empty, false));
    }

    private sealed class FakeGateway : IDeviceCommandGateway
    {
        private readonly Func<string, string> _inspect;

        public FakeGateway(Func<string, string> inspect) => _inspect = inspect;

        public void EnsureOnline(string deviceId)
        {
        }

        public Task<NovaCommandResult> SendAsync(
            string deviceId,
            string type,
            Dictionary<string, string> arguments,
            CancellationToken cancellationToken) =>
            Task.FromResult(type switch
            {
                "computer.get_foreground_app" => new NovaCommandResult
                {
                    Success = true,
                    Message = "Safari"
                },
                "computer.inspect_accessibility" => new NovaCommandResult
                {
                    Success = true,
                    Message = _inspect(arguments["app"])
                },
                _ => new NovaCommandResult { Success = false }
            });
    }

    private static DefaultRecipeCheckEvaluator Build(Func<string, string> inspect) =>
        new(new NoProcesses(), new FakeGateway(inspect))
        {
            Delay = (_, _) => Task.CompletedTask
        };

    private static string Elements(params AccessibilityElement[] elements) =>
        JsonSerializer.Serialize(elements);

    private static RecipeBindings Bindings() =>
        new(new Dictionary<string, string> { ["deviceId"] = "mac-1" });

    [Fact]
    public async Task PageLoaded_AcceptsAChangedTitleNamingTheDestination()
    {
        var evaluator = Build(_ => Elements(
            new AccessibilityElement { Role = "AXWindow", Title = "Example Domain" },
            new AccessibilityElement
            {
                Role = "AXTextField",
                Title = "Address",
                Value = "https://example.com/article"
            }));

        var result = await evaluator.EvaluateAsync(
            new RecipeCheck
            {
                Check = "page_loaded",
                Args = { ["url"] = "https://example.com/article" }
            },
            Bindings(),
            CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Contains("title", result.Evidence, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PageLoaded_RejectsAddressBarTextAsProof()
    {
        var evaluator = Build(_ => Elements(
            new AccessibilityElement { Role = "AXWindow", Title = "New Tab" },
            new AccessibilityElement
            {
                Role = "AXTextField",
                Title = "Address and search bar",
                Value = "https://example.com"
            }));

        var result = await evaluator.EvaluateAsync(
            new RecipeCheck
            {
                Check = "page_loaded",
                Args = { ["url"] = "https://example.com" }
            },
            Bindings(),
            CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("typing is not proof", result.Error);
    }

    [Fact]
    public async Task PageLoaded_AcceptsAPageUrlWhenTheTitleIsStillAPlaceholder()
    {
        var evaluator = Build(_ => Elements(
            new AccessibilityElement { Role = "AXWindow", Title = "New Tab" },
            new AccessibilityElement
            {
                Role = "AXWebArea",
                Value = "https://example.com/article"
            }));

        var result = await evaluator.EvaluateAsync(
            new RecipeCheck
            {
                Check = "page_loaded",
                Args = { ["url"] = "https://example.com/article" }
            },
            Bindings(),
            CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Contains("URL", result.Evidence);
    }
}
