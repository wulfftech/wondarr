using Wondarr.Core.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Wondarr.Core.Persistence;

/// <summary>Maps the <c>account</c> table.</summary>
internal sealed class AccountConfiguration : IEntityTypeConfiguration<Account>
{
    private const string AnyCase = "NOCASE";

    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<Account> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("account");
        builder.Property(x => x.Username).UseCollation(AnyCase);
        builder.Property(x => x.ProxyName).UseCollation(AnyCase);
        builder.Property(x => x.SessionStamp).IsRequired();

        // Stored as text so the rows stay readable and a renumbered enum cannot raise anybody.
        builder.Property(x => x.Access).HasConversion<string>();
        builder.Property(x => x.ListedAccess).HasConversion<string>();
        builder.HasIndex(x => x.Username).IsUnique().HasFilter("username IS NOT NULL");
        builder.HasIndex(x => x.DomainSid).IsUnique().HasFilter("domain_sid IS NOT NULL");
        builder.HasIndex(x => x.ProxyName).IsUnique().HasFilter("proxy_name IS NOT NULL");
    }
}
