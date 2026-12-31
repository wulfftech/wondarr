using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Wondarr.Core.Authentication;
using Wondarr.Core.Domain;
using Wondarr.Core.Messaging;
using Wondarr.Core.Persistence;
using Xunit;

namespace Wondarr.Core.Tests.Persistence;

/// <summary>The login from before there were users becomes the first Admin, with the same password.</summary>
public sealed class AccountMigrationTests : IDisposable
{
    private const string PreviousMigration = "20261228011715_AddAddedTorrents";
    private const string Password = "correct horse battery staple";

    private readonly SqliteTestDatabase _file = new();
    private readonly FakeTimeProvider _time = new();

    [Fact]
    public async Task The_stored_login_moves_into_the_table_and_still_works()
    {
        await MigrateAsync(PreviousMigration);
        await StoreAsync("auth.user", OldLogin("Admin O'Neil"));
        await StoreAsync("auth.domain", new { domain = "lab.test" });

        await MigrateAsync(null);

        await using var context = _file.CreateContext(_time);
        var accounts = Accounts(context);
        var admin = (await accounts.ListAsync(CancellationToken.None)).Should().ContainSingle().Subject;
        admin.Username.Should().Be("Admin O'Neil");
        admin.Access.Should().Be(AccessLevel.Admin);
        admin.Enabled.Should().BeTrue();
        admin.SessionStamp.Should().HaveLength(32);
        (await accounts.IsConfiguredAsync(CancellationToken.None)).Should().BeTrue();
        (await accounts.VerifyAsync("admin o'neil", Password, CancellationToken.None)).Should().NotBeNull();
        (await accounts.VerifyAsync("admin o'neil", "another password", CancellationToken.None)).Should().BeNull();
        (await context.Settings.Select(row => row.Key).ToListAsync()).Should().Equal(["auth.domain"], "only the login is moved");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("\"not a login\"")]
    [InlineData("{\"username\":\"\",\"salt\":\"\",\"iterations\":0,\"hash\":\"\"}")]
    [InlineData("{broken")]
    public async Task A_database_without_a_usable_login_gets_no_user(string? value)
    {
        await MigrateAsync(PreviousMigration);

        if (value is not null)
        {
            await using var before = _file.CreateContext(_time);
            before.Settings.Add(new Setting { Key = "auth.user", Value = value });
            await before.SaveChangesAsync();
        }

        await MigrateAsync(null);

        await using var context = _file.CreateContext(_time);
        (await context.Accounts.CountAsync()).Should().Be(0);
        (await context.Settings.CountAsync()).Should().Be(0);
        (await Accounts(context).TryCreateFirstAsync("admin", Password, CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task Going_back_down_puts_the_oldest_admin_where_the_version_before_looks()
    {
        await MigrateAsync(null);

        await using (var context = _file.CreateContext(_time))
        {
            var accounts = Accounts(context);
            await accounts.TryCreateFirstAsync("admin", Password, CancellationToken.None);
            await accounts.CreateAsync("bob", AccessLevel.Read, Password, CancellationToken.None);
        }

        await MigrateAsync(PreviousMigration);
        (await _file.ReadStringsAsync("SELECT json_extract(value, '$.username') FROM setting WHERE key = 'auth.user';")).Should().Equal("admin");
        await MigrateAsync(null);

        await using var after = _file.CreateContext(_time);
        (await Accounts(after).VerifyAsync("admin", Password, CancellationToken.None)).Should().NotBeNull();
    }

    public void Dispose() => _file.Dispose();

    private static AccountService Accounts(WondarrDbContext context) =>
        new(context, new PasswordHasher(), Substitute.For<IEventAggregator>(), TimeProvider.System);

    /// <summary>What the version before wrote, made here by its own recipe so a change to today's cannot hide a mistake.</summary>
    private static object OldLogin(string username)
    {
        var salt = RandomNumberGenerator.GetBytes(16);

        return new
        {
            Username = username,
            Salt = Convert.ToBase64String(salt),
            Iterations = 210_000,
            Hash = Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(Password, salt, 210_000, HashAlgorithmName.SHA512, 32)),
            Identifier = Guid.NewGuid(),
        };
    }

    private async Task StoreAsync(string key, object value)
    {
        await using var context = _file.CreateContext(_time);
        await new SettingsRepository(context).SetAsync(key, value, CancellationToken.None);
    }

    private async Task MigrateAsync(string? migration)
    {
        await using var context = _file.CreateContext(_time);
        await context.GetService<IMigrator>().MigrateAsync(migration);
    }
}
