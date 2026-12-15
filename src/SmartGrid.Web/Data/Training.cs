namespace SmartGrid.Web.Data;

/// <summary>An exercise as the instructor has prepared it. Its elements belong to one network.</summary>
public sealed class TrainingScenarioRow
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    /// <summary>See <see cref="Core.TrainingScenario"/>.</summary>
    public string Json { get; set; } = "";
    public string Network { get; set; } = "";
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    /// <summary>Not offered any more. What was done with it stays.</summary>
    public bool Archived { get; set; }
}

public enum TrainingRunStatus { Assigned, Running, Finished, Interrupted }

/// <summary>One person doing one exercise. Never mixed with the journal and the outages of the real network.</summary>
public sealed class TrainingRunRow
{
    public int Id { get; set; }
    public int ScenarioId { get; set; }
    public string Name { get; set; } = "";
    /// <summary>As it was when the exercise was given.</summary>
    public string ScenarioJson { get; set; } = "";
    public string Network { get; set; } = "";
    /// <summary>User name.</summary>
    public string Trainee { get; set; } = "";
    public string TraineeName { get; set; } = "";
    /// <summary>Empty when the trainee has chosen the exercise.</summary>
    public string AssignedBy { get; set; } = "";
    public TrainingRunStatus Status { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    /// <summary>Of 100, as calculated by the system.</summary>
    public int? Points { get; set; }
    /// <summary>See <see cref="Core.TrainingRecord"/>.</summary>
    public string? RecordJson { get; set; }
    /// <summary>What the instructor has decided. The points alone decide nothing.</summary>
    public bool? Passed { get; set; }
    public string Comment { get; set; } = "";
    public string ConcludedBy { get; set; } = "";
    public DateTime? ConcludedAt { get; set; }
}
