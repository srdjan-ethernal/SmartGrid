using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using SmartGrid.Core;

namespace SmartGrid.Web.Data;

public sealed class DmsUser : IdentityUser
{
    public string DisplayName { get; set; } = "";
    /// <summary>One of <see cref="Security.Roles"/>.</summary>
    public string Role { get; set; } = "";
    public bool Active { get; set; } = true;
    /// <summary>Set while the password is the one an administrator handed out.</summary>
    public bool MustChangePassword { get; set; }
    /// <summary>A copy of an account kept in the centre. Here it cannot be changed.</summary>
    public bool Central { get; set; }
    /// <summary>For the crew role: whose orders the user sees.</summary>
    public int? CrewId { get; set; }
}

/// <summary>Permanent operations log. Rows are only ever added.</summary>
public sealed class EventRow
{
    public long Id { get; set; }
    public DateTime Time { get; set; }
    public DateTime RecordedAt { get; set; }
    public string Source { get; set; } = "";
    public string Text { get; set; } = "";
    public Severity Severity { get; set; }
    /// <summary>Entries of a simulation must never be taken for something that happened in the network.</summary>
    public OperatingMode Mode { get; set; }
    /// <summary>See <see cref="Security.JournalSeal"/>. Empty for entries written before the journal was sealed.</summary>
    public string Hash { get; set; } = "";
}

public sealed class HistoryRow
{
    public long Id { get; set; }
    /// <summary>See <see cref="EngineState.HistoryKey"/>.</summary>
    public string ModelFingerprint { get; set; } = "";
    public DateTime Time { get; set; }
    public double DemandKw { get; set; }
    public double PvKw { get; set; }
    public double SupplyKw { get; set; }
    public double LossesKw { get; set; }
    public double MinVoltagePu { get; set; }
    public double MaxVoltagePu { get; set; }
    public double[] FeederKw { get; set; } = [];
    /// <summary>See <see cref="HistoryPoint.FeederLossesKw"/>.</summary>
    public double[] FeederLossesKw { get; set; } = [];
}

/// <summary>Latest engine state: one row per simulated network, one for the equipment and one for the trial.</summary>
public sealed class StateRow
{
    /// <summary>See <see cref="EngineState.Key"/>.</summary>
    public string ModelFingerprint { get; set; } = "";
    public DateTime SavedAt { get; set; }
    public string Json { get; set; } = "";
    /// <summary>The network the state belongs to, kept only for work with equipment, where it may change.</summary>
    public string? ModelJson { get; set; }
}

/// <summary>A command written down before it was sent to the equipment, so that no interruption can hide it.</summary>
public sealed class CommandRow
{
    public long Id { get; set; }
    public OperatingMode Mode { get; set; }
    /// <summary>See <see cref="PendingCommand.Id"/>.</summary>
    public int CommandId { get; set; }
    public string Switch { get; set; } = "";
    public bool Close { get; set; }
    public string User { get; set; } = "";
    public int PlanId { get; set; }
    public int Step { get; set; }
    public DateTime Time { get; set; }
    public DateTime RecordedAt { get; set; }
    /// <summary>When the engine stopped waiting for the outcome. What the outcome was is in the journal.</summary>
    public DateTime? EndedAt { get; set; }
}

/// <summary>Mode of operation and the list of signals. There is at most one row.</summary>
public sealed class ScadaRow
{
    public int Id { get; set; }
    public OperatingMode Mode { get; set; }
    /// <summary>The imported list, null while there is none.</summary>
    public string? Json { get; set; }
    public string FileName { get; set; } = "";
    public DateTime ImportedAt { get; set; }
    public string ImportedBy { get; set; } = "";
}

public class DmsDb : IdentityUserContext<DmsUser>
{
    public DmsDb(DbContextOptions<DmsDb> options) : base(options) { }
    protected DmsDb(DbContextOptions options) : base(options) { }

    public DbSet<EventRow> Events => Set<EventRow>();
    public DbSet<HistoryRow> History => Set<HistoryRow>();
    public DbSet<StateRow> States => Set<StateRow>();
    public DbSet<NetworkRow> Networks => Set<NetworkRow>();
    public DbSet<NetworkLogRow> NetworkLog => Set<NetworkLogRow>();
    public DbSet<CommandRow> Commands => Set<CommandRow>();
    public DbSet<ScadaRow> Scada => Set<ScadaRow>();
    public DbSet<OutageRow> Outages => Set<OutageRow>();
    public DbSet<CurtailmentRow> Curtailments => Set<CurtailmentRow>();
    public DbSet<LoadDayRow> LoadDays => Set<LoadDayRow>();
    public DbSet<TemperatureRow> Temperatures => Set<TemperatureRow>();
    public DbSet<CallRow> Calls => Set<CallRow>();
    public DbSet<OrderRow> Orders => Set<OrderRow>();
    public DbSet<OrderLogRow> OrderLog => Set<OrderLogRow>();
    public DbSet<WorkPlanRow> WorkPlans => Set<WorkPlanRow>();
    public DbSet<CrewRow> Crews => Set<CrewRow>();
    public DbSet<OrderPhotoRow> OrderPhotos => Set<OrderPhotoRow>();
    public DbSet<AssetRow> Assets => Set<AssetRow>();
    public DbSet<AssetRecordRow> AssetRecords => Set<AssetRecordRow>();
    public DbSet<MaintenancePlanRow> MaintenancePlans => Set<MaintenancePlanRow>();
    public DbSet<AssetLifeRow> AssetLives => Set<AssetLifeRow>();

    public DbSet<SettingRow> Settings => Set<SettingRow>();
    public DbSet<DutyRow> Duties => Set<DutyRow>();
    public DbSet<HandoverRow> Handovers => Set<HandoverRow>();
    public DbSet<RegionRow> Regions => Set<RegionRow>();
    public DbSet<RegionAccessRow> RegionAccess => Set<RegionAccessRow>();
    public DbSet<RegionEventRow> RegionEvents => Set<RegionEventRow>();
    public DbSet<CenterOutageRow> CenterOutages => Set<CenterOutageRow>();
    public DbSet<CenterOrderRow> CenterOrders => Set<CenterOrderRow>();
    public DbSet<ControlLeaseRow> ControlLeases => Set<ControlLeaseRow>();
    public DbSet<TrialRunRow> TrialRuns => Set<TrialRunRow>();
    public DbSet<TrialFindingRow> TrialFindings => Set<TrialFindingRow>();
    public DbSet<TrialComparisonRow> TrialComparisons => Set<TrialComparisonRow>();
    public DbSet<CommissioningRow> Commissioning => Set<CommissioningRow>();
    public DbSet<AcceptanceRow> Acceptances => Set<AcceptanceRow>();
    public DbSet<ExternalSystemRow> ExternalSystems => Set<ExternalSystemRow>();
    public DbSet<MeteringPointRow> MeteringPoints => Set<MeteringPointRow>();
    public DbSet<StationAreaRow> StationAreas => Set<StationAreaRow>();
    public DbSet<KeyCustomerRow> KeyCustomers => Set<KeyCustomerRow>();
    public DbSet<GisDifferenceRow> GisDifferences => Set<GisDifferenceRow>();
    public DbSet<GisCheckRow> GisChecks => Set<GisCheckRow>();
    public DbSet<ShedRequestRow> ShedRequests => Set<ShedRequestRow>();
    public DbSet<FaultRecordingRow> FaultRecordings => Set<FaultRecordingRow>();
    public DbSet<FaultFindingRow> FaultFindings => Set<FaultFindingRow>();
    public DbSet<TransformerDataRow> TransformerData => Set<TransformerDataRow>();
    public DbSet<IslandBatteryRow> IslandBatteries => Set<IslandBatteryRow>();
    public DbSet<IslandRunRow> IslandRuns => Set<IslandRunRow>();
    public DbSet<SensorRow> Sensors => Set<SensorRow>();
    public DbSet<KeyContactRow> KeyContacts => Set<KeyContactRow>();
    public DbSet<MeterEventRow> MeterEvents => Set<MeterEventRow>();
    public DbSet<MeterStateRow> MeterStates => Set<MeterStateRow>();
    public DbSet<TrainingScenarioRow> TrainingScenarios => Set<TrainingScenarioRow>();
    public DbSet<TrainingRunRow> TrainingRuns => Set<TrainingRunRow>();
    public DbSet<DataProtectionKeyRow> DataProtectionKeys => Set<DataProtectionKeyRow>();
    public DbSet<SubscriberRow> Subscribers => Set<SubscriberRow>();
    public DbSet<CustomerMessageRow> CustomerMessages => Set<CustomerMessageRow>();
    public DbSet<ConnectionRequestRow> ConnectionRequests => Set<ConnectionRequestRow>();
    public DbSet<InspectionAnswerRow> InspectionAnswers => Set<InspectionAnswerRow>();
    public DbSet<FlexibleResourceRow> FlexibleResources => Set<FlexibleResourceRow>();
    public DbSet<FlexRequestRow> FlexRequests => Set<FlexRequestRow>();
    public DbSet<MeterRegisterRow> MeterRegisters => Set<MeterRegisterRow>();
    public DbSet<StationEnergyRow> StationEnergy => Set<StationEnergyRow>();
    public DbSet<ContingencyRunRow> ContingencyRuns => Set<ContingencyRunRow>();
    public DbSet<MeterDayRow> MeterDays => Set<MeterDayRow>();
    public DbSet<ModelSettingRow> ModelSettings => Set<ModelSettingRow>();
    public DbSet<ModelVersionRow> ModelVersions => Set<ModelVersionRow>();
    public DbSet<ModelAnswerRow> ModelAnswers => Set<ModelAnswerRow>();
    public DbSet<ProposalRow> Proposals => Set<ProposalRow>();
    public DbSet<WeatherRow> Weather => Set<WeatherRow>();
    public DbSet<EnergyDayRow> EnergyDays => Set<EnergyDayRow>();
    public DbSet<StockItemRow> StockItems => Set<StockItemRow>();
    public DbSet<StockMoveRow> StockMoves => Set<StockMoveRow>();
    public DbSet<VoltageWeekRow> VoltageWeeks => Set<VoltageWeekRow>();
    public DbSet<VoltageDeviationRow> VoltageDeviations => Set<VoltageDeviationRow>();

    /// <summary>PostgreSQL keeps times with and without a zone apart. Grid time has no zone, and the zone of the others is known.</summary>
    private sealed class PlainTime() : ValueConverter<DateTime, DateTime>(v => DateTime.SpecifyKind(v, DateTimeKind.Unspecified), v => v);
    private sealed class UtcTime() : ValueConverter<DateTime, DateTime>(v => DateTime.SpecifyKind(v, DateTimeKind.Unspecified), v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

    protected override void ConfigureConventions(ModelConfigurationBuilder configuration)
    {
        if (Database.IsNpgsql()) configuration.Properties<DateTime>().HaveConversion<PlainTime>().HaveColumnType("timestamp without time zone");
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        var postgres = Database.IsNpgsql();
        if (postgres) builder.HasCollation("ignore_case", "und-u-ks-level2", "icu", deterministic: false);
        builder.Entity<SettingRow>().HasKey(x => x.Key);
        builder.Entity<DutyRow>().HasIndex(x => x.To);
        builder.Entity<HandoverRow>().HasIndex(x => x.WrittenAt);
        builder.Entity<RegionRow>(e =>
        {
            e.HasKey(x => x.Code);
            e.Property(x => x.LastSeenAt).HasConversion<UtcTime>();
        });
        builder.Entity<RegionAccessRow>().HasKey(x => new { x.UserId, x.Region });
        builder.Entity<RegionAccessRow>().HasIndex(x => x.Region);
        builder.Entity<RegionEventRow>(e =>
        {
            e.HasIndex(x => new { x.Region, x.Instance, x.SourceId }).IsUnique();
            e.HasIndex(x => x.RecordedAt);
            e.Property(x => x.RecordedAt).HasConversion<UtcTime>();
        });
        builder.Entity<CenterOutageRow>(e =>
        {
            e.HasIndex(x => new { x.Region, x.Key }).IsUnique();
            e.HasIndex(x => new { x.Region, x.Scope, x.StartedAt });
            e.HasIndex(x => x.EndedAt);
            e.Property(x => x.ReceivedAt).HasConversion<UtcTime>();
        });
        builder.Entity<CenterOrderRow>(e =>
        {
            e.HasIndex(x => new { x.Region, x.Instance, x.SourceId }).IsUnique();
            e.HasIndex(x => new { x.Region, x.Scope, x.Status });
            e.Property(x => x.ReceivedAt).HasConversion<UtcTime>();
        });
        builder.Entity<DmsUser>(e =>
        {
            e.Property(x => x.DisplayName).HasMaxLength(100);
            e.Property(x => x.Role).HasMaxLength(30);
        });
        builder.Entity<EventRow>(e =>
        {
            e.HasIndex(x => x.Source);
            e.Property(x => x.RecordedAt).HasConversion<UtcTime>();
        });
        builder.Entity<ScadaRow>().Property(x => x.ImportedAt).HasConversion<UtcTime>();
        builder.Entity<CommandRow>(e =>
        {
            e.HasIndex(x => x.Mode).HasFilter(postgres ? "\"EndedAt\" IS NULL" : "EndedAt IS NULL");
            e.Property(x => x.RecordedAt).HasConversion<UtcTime>();
        });
        builder.Entity<HistoryRow>().HasIndex(x => new { x.ModelFingerprint, x.Time });
        builder.Entity<StateRow>().HasKey(x => x.ModelFingerprint);
        builder.Entity<NetworkRow>(e =>
        {
            e.HasIndex(x => x.Active).IsUnique().HasFilter(postgres ? "\"Active\"" : "Active = 1");
            e.Property(x => x.ImportedAt).HasConversion<UtcTime>();
            e.Property(x => x.Status).IsConcurrencyToken();
        });
        builder.Entity<NetworkLogRow>(e =>
        {
            e.HasIndex(x => x.NetworkId);
            e.Property(x => x.At).HasConversion<UtcTime>();
        });
        builder.Entity<OutageRow>(e =>
        {
            e.HasIndex(x => x.Key).IsUnique();
            e.HasIndex(x => new { x.Scope, x.StartedAt });
            e.HasMany(x => x.Stations).WithOne().HasForeignKey(x => x.OutageId);
        });
        builder.Entity<CurtailmentRow>(e =>
        {
            e.HasIndex(x => x.Key).IsUnique();
            e.HasIndex(x => new { x.Scope, x.StartedAt });
        });
        builder.Entity<LoadDayRow>(e =>
        {
            e.HasIndex(x => new { x.Scope, x.Day, x.Feeder }).IsUnique();
            e.HasIndex(x => new { x.Scope, x.Feeder, x.Day });
        });
        builder.Entity<TemperatureRow>(e =>
        {
            e.HasKey(x => x.Day);
            e.Property(x => x.EnteredAt).HasConversion<UtcTime>();
        });
        builder.Entity<InterruptionRow>().HasIndex(x => new { x.OutageId, x.Position }).IsUnique();
        builder.Entity<CallRow>().HasIndex(x => new { x.Scope, x.ClosedAt });
        builder.Entity<CrewRow>().HasIndex(x => x.Name).IsUnique();
        builder.Entity<OrderRow>(e =>
        {
            e.HasIndex(x => new { x.Scope, x.Status });
            e.HasOne(x => x.Crew).WithMany().HasForeignKey(x => x.CrewId).OnDelete(DeleteBehavior.Restrict);
            e.Property(x => x.Version).IsConcurrencyToken();
            e.HasMany(x => x.Steps).WithOne().HasForeignKey(x => x.OrderId);
            e.HasMany(x => x.Materials).WithOne().HasForeignKey(x => x.OrderId);
            e.HasMany(x => x.Log).WithOne().HasForeignKey(x => x.OrderId);
            e.HasIndex(x => x.AssetId);
        });
        builder.Entity<WorkPlanRow>(e =>
        {
            e.HasIndex(x => x.OrderId).IsUnique();
            e.HasIndex(x => new { x.Scope, x.Status });
            e.HasOne<OrderRow>().WithMany().HasForeignKey(x => x.OrderId);
        });
        builder.Entity<OrderPhotoRow>(e =>
        {
            e.HasIndex(x => new { x.OrderId, x.Hash }).IsUnique();
            e.HasOne<OrderRow>().WithMany().HasForeignKey(x => x.OrderId);
        });
        builder.Entity<AssetRow>(e =>
        {
            e.HasIndex(x => new { x.Scope, x.Code }).IsUnique();
            e.HasIndex(x => new { x.Scope, x.Element });
            e.Property(x => x.Code).UseCollation(postgres ? "ignore_case" : "NOCASE");
            e.Property(x => x.Version).IsConcurrencyToken();
            e.HasMany(x => x.Records).WithOne().HasForeignKey(x => x.AssetId);
        });
        builder.Entity<AssetLifeRow>().HasKey(x => x.Kind);
        builder.Entity<OrderLogRow>().Property(x => x.RecordedAt).HasConversion<UtcTime>();
        builder.Entity<TrialRunRow>(e =>
        {
            e.Property(x => x.StartedAt).HasConversion<UtcTime>();
            e.Property(x => x.EndedAt).HasConversion(v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Unspecified) : v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);
        });
        builder.Entity<TrialFindingRow>(e =>
        {
            e.HasIndex(x => new { x.RunId, x.Key });
            e.Property(x => x.FoundAt).HasConversion<UtcTime>();
            e.Property(x => x.LastSeenAt).HasConversion<UtcTime>();
            e.Property(x => x.ResolvedAt).HasConversion(v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Unspecified) : v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);
        });
        builder.Entity<TrialComparisonRow>(e =>
        {
            e.HasIndex(x => x.RunId);
            e.Property(x => x.At).HasConversion<UtcTime>();
        });
        builder.Entity<CommissioningRow>(e =>
        {
            e.ToTable("Commissioning");
            e.HasIndex(x => new { x.Mode, x.Switch });
            e.Property(x => x.At).HasConversion<UtcTime>();
        });
        builder.Entity<AcceptanceRow>(e =>
        {
            e.Property(x => x.At).HasConversion<UtcTime>();
            e.Property(x => x.WithdrawnAt).HasConversion(v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Unspecified) : v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);
        });
        builder.Entity<ExternalSystemRow>(e =>
        {
            e.HasIndex(x => x.KeyHash).IsUnique();
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.Name).HasMaxLength(Integration.MaxNameLength);
            e.Property(x => x.CreatedAt).HasConversion<UtcTime>();
            e.Property(x => x.LastSeenAt).HasConversion(v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Unspecified) : v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);
            e.Property(x => x.LastErrorAt).HasConversion(v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Unspecified) : v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);
        });
        builder.Entity<MeteringPointRow>(e =>
        {
            e.ToTable("MeteringPoints");
            e.HasKey(x => x.Number);
            e.Property(x => x.Number).HasMaxLength(40);
            e.Property(x => x.Phase).HasMaxLength(4);
            e.HasIndex(x => new { x.Station, x.LowFeeder });
        });
        builder.Entity<StationAreaRow>(e =>
        {
            e.ToTable("StationAreas");
            e.HasKey(x => x.Station);
            e.Property(x => x.Station).HasMaxLength(60);
            e.Property(x => x.Place).HasMaxLength(200);
            e.Property(x => x.Streets).HasMaxLength(SmartGrid.Import.ExcelStationAreas.MaxStreets);
        });
        builder.Entity<GisDifferenceRow>(e =>
        {
            e.ToTable("GisDifferences");
            e.Property(x => x.Element).HasMaxLength(60);
            e.Property(x => x.Ours).HasMaxLength(400);
            e.Property(x => x.Theirs).HasMaxLength(400);
            e.Property(x => x.DecidedBy).HasMaxLength(256);
            e.Ignore(x => x.Key);
            e.Ignore(x => x.Difference);
            e.HasIndex(x => x.Status);
        });
        builder.Entity<GisCheckRow>(e =>
        {
            e.ToTable("GisChecks");
            e.Property(x => x.File).HasMaxLength(260);
            e.Property(x => x.By).HasMaxLength(256);
            e.Property(x => x.Note).HasMaxLength(2000);
        });
        builder.Entity<SensorRow>(e =>
        {
            e.ToTable("Sensors");
            e.Property(x => x.Scope).HasMaxLength(100);
            e.Property(x => x.Topic).HasMaxLength(200);
            e.Property(x => x.Station).HasMaxLength(100);
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.LastText).HasMaxLength(200);
            e.Property(x => x.LastAt).HasConversion(v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Unspecified) : v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);
            e.HasIndex(x => new { x.Scope, x.Topic }).IsUnique();
        });
        builder.Entity<IslandBatteryRow>(e =>
        {
            e.ToTable("IslandBatteries");
            e.Property(x => x.Scope).HasMaxLength(100);
            e.Property(x => x.Station).HasMaxLength(100);
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.UpdatedBy).HasMaxLength(256);
            e.Property(x => x.UpdatedAt).HasConversion<UtcTime>();
            e.HasIndex(x => new { x.Scope, x.Name }).IsUnique();
        });
        builder.Entity<IslandRunRow>(e =>
        {
            e.ToTable("IslandRuns");
            e.Property(x => x.Scope).HasMaxLength(100);
            e.Property(x => x.Battery).HasMaxLength(200);
            e.Property(x => x.StartedBy).HasMaxLength(256);
            e.Property(x => x.EndedBy).HasMaxLength(256);
            e.Property(x => x.Note).HasMaxLength(2000);
            e.Property(x => x.StartedAt).HasConversion(v => DateTime.SpecifyKind(v, DateTimeKind.Unspecified), v => v);
            e.Property(x => x.EndedAt).HasConversion(v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Unspecified) : v, v => v);
            e.HasIndex(x => new { x.Scope, x.Status });
        });
        builder.Entity<TransformerDataRow>(e =>
        {
            e.ToTable("TransformerData");
            e.Property(x => x.Scope).HasMaxLength(100);
            e.Property(x => x.Station).HasMaxLength(200);
            e.Property(x => x.Report).HasMaxLength(200);
            e.Property(x => x.UpdatedBy).HasMaxLength(256);
            e.Property(x => x.UpdatedAt).HasConversion<UtcTime>();
            e.HasIndex(x => new { x.Scope, x.Station }).IsUnique();
        });
        builder.Entity<FaultFindingRow>(e =>
        {
            e.ToTable("FaultFindings");
            e.Property(x => x.Scope).HasMaxLength(100);
            e.Property(x => x.Section).HasMaxLength(200);
            e.Property(x => x.FromBus).HasMaxLength(200);
            e.Property(x => x.Source).HasMaxLength(100);
            e.Property(x => x.By).HasMaxLength(256);
            e.Property(x => x.At).HasConversion<UtcTime>();
            e.HasIndex(x => new { x.Scope, x.Id });
        });
        builder.Entity<FaultRecordingRow>(e =>
        {
            e.ToTable("FaultRecordings");
            e.Property(x => x.Name).HasMaxLength(260);
            e.Property(x => x.Station).HasMaxLength(200);
            e.Property(x => x.Device).HasMaxLength(200);
            e.Property(x => x.Feeder).HasMaxLength(100);
            e.Property(x => x.Kind).HasMaxLength(50);
            e.Property(x => x.UploadedBy).HasMaxLength(256);
            e.Property(x => x.TriggerAt).HasConversion(v => DateTime.SpecifyKind(v, DateTimeKind.Unspecified), v => v);
            e.Property(x => x.UploadedAt).HasConversion<UtcTime>();
            e.HasIndex(x => x.TriggerAt);
            e.Property(x => x.Source).HasMaxLength(300);
            e.HasIndex(x => x.Source);
        });
        builder.Entity<ShedRequestRow>(e =>
        {
            e.ToTable("ShedRequests");
            e.Property(x => x.Reference).HasMaxLength(100);
            e.Property(x => x.System).HasMaxLength(Integration.MaxNameLength);
            e.Property(x => x.DecidedBy).HasMaxLength(256);
            e.Property(x => x.Note).HasMaxLength(2000);
            e.Property(x => x.CreatedAt).HasConversion<UtcTime>();
            e.Property(x => x.DecidedAt).HasConversion(v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Unspecified) : v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);
            e.Property(x => x.EndedAt).HasConversion(v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Unspecified) : v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);
            e.Property(x => x.From).HasConversion(v => DateTime.SpecifyKind(v, DateTimeKind.Unspecified), v => v);
            e.Property(x => x.Until).HasConversion(v => DateTime.SpecifyKind(v, DateTimeKind.Unspecified), v => v);
            e.HasIndex(x => new { x.System, x.Reference }).IsUnique();
            e.HasIndex(x => x.Status);
        });
        builder.Entity<KeyCustomerRow>(e =>
        {
            e.ToTable("KeyCustomers");
            e.Property(x => x.Station).HasMaxLength(60);
            e.Property(x => x.Name).HasMaxLength(SmartGrid.Import.ExcelStationAreas.MaxName);
            e.Property(x => x.Contact).HasMaxLength(SmartGrid.Import.ExcelStationAreas.MaxContact);
            e.HasIndex(x => x.Station);
        });
        builder.Entity<KeyContactRow>(e =>
        {
            e.ToTable("KeyContacts");
            e.Property(x => x.Station).HasMaxLength(60);
            e.Property(x => x.Name).HasMaxLength(SmartGrid.Import.ExcelStationAreas.MaxName);
            e.Property(x => x.By).HasMaxLength(100);
            e.Property(x => x.Note).HasMaxLength(SmartGrid.Web.Data.KeyContacts.MaxNote);
            e.HasIndex(x => x.OutageId);
        });
        builder.Entity<MeterStateRow>(e =>
        {
            e.ToTable("MeterStates");
            e.HasKey(x => x.Number);
            e.Property(x => x.Number).HasMaxLength(40);
            e.HasIndex(x => new { x.Station, x.Dark });
        });
        builder.Entity<MeterEventRow>(e =>
        {
            e.HasIndex(x => new { x.Number, x.At });
            e.HasIndex(x => x.ReceivedAt);
            e.Property(x => x.ReceivedAt).HasConversion<UtcTime>();
        });
        builder.Entity<TrainingScenarioRow>().Property(x => x.CreatedAt).HasConversion<UtcTime>();
        builder.Entity<TrainingRunRow>(e =>
        {
            e.HasIndex(x => x.Trainee);
            e.HasIndex(x => x.Status);
            e.Property(x => x.CreatedAt).HasConversion<UtcTime>();
            e.Property(x => x.StartedAt).HasConversion<UtcTime>();
            e.Property(x => x.EndedAt).HasConversion<UtcTime>();
            e.Property(x => x.ConcludedAt).HasConversion<UtcTime>();
        });
        builder.Entity<SubscriberRow>(e =>
        {
            e.HasIndex(x => x.Station);
            e.Property(x => x.MeteringPoint).HasMaxLength(40);
            e.Property(x => x.Station).HasMaxLength(60);
            e.Property(x => x.Name).HasMaxLength(CustomerNotices.MaxName);
            e.Property(x => x.Address).HasMaxLength(CustomerNotices.MaxAddress);
            e.Property(x => x.CreatedBy).HasMaxLength(100);
            e.Property(x => x.CreatedAt).HasConversion<UtcTime>();
        });
        builder.Entity<CustomerMessageRow>(e =>
        {
            e.HasIndex(x => x.Key).IsUnique();
            e.HasIndex(x => new { x.Scope, x.Status });
            e.HasIndex(x => new { x.Scope, x.CreatedAt });
            e.Property(x => x.Key).HasMaxLength(80);
            e.Property(x => x.Address).HasMaxLength(CustomerNotices.MaxAddress);
            e.Property(x => x.Text).HasMaxLength(1000);
            e.Property(x => x.Error).HasMaxLength(300);
            e.Property(x => x.SentAt).HasConversion(v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Unspecified) : v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);
        });
        builder.Entity<ConnectionRequestRow>(e =>
        {
            e.HasIndex(x => new { x.Scope, x.Status });
            e.Property(x => x.Applicant).HasMaxLength(Connections.MaxText);
            e.Property(x => x.Address).HasMaxLength(Connections.MaxText);
            e.Property(x => x.Station).HasMaxLength(60);
            e.Property(x => x.Note).HasMaxLength(Connections.MaxLong);
            e.Property(x => x.ReceivedBy).HasMaxLength(100);
            e.Property(x => x.Check).HasMaxLength(Connections.MaxLong);
            e.Property(x => x.Conditions).HasMaxLength(Connections.MaxLong);
            e.Property(x => x.DecidedBy).HasMaxLength(100);
            e.Property(x => x.CheckedAt).HasConversion(v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Unspecified) : v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);
            e.Property(x => x.DecidedAt).HasConversion(v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Unspecified) : v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);
        });
        builder.Entity<InspectionAnswerRow>(e =>
        {
            e.HasIndex(x => new { x.OrderId, x.Position }).IsUnique();
            e.HasOne<OrderRow>().WithMany().HasForeignKey(x => x.OrderId);
            e.Property(x => x.Item).HasMaxLength(200);
            e.Property(x => x.Note).HasMaxLength(WorkOrders.MaxDefectNote);
            e.Property(x => x.User).HasMaxLength(100);
        });
        builder.Entity<MeterRegisterRow>(e =>
        {
            e.HasKey(x => x.Number);
            e.Property(x => x.Number).HasMaxLength(40);
            e.HasIndex(x => x.At);
        });
        builder.Entity<StationEnergyRow>(e =>
        {
            e.HasKey(x => new { x.Station, x.Hour, x.Probe });
            e.Property(x => x.Station).HasMaxLength(60);
            e.HasIndex(x => x.Hour);
        });
        builder.Entity<VoltageWeekRow>(e =>
        {
            e.Property(x => x.Key).HasMaxLength(200);
            e.HasIndex(x => new { x.Key, x.Week }).IsUnique();
        });
        builder.Entity<VoltageDeviationRow>(e =>
        {
            e.Property(x => x.Key).HasMaxLength(200);
            e.Property(x => x.Station).HasMaxLength(100);
            e.HasIndex(x => new { x.Key, x.Week, x.Station }).IsUnique();
        });
        builder.Entity<StockItemRow>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(150);
            e.Property(x => x.Unit).HasMaxLength(20);
            e.Property(x => x.Warehouse).HasMaxLength(100);
            e.HasIndex(x => new { x.Name, x.Warehouse }).IsUnique();
        });
        builder.Entity<StockMoveRow>(e =>
        {
            e.Property(x => x.Scope).HasMaxLength(40);
            e.Property(x => x.Note).HasMaxLength(200);
            e.Property(x => x.User).HasMaxLength(100);
            e.Property(x => x.At).HasConversion<UtcTime>();
            e.HasIndex(x => new { x.Scope, x.ItemId });
            e.HasIndex(x => x.OrderId);
        });
        builder.Entity<EnergyDayRow>(e =>
        {
            e.HasKey(x => new { x.Key, x.Day, x.Feeder });
            e.Property(x => x.Key).HasMaxLength(200);
            e.Property(x => x.Feeder).HasMaxLength(60);
        });
        builder.Entity<WeatherRow>(e =>
        {
            e.HasKey(x => new { x.From, x.Probe });
            e.Property(x => x.Source).HasMaxLength(100);
        });
        builder.Entity<ModelSettingRow>(e =>
        {
            e.HasKey(x => x.Model);
            e.Property(x => x.Model).HasMaxLength(40);
            e.Property(x => x.User).HasMaxLength(100);
            e.Property(x => x.At).HasConversion<UtcTime>();
        });
        builder.Entity<ModelVersionRow>(e =>
        {
            e.HasIndex(x => new { x.Model, x.Active });
            e.Property(x => x.Model).HasMaxLength(40);
            e.Property(x => x.User).HasMaxLength(100);
            e.Property(x => x.At).HasConversion<UtcTime>();
        });
        builder.Entity<ModelAnswerRow>(e =>
        {
            e.HasIndex(x => new { x.Scope, x.Task, x.Subject });
            e.HasIndex(x => new { x.Model, x.At });
            e.Property(x => x.Scope).HasMaxLength(200);
            e.Property(x => x.Model).HasMaxLength(40);
            e.Property(x => x.Task).HasMaxLength(20);
            e.Property(x => x.Subject).HasMaxLength(60);
            e.Property(x => x.User).HasMaxLength(100);
            e.Property(x => x.DecidedBy).HasMaxLength(100);
            e.Property(x => x.Input).HasMaxLength(1000);
            e.Property(x => x.Answer).HasMaxLength(1000);
            e.Property(x => x.Correction).HasMaxLength(1000);
            e.Property(x => x.At).HasConversion<UtcTime>();
            e.Property(x => x.DecidedAt).HasConversion<UtcTime>();
        });
        builder.Entity<ProposalRow>(e =>
        {
            e.HasIndex(x => new { x.Scope, x.At });
            e.Property(x => x.Scope).HasMaxLength(200);
            e.Property(x => x.Kind).HasMaxLength(20);
            e.Property(x => x.Key).HasMaxLength(120);
            e.Property(x => x.Title).HasMaxLength(200);
            e.Property(x => x.Why).HasMaxLength(2000);
            e.Property(x => x.Facts).HasMaxLength(2000);
            e.Property(x => x.Reason).HasMaxLength(20);
            e.Property(x => x.Note).HasMaxLength(300);
            e.Property(x => x.User).HasMaxLength(100);
        });
        builder.Entity<MeterDayRow>(e =>
        {
            e.HasKey(x => new { x.Number, x.Day, x.Probe });
            e.Property(x => x.Number).HasMaxLength(40);
            e.Property(x => x.Station).HasMaxLength(60);
            e.HasIndex(x => x.Day);
        });
        builder.Entity<ContingencyRunRow>(e =>
        {
            e.HasIndex(x => new { x.Scope, x.Id });
            e.Property(x => x.Scope).HasMaxLength(200);
            e.Property(x => x.Fingerprint).HasMaxLength(100);
            e.Property(x => x.MadeBy).HasMaxLength(100);
        });
        builder.Entity<FlexibleResourceRow>(e =>
        {
            e.HasIndex(x => new { x.Scope, x.Station });
            e.Property(x => x.Station).HasMaxLength(60);
            e.Property(x => x.Name).HasMaxLength(Flexibility.MaxText);
            e.Property(x => x.Contact).HasMaxLength(Flexibility.MaxText);
            e.Property(x => x.CreatedBy).HasMaxLength(100);
            e.Property(x => x.CreatedAt).HasConversion<UtcTime>();
        });
        builder.Entity<FlexRequestRow>(e =>
        {
            e.HasIndex(x => new { x.Scope, x.Status });
            e.HasIndex(x => x.ResourceId);
            e.Property(x => x.Reason).HasMaxLength(Flexibility.MaxText);
            e.Property(x => x.CreatedBy).HasMaxLength(100);
        });
        builder.Entity<ControlLeaseRow>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.TakenAt).HasConversion<UtcTime>();
            e.Property(x => x.ExpiresAt).HasConversion<UtcTime>();
        });
    }
}
