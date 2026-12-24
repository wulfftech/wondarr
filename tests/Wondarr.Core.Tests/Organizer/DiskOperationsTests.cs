using Wondarr.Core.Organizer;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Wondarr.Testing;
using Xunit;

namespace Wondarr.Core.Tests.Organizer;

public class DiskOperationsTests : IDisposable
{
    private readonly TempRoot _temp = new();
    private readonly DiskOperations _disk = new();

    public void Dispose()
    {
        _temp.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void MoveFile_puts_the_file_at_the_target_and_drops_the_source()
    {
        var source = _temp.CreateFile("source.mp3", "one");
        var target = _temp.Full("placed.mp3");

        _disk.MoveFile(source, target);

        _disk.FileExists(target).Should().BeTrue();
        _disk.FileExists(source).Should().BeFalse();
        File.ReadAllText(target).Should().Be("one");
    }

    /// <summary>
    /// A process killed during the copy must not leave a truncated file under the real name, so the name
    /// has to appear by a rename. Needs two file systems: /dev/shm is one of its own on Linux.
    /// </summary>
    [Fact]
    public async Task MoveFile_between_file_systems_shows_the_final_name_only_when_it_is_complete()
    {
        const string shared = "/dev/shm";

        if (!OperatingSystem.IsLinux() || !Directory.Exists(shared))
        {
            return;
        }

        var elsewhere = Directory.CreateDirectory(Path.Combine(shared, "wondarr-tests-" + Guid.NewGuid().ToString("N")));

        try
        {
            var source = Path.Combine(elsewhere.FullName, "source.mp3");
            await File.WriteAllTextAsync(source, "one");
            var target = _temp.Full("placed.mp3");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            var arrival = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var watcher = new FileSystemWatcher(Path.GetDirectoryName(target)!);
            watcher.Created += (_, change) =>
            {
                if (change.FullPath == target)
                {
                    arrival.TrySetResult("written in place");
                }
            };
            watcher.Renamed += (_, change) =>
            {
                if (change.FullPath == target)
                {
                    arrival.TrySetResult(Path.GetExtension(change.OldFullPath));
                }
            };
            watcher.EnableRaisingEvents = true;

            _disk.MoveFile(source, target);

            (await arrival.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(".partial");
            (await File.ReadAllTextAsync(target)).Should().Be("one");
            File.Exists(source).Should().BeFalse();
        }
        finally
        {
            elsewhere.Delete(recursive: true);
        }
    }

    [Fact]
    public void MoveFile_never_overwrites_an_existing_target()
    {
        var source = _temp.CreateFile("source.mp3", "source");
        var target = _temp.CreateFile("placed.mp3", "existing");

        var move = () => _disk.MoveFile(source, target);

        move.Should().Throw<IOException>();
        File.ReadAllText(target).Should().Be("existing");
        File.ReadAllText(source).Should().Be("source");
    }

    [Fact]
    public void CopyFile_leaves_the_source_and_no_partial_behind()
    {
        var source = _temp.CreateFile("source.mp3", "one");
        var target = _temp.Full("placed.mp3");

        _disk.CopyFile(source, target);

        File.ReadAllText(source).Should().Be("one");
        File.ReadAllText(target).Should().Be("one");
        _temp.Files().Should().NotContain(path => path.EndsWith(".partial", StringComparison.Ordinal));
    }

    [Fact]
    public void TryCreateHardLink_gives_a_second_path_to_the_same_bytes()
    {
        var source = _temp.CreateFile("source.mp3", "one");
        var link = _temp.Full("link.mp3");

        if (!_disk.TryCreateHardLink(source, link))
        {
            // The file system said no (another volume, a share, a platform without the call): the
            // placer falls back to copying, which the FilePlacer tests cover.
            _disk.FileExists(link).Should().BeFalse();
            return;
        }

        _disk.FileExists(link).Should().BeTrue();

        File.WriteAllText(source, "two");

        File.ReadAllText(link).Should().Be("two", "a hard link is the same file, not a copy of it");
    }

    [Fact]
    public void AreSameFile_tells_a_copy_from_the_file_itself()
    {
        var source = _temp.CreateFile("source.mp3", "one");
        var copy = _temp.CreateFile("copy.mp3", "one");

        _disk.AreSameFile(source, source).Should().BeTrue();
        _disk.AreSameFile(source, copy).Should().BeFalse("equal content is not the same file");
    }

    // Elsewhere only the full path decides, as the interface documents: two hard links at two paths
    // read as two files there, which at worst costs a collision suffix.
    [LinuxFact]
    public void AreSameFile_reports_a_hard_link_as_one_file()
    {
        var source = _temp.CreateFile("source.mp3", "one");
        var link = _temp.Full("link.mp3");

        if (_disk.TryCreateHardLink(source, link))
        {
            _disk.AreSameFile(source, link).Should().BeTrue();
        }
    }

    [Fact]
    public void DeleteEmptyDirectory_removes_only_the_empty_ones()
    {
        _temp.CreateFile("full/track.mp3");
        Directory.CreateDirectory(_temp.Full("empty/nested"));

        _disk.DeleteEmptyDirectory(_temp.Full("empty/nested"));
        _disk.DeleteEmptyDirectory(_temp.Full("empty"));
        _disk.DeleteEmptyDirectory(_temp.Full("full"));

        _disk.DirectoryExists(_temp.Full("empty")).Should().BeFalse();
        _disk.DirectoryExists(_temp.Full("full")).Should().BeTrue();
    }

    [Fact]
    public void Reads_the_size_and_the_write_time_of_a_file()
    {
        var file = _temp.CreateFile("track.mp3", "12345");

        _disk.GetFileSize(file).Should().Be(5);

        var stamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        _disk.SetLastWriteTimeUtc(file, stamp);

        _disk.GetLastWriteTimeUtc(file).Should().BeCloseTo(stamp, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void Enumerates_every_file_under_a_directory()
    {
        _temp.CreateFile("album/track.mp3");
        _temp.CreateFile("album/disc/track.mp3");
        _temp.CreateFile("other.mp3");

        _disk.EnumerateFiles(_temp.Root)
            .Select(Path.GetFileName)
            .Should().BeEquivalentTo("track.mp3", "track.mp3", "other.mp3");
    }

    [Fact]
    public void CopyFile_can_write_a_name_as_long_as_a_file_system_allows()
    {
        var source = _temp.CreateFile("source.mp3", "audio");
        var target = _temp.Full(new string('音', 83) + ".mp3");

        _disk.CopyFile(source, target);

        File.ReadAllText(target).Should().Be("audio", "the name is 253 of the 255 bytes the naming template allows");
    }

    [Fact]
    public void CopyFile_leaves_no_partial_when_the_source_cannot_be_read()
    {
        var missing = _temp.Full("gone.mp3");
        var target = _temp.Full("placed.mp3");

        var copy = () => _disk.CopyFile(missing, target);

        copy.Should().Throw<IOException>();
        _temp.Files().Should().NotContain(
            path => path.EndsWith(".partial", StringComparison.Ordinal),
            "a copy that failed must not leave a half-written file behind");
    }

    [Fact]
    public void CopyFile_leaves_no_partial_and_the_target_alone_when_the_target_is_taken()
    {
        var source = _temp.CreateFile("source.mp3", "source");
        var target = _temp.CreateFile("placed.mp3", "existing");

        var copy = () => _disk.CopyFile(source, target);

        copy.Should().Throw<IOException>();
        File.ReadAllText(target).Should().Be("existing");
        File.ReadAllText(source).Should().Be("source");
        _temp.Files().Should().NotContain(
            path => path.EndsWith(".partial", StringComparison.Ordinal));
    }

    [Fact]
    public void PathRules_only_accept_paths_under_the_root()
    {
        PathRules.IsInside("/data/music", "/data/music").Should().BeTrue("the root is inside itself");
        PathRules.IsInside("/data/music", "/data/music/track.mp3").Should().BeTrue();
        PathRules.IsInside("/data/music/", "/data/music/track.mp3").Should().BeTrue("a trailing separator is the same place");
        PathRules.IsInside("/data/music", "/data/music/").Should().BeTrue();
        PathRules.IsInside("/data/music", "/data/music2").Should().BeFalse("a sibling sharing a prefix is not inside");
        PathRules.IsInside("/data/music", "/data").Should().BeFalse();

        PathRules.IsStrictlyInside("/data/music", "/data/music").Should().BeFalse("the root itself is not strictly inside");
        PathRules.IsStrictlyInside("/data/music/", "/data/music").Should().BeFalse();
        PathRules.IsStrictlyInside("/data/music", "/data/music2").Should().BeFalse();
        PathRules.IsStrictlyInside("/data/music", "/data/music/track.mp3").Should().BeTrue();
    }
}

/// <summary>
/// A unique temporary directory for one test, deleted when the test ends. The assertion in
/// <see cref="Dispose"/> is the point: no test in this folder may leave anything behind, inside or
/// outside its root.
/// </summary>
internal sealed class TempRoot : IDisposable
{
    public TempRoot()
    {
        Root = Path.Combine(Path.GetTempPath(), "wondarr-import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    /// <summary>The absolute path of something inside the root.</summary>
    public string Full(string relative) => Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>Creates a file inside the root, with its directories.</summary>
    public string CreateFile(string relative, string contents = "content")
    {
        var path = Full(relative);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);

        return path;
    }

    /// <summary>Every file under the root, recursively.</summary>
    public IReadOnlyList<string> Files() =>
        Directory.Exists(Root)
            ? Directory.GetFiles(Root, "*", SearchOption.AllDirectories)
            : [];

    public void Dispose()
    {
        if (Directory.Exists(Root))
        {
            Directory.Delete(Root, recursive: true);
        }

        Directory.Exists(Root).Should().BeFalse("a test must not leave its temporary files behind");

        GC.SuppressFinalize(this);
    }
}

/// <summary>The options monitor the tests hand to a service: one value, no reloading.</summary>
internal sealed class TestOptionsMonitor<T> : IOptionsMonitor<T>
{
    public TestOptionsMonitor(T value) => CurrentValue = value;

    public T CurrentValue { get; }

    public T Get(string? name) => CurrentValue;

    public IDisposable? OnChange(Action<T, string?> listener) => null;
}
