using Microsoft.EntityFrameworkCore;
using ConsoleApp1_vdp_sheetbuilder.Data.Entities;

namespace ConsoleApp1_vdp_sheetbuilder.Data;

public class SheetBuilderDbContext : DbContext
{
    public SheetBuilderDbContext(DbContextOptions<SheetBuilderDbContext> options)
        : base(options)
    {
    }

    public DbSet<JobHistoryEntity> JobHistory { get; set; }
    public DbSet<CleanupHistoryEntity> CleanupHistory { get; set; }
    public DbSet<DailyStatsEntity> DailyStats { get; set; }
    public DbSet<JobVerificationEntity> JobVerification { get; set; }
    public DbSet<FixedBarcodeConfirmationEntity> FixedBarcodeConfirmation { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // JobHistory indexes
        modelBuilder.Entity<JobHistoryEntity>()
            .HasIndex(j => j.JobId)
            .IsUnique();

        modelBuilder.Entity<JobHistoryEntity>()
            .HasIndex(j => j.StartTime);

        modelBuilder.Entity<JobHistoryEntity>()
            .HasIndex(j => j.Status);

        modelBuilder.Entity<JobHistoryEntity>()
            .HasIndex(j => new { j.StartTime, j.Status });

        // DailyStats indexes
        modelBuilder.Entity<DailyStatsEntity>()
            .HasIndex(d => d.Date)
            .IsUnique();

        // JobVerification indexes (keep in sync with the raw DDL in DatabaseInitializer)
        modelBuilder.Entity<JobVerificationEntity>()
            .HasIndex(v => v.JobId)
            .IsUnique();

        modelBuilder.Entity<JobVerificationEntity>()
            .HasIndex(v => v.OutputFileName);

        // FixedBarcodeConfirmation (keep in sync with the raw DDL in DatabaseInitializer)
        modelBuilder.Entity<FixedBarcodeConfirmationEntity>()
            .Property(c => c.Scope)
            .UseCollation("NOCASE");

        modelBuilder.Entity<FixedBarcodeConfirmationEntity>()
            .HasIndex(c => new { c.Scope, c.Symbology, c.Value })
            .IsUnique()
            .HasDatabaseName("IX_FixedBarcodeConfirmation_Scope_Symbology_Value");

        // CleanupHistory indexes
        modelBuilder.Entity<CleanupHistoryEntity>()
            .HasIndex(c => c.CleanupTime);
    }
}
