using Microsoft.EntityFrameworkCore;

namespace Stathub.Modules.Media.Infrastructure.Persistence;

public sealed class MediaDbContext(DbContextOptions<MediaDbContext> options) : DbContext(options)
{
    internal DbSet<BroadcastKey> BroadcastKeys => Set<BroadcastKey>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var key = modelBuilder.Entity<BroadcastKey>();
        key.ToTable("media_broadcast_keys");
        key.HasKey(k => new { k.TournamentId, k.MatchId });
        key.Property(k => k.TournamentId).HasColumnName("tournament_id");
        key.Property(k => k.MatchId).HasColumnName("match_id");
        key.Property(k => k.ProtectedKey).HasColumnName("protected_key").IsRequired();
    }
}

internal sealed class BroadcastKey
{
    public Guid TournamentId { get; set; }
    public Guid MatchId { get; set; }
    public required string ProtectedKey { get; set; }
}
