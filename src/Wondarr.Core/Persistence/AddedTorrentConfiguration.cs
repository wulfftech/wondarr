using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wondarr.Core.Domain;

namespace Wondarr.Core.Persistence;

/// <summary>Maps the <c>added_torrent</c> table, kept beside the other entity configurations.</summary>
internal sealed class AddedTorrentConfiguration : IEntityTypeConfiguration<AddedTorrent>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<AddedTorrent> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("added_torrent");
        builder.Property(x => x.InfoHash).IsRequired();
        builder.HasIndex(x => new { x.DownloadClientId, x.InfoHash }).IsUnique();

        // A client that is deleted takes the rows with it: what is left in it is no longer Wondarr's to remove.
        builder.HasOne<DownloadClient>()
            .WithMany()
            .HasForeignKey(x => x.DownloadClientId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
