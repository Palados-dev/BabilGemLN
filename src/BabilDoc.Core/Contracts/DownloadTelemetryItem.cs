namespace BabilDoc.Core.Contracts;

/// <summary>
/// Real-time download progress and transfer telemetry for bootstrapping runtimes and models.
/// </summary>
public sealed class DownloadTelemetryItem
{
    public string ComponentKey { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string SourceUrl { get; init; } = string.Empty;
    public string LocalTargetPath { get; init; } = string.Empty;
    public long BytesReceived { get; set; }
    public long TotalBytes { get; set; }
    public double ProgressPercentage { get; set; }
    public double SpeedMBps { get; set; }
    public TimeSpan? EstimatedTimeRemaining { get; set; }
    public string StageStatus { get; set; } = "Idle";
}
