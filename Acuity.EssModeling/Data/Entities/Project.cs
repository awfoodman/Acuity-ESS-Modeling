namespace Acuity.EssModeling.Data.Entities;

public class Project
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedUtc { get; set; }

    // Navigation
    public MicrogridConfig? MicrogridConfig { get; set; }
    public UtilityRate? UtilityRate { get; set; }
    public List<IntervalDataset> Datasets { get; set; } = new();
    public List<ModelVersion> ModelVersions { get; set; } = new();
}
