using Microsoft.EntityFrameworkCore;
using Stathub.Modules.Media.Application;

namespace Stathub.Modules.Media.Infrastructure.Persistence;

public sealed class MediaDbContext(DbContextOptions<MediaDbContext> options) : DbContext(options)
{
    internal DbSet<BroadcastKey> BroadcastKeys => Set<BroadcastKey>();

    internal DbSet<MediaBackground> Backgrounds => Set<MediaBackground>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var background = modelBuilder.Entity<MediaBackground>();
        background.ToTable("media_backgrounds");
        background.HasKey(b => new { b.Kind, b.OwnerId });
        background.Property(b => b.Kind).HasColumnName("kind").HasConversion<string>();
        background.Property(b => b.OwnerId).HasColumnName("owner_id");
        background.Property(b => b.Url).HasColumnName("url").IsConcurrencyToken();

        var key = modelBuilder.Entity<BroadcastKey>();
        key.ToTable("media_broadcast_keys");
        key.HasKey(k => new { k.TournamentId, k.MatchId });
        key.Property(k => k.TournamentId).HasColumnName("tournament_id");
        key.Property(k => k.MatchId).HasColumnName("match_id");
        key.Property(k => k.ProtectedKey).HasColumnName("protected_key").IsRequired();
    }
}

internal sealed class MediaBackground
{
    public BackgroundKind Kind { get; set; }
    public Guid OwnerId { get; set; }
    public required string Url { get; set; }
}

internal sealed class BroadcastKey
{
    public Guid TournamentId { get; set; }
    public Guid MatchId { get; set; }
    public required string ProtectedKey { get; set; }
}
