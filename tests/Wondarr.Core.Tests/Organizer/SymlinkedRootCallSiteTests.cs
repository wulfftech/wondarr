using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Wondarr.Core.Configuration;
using Wondarr.Core.Domain;
using Wondarr.Core.HealthCheck;
using Wondarr.Core.Organizer;
using Wondarr.Core.Profiles;
using Wondarr.Core.References;
using Wondarr.Core.Tests.Persistence;
using Wondarr.Testing;
using Xunit;

namespace Wondarr.Core.Tests.Organizer;

/// <summary>M-85: the places that keep roots apart see through a symbolic link.</summary>
public sealed class SymlinkedRootCallSiteTests : IDisposable
{
    private readonly TempRoot _temp = new();
    private readonly SqliteTestDatabase _database = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 10, 12, 0, 0, TimeSpan.Zero));
    private readonly ImportOptions _options = new();

    public void Dispose()
    {
        _database.Dispose();
        _temp.Dispose();
        GC.SuppressFinalize(this);
    }

    private WondarrPaths Paths => new(_temp.Full("config"));

    private TestOptionsMonitor<ImportOptions> Monitor => new(_options);

    [SymlinkFact]
    public async Task A_library_root_that_links_into_another_library_is_refused()
    {
        await _database.MigrateAsync(_time);
        Directory.CreateDirectory(_temp.Full("music/inner"));
        Directory.CreateDirectory(_temp.Full("elsewhere"));
        Directory.CreateSymbolicLink(_temp.Full("elsewhere/link"), _temp.Full("music"));

        await using (var seed = _database.CreateContext(_time))
        {
            seed.Libraries.Add(new Library { Name = "Existing", RootPath = _temp.Full("music"), Layout = LibraryLayout.Flat, NamingTemplate = "{Track Title}" });
            await seed.SaveChangesAsync();
        }

        await using var context = _database.CreateContext(_time);
        var act = async () => await new LibraryService(context, Monitor, Paths).CreateAsync(
            new Library { Name = "Second", RootPath = _temp.Full("elsewhere/link/new"), Layout = LibraryLayout.Flat },
            CancellationToken.None);

        var exception = await act.Should().ThrowAsync<ProfileValidationException>();
        exception.Which.Errors.Should().Contain(error => error.Property == "rootPath" && error.Message.Contains("overlaps the library", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_library_root_that_only_shares_a_name_prefix_is_not_an_overlap()
    {
        await _database.MigrateAsync(_time);
        Directory.CreateDirectory(_temp.Full("music"));
        Directory.CreateDirectory(_temp.Full("music2"));

        await using (var seed = _database.CreateContext(_time))
        {
            seed.Libraries.Add(new Library { Name = "Existing", RootPath = _temp.Full("music"), Layout = LibraryLayout.Flat, NamingTemplate = "{Track Title}" });
            await seed.SaveChangesAsync();
        }

        await using var context = _database.CreateContext(_time);
        var act = async () => await new LibraryService(context, Monitor, Paths).CreateAsync(
            new Library { Name = "Second", RootPath = _temp.Full("music2"), Layout = LibraryLayout.Flat },
            CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    [SymlinkFact]
    public async Task A_reference_root_that_links_into_a_managed_library_is_refused()
    {
        await _database.MigrateAsync(_time);
        Directory.CreateDirectory(_temp.Full("music/inner"));
        Directory.CreateDirectory(_temp.Full("elsewhere"));
        Directory.CreateSymbolicLink(_temp.Full("elsewhere/link"), _temp.Full("music/inner"));

        await using (var seed = _database.CreateContext(_time))
        {
            seed.Libraries.Add(new Library { Name = "Managed", RootPath = _temp.Full("music"), Layout = LibraryLayout.Flat, NamingTemplate = "{Track Title}" });
            await seed.SaveChangesAsync();
        }

        await using var context = _database.CreateContext(_time);
        var input = new ReferenceLibraryInput("Mine", _temp.Full("elsewhere/link"), ReferenceLibraryMode.Reference, null, true);
        var add = async () => await new ReferenceLibraryService(context, Monitor, Paths).AddAsync(input, CancellationToken.None);

        (await add.Should().ThrowAsync<ReferenceLibraryValidationException>())
            .Which.Detail.Should().Contain("inside the managed library");
    }

    [SymlinkFact]
    public async Task A_recycle_bin_that_links_into_a_library_is_refused_and_reported()
    {
        await _database.MigrateAsync(_time);
        Directory.CreateDirectory(_temp.Full("music"));
        Directory.CreateDirectory(_temp.Full("elsewhere"));
        Directory.CreateSymbolicLink(_temp.Full("elsewhere/bin"), _temp.Full("music"));
        _options.RecycleBinPath = _temp.Full("elsewhere/bin");

        await using var context = _database.CreateContext(_time);
        context.Libraries.Add(new Library { Name = "Managed", RootPath = _temp.Full("music"), Layout = LibraryLayout.Flat, NamingTemplate = "{Track Title}" });
        await context.SaveChangesAsync();

        var bin = new RecycleBin(
            new DiskOperations(),
            Monitor,
            Paths,
            _time,
            NullLogger<RecycleBin>.Instance,
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());

        bin.Refusal(_temp.Full("music")).Should().Be("The recycle bin must be outside the library");

        var report = await new RecycleBinHealthCheck(context, Monitor, Paths).CheckAsync(CancellationToken.None);
        report.Type.Should().Be(HealthCheckResult.Error);
    }
}
