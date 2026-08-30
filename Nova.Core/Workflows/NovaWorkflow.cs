namespace Nova.Core.Workflows;

public class NovaWorkflow
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    public List<NovaWorkflowStep> Steps { get; set; } = new();
}