namespace SmartGrid.Tests;

/// <summary>
/// Tests in which equipment or a server must answer within real seconds, and tests of speed. Beside the others they would fail for no reason: while
/// dozens of applications start and create databases, the simulator waits for a free thread longer than a command may.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RealTime
{
    public const string Name = "Real time";
}
