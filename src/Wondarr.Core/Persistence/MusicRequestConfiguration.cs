using Wondarr.Core.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Wondarr.Core.Persistence;

/// <summary>Maps the <c>requester</c>, <c>music_request</c> and <c>music_request_item</c> tables.</summary>
internal sealed class MusicRequestConfiguration :
    IEntityTypeConfiguration<Requester>,
    IEntityTypeConfiguration<MusicRequest>,
    IEntityTypeConfiguration<MusicRequestItem>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<Requester> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("requester");
        builder.Property(x => x.Provider).IsRequired();
        builder.Property(x => x.ExternalId).IsRequired();
        builder.Property(x => x.Name).IsRequired();
        builder.Property(x => x.SessionStamp).IsRequired();
        builder.Property(x => x.Approval).HasConversion<string>();
        builder.HasIndex(x => new { x.Provider, x.ExternalId }).IsUnique();
    }

    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MusicRequest> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("music_request");
        builder.Property(x => x.Kind).HasConversion<string>();
        builder.Property(x => x.State).HasConversion<string>();
        builder.Property(x => x.Source).IsRequired();
        builder.Property(x => x.SourceId).IsRequired();
        builder.Property(x => x.Title).IsRequired();
        builder.HasIndex(x => x.State);
        builder.HasIndex(x => new { x.RequesterId, x.CreatedAt });
        builder.HasOne(x => x.Requester)
            .WithMany(x => x.Requests)
            .HasForeignKey(x => x.RequesterId)
            .OnDelete(DeleteBehavior.Cascade);
    }

    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MusicRequestItem> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("music_request_item");
        builder.Property(x => x.Title).IsRequired();
        builder.HasOne(x => x.Request)
            .WithMany(x => x.Items)
            .HasForeignKey(x => x.RequestId)
            .OnDelete(DeleteBehavior.Cascade);

        // Deleting a song leaves the request, which then shows as removed.
        builder.HasOne(x => x.Song)
            .WithMany()
            .HasForeignKey(x => x.SongId)
            .OnDelete(DeleteBehavior.SetNull);
    }
}
