using Microsoft.Extensions.Configuration;
using Nova.Server.AI.Agent.Engine;
using Xunit;

namespace Nova.Tests;

public class AgentOptionsTests
{
    private static AgentOptions FromConfig(params (string Key, string Value)[] values) =>
        AgentOptions.FromConfiguration(
            new ConfigurationBuilder()
                .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
                .Build());

    [Fact]
    public void NoConfiguration_KeepsDefaults()
    {
        var options = AgentOptions.FromConfiguration(null);

        Assert.Equal(4096, options.PlannerContextTokens);
        Assert.Equal(10348, options.MaxPromptChars);
    }

    [Fact]
    public void PlannerContextTokens_ShrinksThePromptBudget()
    {
        // Cloud free tiers are limited by tokens per minute, so the prompt size must be tunable
        // per provider without a rebuild.
        var options = FromConfig(("Agent:PlannerContextTokens", "2800"));

        Assert.Equal(2800, options.PlannerContextTokens);
        Assert.Equal((int)((2800 - 400) * 2.8), options.MaxPromptChars);
    }

    [Fact]
    public void UnparseableValues_KeepDefaults()
    {
        var options = FromConfig(
            ("Agent:PlannerContextTokens", "lots"),
            ("Agent:MaxRecoveryPerSubgoal", "0"),
            ("Agent:CharsPerToken", "-1"));

        Assert.Equal(4096, options.PlannerContextTokens);
        Assert.Equal(4, options.MaxRecoveryPerSubgoal);
        Assert.Equal(2.8, options.CharsPerToken);
    }
}
