namespace Nova.Server.Knowledge.Applications;

public class ApplicationKnowledge
{
    public string Application { get; set; } = string.Empty;

    public string BundleId { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    public DateTime UpdatedAt { get; set; }

    public List<CapabilityDefinition> Capabilities { get; set; } = new();
}