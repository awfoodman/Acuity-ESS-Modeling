using Microsoft.EntityFrameworkCore;
using Acuity.EssModeling.Data.Entities;

namespace Acuity.EssModeling.Data;

public class EssModelingDbContext : DbContext
{
    public EssModelingDbContext(DbContextOptions<EssModelingDbContext> options) : base(options) { }

    public DbSet<Project> Projects => Set<Project>();
    public DbSet<MicrogridConfig> MicrogridConfigs => Set<MicrogridConfig>();
    public DbSet<UtilityRate> UtilityRates => Set<UtilityRate>();
    public DbSet<RatePeriod> RatePeriods => Set<RatePeriod>();
    public DbSet<IntervalDataset> IntervalDatasets => Set<IntervalDataset>();
    public DbSet<IntervalDataPoint> IntervalDataPoints => Set<IntervalDataPoint>();
    public DbSet<ModelVersion> ModelVersions => Set<ModelVersion>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Project
        modelBuilder.Entity<Project>(e =>
        {
            e.HasKey(p => p.Id);
            e.Property(p => p.Name).IsRequired().HasMaxLength(200);
            e.HasOne(p => p.MicrogridConfig)
                .WithOne(c => c.Project)
                .HasForeignKey<MicrogridConfig>(c => c.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(p => p.UtilityRate)
                .WithOne(r => r.Project)
                .HasForeignKey<UtilityRate>(r => r.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // MicrogridConfig
        modelBuilder.Entity<MicrogridConfig>(e =>
        {
            e.HasKey(c => c.Id);
        });

        // UtilityRate
        modelBuilder.Entity<UtilityRate>(e =>
        {
            e.HasKey(r => r.Id);
            e.Property(r => r.Name).HasMaxLength(200);
        });

        // RatePeriod
        modelBuilder.Entity<RatePeriod>(e =>
        {
            e.HasKey(p => p.Id);
            e.HasOne(p => p.UtilityRate)
                .WithMany(r => r.Periods)
                .HasForeignKey(p => p.UtilityRateId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // IntervalDataset
        modelBuilder.Entity<IntervalDataset>(e =>
        {
            e.HasKey(d => d.Id);
            e.HasOne(d => d.Project)
                .WithMany(p => p.Datasets)
                .HasForeignKey(d => d.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // IntervalDataPoint — bulk data, optimized
        modelBuilder.Entity<IntervalDataPoint>(e =>
        {
            e.HasKey(p => p.Id);
            e.HasIndex(p => new { p.DatasetId, p.Timestamp });
            e.HasOne<IntervalDataset>()
                .WithMany(d => d.DataPoints)
                .HasForeignKey(p => p.DatasetId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ModelVersion
        modelBuilder.Entity<ModelVersion>(e =>
        {
            e.HasKey(v => v.Id);
            e.HasIndex(v => new { v.ProjectId, v.VersionNumber }).IsUnique();
            e.HasOne(v => v.Project)
                .WithMany(p => p.ModelVersions)
                .HasForeignKey(v => v.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
