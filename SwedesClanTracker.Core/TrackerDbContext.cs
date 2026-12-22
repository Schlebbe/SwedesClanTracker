using Microsoft.EntityFrameworkCore;

namespace SwedesClanTracker.Core;

public class TrackerDbContext(DbContextOptions<TrackerDbContext> options) : DbContext(options)
{
    public DbSet<Player> Players => Set<Player>();
    public DbSet<PlayerSnapshot> PlayerSnapshots => Set<PlayerSnapshot>();
    public DbSet<PromotionCandidate> PromotionCandidates => Set<PromotionCandidate>();
    public DbSet<LifecycleEvent> LifecycleEvents => Set<LifecycleEvent>();

    // Promotion attempts use a separate unit of work while the decision still
    // owns the player lock. LifecycleEvents deliberately has no player FK.
    internal TrackerDbContext CreatePromotionJournal() => new(options);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Player>(e =>
        {
            e.HasIndex(x => x.Username).IsUnique();
            e.Property(x => x.Username).HasMaxLength(64).IsRequired();
            e.Property(x => x.CurrentRank).HasMaxLength(32).IsRequired();
            e.Property(x => x.EligibleRank).HasMaxLength(32).IsRequired();
        });
        modelBuilder.Entity<PromotionCandidate>(e =>
        {
            e.Property(x => x.Reason).HasMaxLength(2048).IsRequired();
            // Sync can stage a dismissal/delete before a web or Discord approval commits.
            // Include the original status in UPDATE/DELETE predicates without a new column.
            e.Property(x => x.Status).IsConcurrencyToken();
            e.Property(x => x.CandidateType);
            e.Property(x => x.WomRoleAtEvaluation)
                .HasMaxLength(64);
        });
    }
}
