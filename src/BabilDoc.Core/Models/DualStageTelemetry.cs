namespace BabilDoc.Core.Models;

/// <summary>
/// Execution metrics and timing telemetry for dual-stage translation pipeline operations.
/// </summary>
public sealed record DualStageTelemetry(
    double Stage1ElapsedMs,
    double Stage2ElapsedMs,
    double TotalElapsedMs,
    string Stage1EngineName,
    string Stage2EngineName,
    string SourceLang,
    string IntermediateLang,
    string TargetLang
)
{
    public double Stage1DurationMs => Stage1ElapsedMs;
    public double Stage2DurationMs => Stage2ElapsedMs;
    public double TotalDurationMs => TotalElapsedMs;
}
