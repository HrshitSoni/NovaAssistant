using Nova.Core.Commands;

namespace Nova.Core.Workflows;

public class NovaWorkflowStep
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    public NovaCommand Command { get; set; } = new();

    public List<string> DependsOn { get; set; } = new();
}