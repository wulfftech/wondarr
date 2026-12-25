using System.Runtime.Versioning;
using Wondarr.Core.Configuration;
using Wondarr.Core.Organizer;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Wondarr.Testing;
using Xunit;
using Wondarr.Core.Tests.Support;

namespace Wondarr.Core.Tests.Organizer;

public class FilePlacerTests : IDisposable
{
    private readonly TempRoot _temp = new();
    private readonly ImportOptions _options = new();

    public FilePlacerTests()
    {
        // Everything the tests touch — library, downloads and recycle bin — lives under one root
        // that Dispose removes and checks.
        _options.RecycleBinPath = _temp.Full("recycle");
        TestLibraryRoots.Mark(Library);
    }

    public void Dispose()
    {
        _temp.Dispose();
        GC.SuppressFinalize(this);
    }

    private string Library => _temp.Full("library");

    private FilePlacer Placer(IDiskOperations? disk = null)
    {
        disk ??= new DiskOperations();
        var paths = new WondarrPaths(_temp.Full("config"));
        var monitor = new TestOptionsMonitor<ImportOptions>(_options);
        var recycleBin = new RecycleBin(disk, monitor, paths, TimeProvider.System, NullLogger<RecycleBin>.Instance);

        return new FilePlacer(disk, TestLibraryRoots.Over(disk), recycleBin, monitor, NullLogger<FilePlacer>.Instance);
    }

    private PlacementRequest Request(
        string source,
        string relative,
        TransferMode mode = TransferMode.Copy,
        string? replaces = null) =>
        new(source, Library, relative, "mp3", mode, replaces);

    [Fact]
    public async Task Move_places_the_file_and_consumes_the_source()
    {
        var source = _temp.CreateFile("downloads/track.mp3", "audio");

        var result = await Placer().PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.Move),
            CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        result.ModeUsed.Should().Be(TransferMode.Move);
        result.FinalPath.Should().Be(_temp.Full("library/Artist/Album/track.mp3"));
        File.ReadAllText(result.FinalPath!).Should().Be("audio");
        File.Exists(source).Should().BeFalse();
    }

    [Fact]
    public async Task Says_where_the_file_goes_before_it_goes_there()
    {
        _temp.CreateFile("library/Artist/Album/track.mp3", "taken");
        var source = _temp.CreateFile("downloads/track.mp3", "audio");
        string? told = null;
        var thereWhenTold = true;

        var result = await Placer().PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.Move) with
            {
                BeforeTransfer = target =>
                {
                    told = target;
                    thereWhenTold = File.Exists(target);

                    return Task.CompletedTask;
                },
            },
            CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        told.Should().Be(_temp.Full("library/Artist/Album/track (2).mp3")).And.Be(result.FinalPath);
        thereWhenTold.Should().BeFalse();
    }

    [Fact]
    public async Task Places_nothing_when_the_target_cannot_be_written_down()
    {
        var replaced = _temp.CreateFile("library/Artist/Album/track.mp3", "old");
        var source = _temp.CreateFile("downloads/track.mp3", "new");

        var result = await Placer().PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.Move, replaced) with
            {
                BeforeTransfer = _ => throw new InvalidOperationException("the database is locked"),
            },
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("the database is locked");
        result.RecycledPath.Should().BeNull("the old file was put back");
        File.ReadAllText(replaced).Should().Be("old");
        File.ReadAllText(source).Should().Be("new");
    }

    [Fact]
    public async Task Copy_places_the_file_and_keeps_the_source_intact()
    {
        var source = _temp.CreateFile("downloads/track.mp3", "audio");

        var result = await Placer().PlaceAsync(
            Request(source, "Artist/Album/track"),
            CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        result.ModeUsed.Should().Be(TransferMode.Copy);
        File.ReadAllText(result.FinalPath!).Should().Be("audio");
        File.ReadAllText(source).Should().Be("audio");
        _temp.Files().Should().NotContain(path => path.EndsWith(".partial", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HardLinkOrCopy_leaves_the_source_and_a_second_path_to_its_blocks()
    {
        var source = _temp.CreateFile("downloads/track.mp3", "audio");

        var result = await Placer().PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.HardLinkOrCopy),
            CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        result.ModeUsed.Should().Be(TransferMode.HardLinkOrCopy);
        File.ReadAllText(result.FinalPath!).Should().Be("audio");
        File.ReadAllText(source).Should().Be("audio");
    }

    // Windows cannot tell a link from a copy here, so only the copy's outcome is asserted there (above);
    // the DiskOperations test covers the link itself.
    [UnixFact]
    [UnsupportedOSPlatform("windows")]
    public async Task HardLinkOrCopy_shares_the_download_s_bytes_with_the_library_file()
    {
        var source = _temp.CreateFile("downloads/track.mp3", "audio");

        var result = await Placer().PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.HardLinkOrCopy),
            CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);

        File.WriteAllText(source, "changed");

        File.ReadAllText(result.FinalPath!).Should().Be(
            "changed",
            "a hard link into the library is the download's own bytes");
    }

    [Fact]
    public async Task Collision_numbers_the_target_instead_of_overwriting_it()
    {
        _temp.CreateFile("library/Artist/Album/track.mp3", "already here");
        var source = _temp.CreateFile("downloads/track.mp3", "new");

        var result = await Placer().PlaceAsync(
            Request(source, "Artist/Album/track"),
            CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        result.FinalPath.Should().Be(_temp.Full("library/Artist/Album/track (2).mp3"));
        File.ReadAllText(_temp.Full("library/Artist/Album/track.mp3")).Should().Be("already here");
        File.ReadAllText(result.FinalPath!).Should().Be("new");
    }

    [Fact]
    public async Task Refuses_a_relative_path_that_would_escape_the_library_root()
    {
        var source = _temp.CreateFile("downloads/track.mp3", "audio");

        var result = await Placer().PlaceAsync(
            Request(source, "../outside", TransferMode.Move),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("outside the library root");
        File.Exists(_temp.Full("outside.mp3")).Should().BeFalse();
        File.Exists(source).Should().BeTrue("a refused placement leaves the download alone");
    }

    [Fact]
    public async Task Fails_without_touching_anything_when_the_source_is_missing()
    {
        var result = await Placer().PlaceAsync(
            Request(_temp.Full("downloads/gone.mp3"), "Artist/Album/track", TransferMode.Move),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.FinalPath.Should().BeNull();
        result.Error.Should().Contain("does not exist");
        Directory.GetFileSystemEntries(Library).Should().ContainSingle().Which.Should().EndWith(LibraryRoots.MarkerFileName);
    }

    [Fact]
    public async Task Refuses_a_root_without_the_marker_and_writes_nothing()
    {
        var source = _temp.CreateFile("downloads/track.mp3", "audio");
        File.Delete(Path.Combine(Library, LibraryRoots.MarkerFileName));

        var result = await Placer().PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.Move),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.FinalPath.Should().BeNull();
        result.Error.Should().Contain("has no .wondarr-library file").And.Contain("looks like an unmounted share");
        Directory.GetFileSystemEntries(Library).Should().BeEmpty("not even the album folder is made");
        File.Exists(source).Should().BeTrue("a refused placement leaves the download alone");
    }

    [Fact]
    public async Task A_root_that_vanishes_after_the_check_is_root_unavailable_and_no_child_recreates_it()
    {
        var source = _temp.CreateFile("downloads/track.mp3", "audio");
        Directory.Delete(Library, recursive: true);

        // The check says ready (the share was there a moment ago); the folder walk finds it gone.
        var roots = Substitute.For<ILibraryRoots>();
        roots.Check(Arg.Any<string>()).Returns(LibraryRootStatus.Ready, LibraryRootStatus.Missing);
        roots.Describe(Arg.Any<Wondarr.Core.Domain.Library>(), Arg.Any<LibraryRootStatus>()).Returns("the root is gone");
        var disk = new DiskOperations();
        var monitor = new TestOptionsMonitor<ImportOptions>(_options);
        var bin = new RecycleBin(disk, monitor, new WondarrPaths(_temp.Full("config")), TimeProvider.System, NullLogger<RecycleBin>.Instance);

        var result = await new FilePlacer(disk, roots, bin, monitor, NullLogger<FilePlacer>.Instance)
            .PlaceAsync(Request(source, "Artist/Album/track", TransferMode.Move), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.RootUnavailable.Should().BeTrue();
        Directory.Exists(Library).Should().BeFalse("Directory.CreateDirectory(child) would have recreated the root");
        File.Exists(source).Should().BeTrue();
    }

    [Fact]
    public async Task The_root_refusal_is_flagged_as_root_unavailable()
    {
        var source = _temp.CreateFile("downloads/track.mp3", "audio");
        File.Delete(Path.Combine(Library, LibraryRoots.MarkerFileName));

        var result = await Placer().PlaceAsync(Request(source, "Artist/Album/track", TransferMode.Move), CancellationToken.None);

        result.RootUnavailable.Should().BeTrue();
    }

    [Fact]
    public async Task Never_creates_the_library_root_itself_when_it_does_not_exist()
    {
        var source = _temp.CreateFile("downloads/track.mp3", "audio");
        Directory.Delete(Library, recursive: true);

        var result = await Placer().PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.Move),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("does not exist");
        Directory.Exists(Library).Should().BeFalse("the root is never created by a placement");
        File.Exists(source).Should().BeTrue();
    }

    [Fact]
    public async Task Upgrade_recycles_the_replaced_file_under_its_library_layout()
    {
        var replaced = _temp.CreateFile("library/Artist/Album/track.mp3", "old");
        var source = _temp.CreateFile("downloads/track.mp3", "new");

        var result = await Placer().PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.Move, replaced),
            CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        result.RecycledPath.Should().Be(_temp.Full("recycle/Artist/Album/track.mp3"));
        File.ReadAllText(result.RecycledPath!).Should().Be("old");
        File.ReadAllText(result.FinalPath!).Should().Be("new");
    }

    [Fact]
    public async Task Upgrade_recycles_beside_a_file_already_in_the_bin()
    {
        _temp.CreateFile("recycle/Artist/Album/track.mp3", "first");
        var replaced = _temp.CreateFile("library/Artist/Album/track.mp3", "old");
        var source = _temp.CreateFile("downloads/track.mp3", "new");

        var result = await Placer().PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.Move, replaced),
            CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        result.RecycledPath.Should().Be(_temp.Full("recycle/Artist/Album/track (1).mp3"));
        File.ReadAllText(_temp.Full("recycle/Artist/Album/track.mp3")).Should().Be("first");
        File.ReadAllText(result.RecycledPath!).Should().Be("old");
    }

    [UnixFact]
    [UnsupportedOSPlatform("windows")]
    public async Task Applies_the_configured_modes_to_the_file_and_the_folders_it_created()
    {
        _options.SetPermissions = true;
        _options.FileMode = "0644";
        _options.FolderMode = "0755";

        var source = _temp.CreateFile("downloads/track.mp3", "audio");

        var result = await Placer().PlaceAsync(
            Request(source, "Artist/Album/track"),
            CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        File.GetUnixFileMode(result.FinalPath!).Should().Be(ImportOptions.ParseMode("0644"));
        File.GetUnixFileMode(_temp.Full("library/Artist")).Should().Be(ImportOptions.ParseMode("0755"));
        File.GetUnixFileMode(_temp.Full("library/Artist/Album")).Should().Be(ImportOptions.ParseMode("0755"));
    }

    [UnixFact]
    [UnsupportedOSPlatform("windows")]
    public async Task Leaves_the_permissions_of_a_pre_existing_folder_alone()
    {
        var album = _temp.Full("library/Artist/Album");
        Directory.CreateDirectory(album);
        File.SetUnixFileMode(album, ImportOptions.ParseMode("0700"));

        _options.SetPermissions = true;
        _options.FileMode = "0664";
        _options.FolderMode = "0775";

        var source = _temp.CreateFile("downloads/track.mp3", "audio");

        var result = await Placer().PlaceAsync(
            Request(source, "Artist/Album/track"),
            CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        File.GetUnixFileMode(album).Should().Be(ImportOptions.ParseMode("0700"));
    }

    [UnixFact]
    [UnsupportedOSPlatform("windows")]
    public async Task Leaves_a_hard_link_s_mode_alone_and_still_sets_the_folders()
    {
        var source = _temp.CreateFile("downloads/track.mp3", "audio");
        File.SetUnixFileMode(source, ImportOptions.ParseMode("0600"));

        _options.SetPermissions = true;
        _options.FileMode = "0644";
        _options.FolderMode = "0755";

        var result = await Placer().PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.HardLinkOrCopy),
            CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);

        // A hard link is the download's own inode: a mode set on it would be set on the download too,
        // so the placer leaves the file alone and only takes charge of the folders it made.
        var linked = new DiskOperations().AreSameFile(source, result.FinalPath!);

        File.GetUnixFileMode(source).Should().Be(
            ImportOptions.ParseMode("0600"),
            linked ? "the library path is the download's own file" : "the download was never the target");

        File.GetUnixFileMode(_temp.Full("library/Artist")).Should().Be(ImportOptions.ParseMode("0755"));
    }

    [Fact]
    public async Task Fails_without_touching_anything_when_the_file_to_replace_is_the_source()
    {
        // The file to replace is the download itself: recycling it would lose what is being placed.
        var source = _temp.CreateFile("library/Downloads/track.mp3", "audio");

        var result = await Placer().PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.Move, source),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.RecycledPath.Should().BeNull();
        result.Error.Should().Contain("not a file to replace");
        File.ReadAllText(source).Should().Be("audio");
        File.Exists(_temp.Full("library/Artist/Album/track.mp3")).Should().BeFalse();
    }

    [Fact]
    public async Task Fails_without_touching_anything_when_the_file_to_replace_is_outside_the_library()
    {
        var outside = _temp.CreateFile("downloads/old.mp3", "old");
        var source = _temp.CreateFile("downloads/track.mp3", "audio");

        var result = await Placer().PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.Move, outside),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.RecycledPath.Should().BeNull();
        File.ReadAllText(outside).Should().Be("old");
        File.ReadAllText(source).Should().Be("audio");
    }

    [Fact]
    public async Task Says_that_nothing_landed_before_the_replaced_file_goes_back_to_the_same_path()
    {
        var replaced = _temp.CreateFile("library/Artist/Album/track.mp3", "old");
        var source = _temp.CreateFile("downloads/track.mp3", "new");
        var disk = new FaultyDisk
        {
            FailMoveTarget = path => PathRules.AreEqual(path, replaced),
            FailCopyTarget = path => PathRules.AreEqual(path, replaced),
        };
        var told = new List<(string? Target, bool OldFileThere)>();

        var result = await Placer(disk).PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.Move, replaced) with
            {
                BeforeTransfer = target =>
                {
                    told.Add((target, File.Exists(replaced)));

                    return Task.CompletedTask;
                },
            },
            CancellationToken.None);

        result.Success.Should().BeFalse();
        told.Should().Equal((replaced, false), (null, false));
        File.ReadAllText(replaced).Should().Be("old");
    }

    [Fact]
    public async Task Puts_the_replaced_file_back_when_the_transfer_fails_after_the_recycle()
    {
        var replaced = _temp.CreateFile("library/Artist/Album/track.mp3", "old");
        var source = _temp.CreateFile("downloads/track.mp3", "new");
        var target = _temp.Full("library/Artist/Album/track.mp3");

        var disk = new FaultyDisk
        {
            FailMoveTarget = path => PathRules.AreEqual(path, target),
            FailCopyTarget = path => PathRules.AreEqual(path, target),
        };

        var result = await Placer(disk).PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.Move, replaced),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.RecycledPath.Should().BeNull("the replaced file went back where it came from");
        File.ReadAllText(replaced).Should().Be("old", "a failed placement changes nothing");
        File.ReadAllText(source).Should().Be("new");
        _temp.Files().Should().NotContain(
            path => PathRules.IsInside(RecycleRoot, path)
                && !string.Equals(Path.GetFileName(path), RecycleBin.MarkerFileName, StringComparison.Ordinal),
            "nothing but the bin's own marker is left in the bin after a rollback");
    }

    [Fact]
    public async Task Reports_the_target_when_the_file_landed_but_the_download_could_not_be_removed()
    {
        var source = _temp.CreateFile("downloads/track.mp3", "audio");
        var target = _temp.Full("library/Artist/Album/track.mp3");

        // The move fails as a cross-device move does, the copy succeeds, deleting the source does not.
        var disk = new FaultyDisk
        {
            FailMoveTarget = path => PathRules.AreEqual(path, target),
            FailDelete = path => PathRules.AreEqual(path, source),
        };

        var result = await Placer(disk).PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.Move),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.FinalPath.Should().Be(target, "the caller has to know the library already holds it");
        File.ReadAllText(target).Should().Be("audio");
        File.ReadAllText(source).Should().Be("audio");
    }

    [Fact]
    public async Task Reports_the_target_when_the_move_copied_it_and_then_failed_to_unlink_the_download()
    {
        var source = _temp.CreateFile("downloads/track.mp3", "audio");
        var target = _temp.Full("library/Artist/Album/track.mp3");

        var disk = new FaultyDisk { MoveCopiesThenFails = path => PathRules.AreEqual(path, target) };

        var result = await Placer(disk).PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.Move),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.FinalPath.Should().Be(target, "the caller has to know the library already holds it");
        File.ReadAllText(target).Should().Be("audio");
        File.ReadAllText(source).Should().Be("audio");
    }

    [Fact]
    public async Task Does_not_roll_the_recycled_file_back_over_a_new_file_the_move_left_at_the_target()
    {
        var replaced = _temp.CreateFile("library/Artist/Album/track.mp3", "old");
        var source = _temp.CreateFile("downloads/track.mp3", "new audio");
        var target = _temp.Full("library/Artist/Album/track.mp3");

        var disk = new FaultyDisk { MoveCopiesThenFails = path => PathRules.AreEqual(path, target) };

        var result = await Placer(disk).PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.Move, replaced),
            CancellationToken.None);

        result.FinalPath.Should().Be(target);
        result.RecycledPath.Should().Be(_temp.Full("recycle/Artist/Album/track.mp3"));
        File.ReadAllText(target).Should().Be("new audio");
        File.ReadAllText(result.RecycledPath!).Should().Be("old");
    }

    [Fact]
    public async Task Removes_a_half_written_target_a_failed_move_left_behind()
    {
        var source = _temp.CreateFile("downloads/track.mp3", "audio");
        var target = _temp.Full("library/Artist/Album/track.mp3");

        var disk = new FaultyDisk
        {
            MoveCopiesThenFails = path => PathRules.AreEqual(path, target),
            LeftoverBytes = 2,
        };

        var result = await Placer(disk).PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.Move),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.FinalPath.Should().BeNull("a half file is not a placement");
        File.Exists(target).Should().BeFalse("no unrecorded file stays in the library");
        File.ReadAllText(source).Should().Be("audio", "the download is kept for a later attempt");
    }

    [Fact]
    public async Task Reports_the_target_when_the_move_copied_it_and_then_was_denied_unlinking_the_download()
    {
        var source = _temp.CreateFile("downloads/track.mp3", "audio");
        var target = _temp.Full("library/Artist/Album/track.mp3");

        var disk = new FaultyDisk
        {
            MoveCopiesThenFails = path => PathRules.AreEqual(path, target),
            MoveFailsWithAccessDenied = true,
        };

        var result = await Placer(disk).PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.Move),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.FinalPath.Should().Be(target);
        File.ReadAllText(target).Should().Be("audio");
    }

    [Fact]
    public async Task Reports_the_target_when_the_move_linked_it_and_then_failed_to_unlink_the_download()
    {
        var source = _temp.CreateFile("downloads/track.mp3", "audio");
        var target = _temp.Full("library/Artist/Album/track.mp3");

        var disk = new FaultyDisk
        {
            MoveCopiesThenFails = path => PathRules.AreEqual(path, target),
            MoveLeavesHardLink = true,
        };

        var result = await Placer(disk).PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.Move),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.FinalPath.Should().Be(target, "the link is in the library and has to be recorded");
        File.ReadAllText(target).Should().Be("audio");
    }

    [Fact]
    public async Task Leaves_a_file_another_placement_put_at_the_target_alone_when_the_move_finds_the_name_taken()
    {
        var source = _temp.CreateFile("downloads/track.mp3", "audio");
        var target = _temp.Full("library/Artist/Album/track.mp3");

        // Another song's placement lands a different-sized file at the chosen name after the
        // collision check and before the move.
        var disk = new FaultyDisk { OtherFileAppears = (target, "someone else's file, longer than the download") };

        var result = await Placer(disk).PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.Move),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.FinalPath.Should().BeNull();
        File.ReadAllText(target).Should().Be("someone else's file, longer than the download");
        File.ReadAllText(source).Should().Be("audio");
    }

    [Fact]
    public async Task Placing_a_file_the_library_already_holds_does_nothing()
    {
        var source = _temp.CreateFile("library/Artist/Album/track.mp3", "audio");

        var result = await Placer().PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.Copy),
            CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        result.FinalPath.Should().Be(source);
        File.ReadAllText(source).Should().Be("audio");
        _temp.Files().Where(file => !file.EndsWith(LibraryRoots.MarkerFileName, StringComparison.Ordinal)).Should().HaveCount(1, "nothing was copied, numbered or recycled");
    }

    [Fact]
    public async Task Refuses_a_target_that_is_the_library_root_itself()
    {
        var source = _temp.CreateFile("downloads/track.mp3", "audio");

        var result = await Placer().PlaceAsync(
            new PlacementRequest(source, Library, string.Empty, string.Empty, TransferMode.Move, null),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("outside the library root");
        File.ReadAllText(source).Should().Be("audio");
    }

    [Fact]
    public async Task Refuses_a_relative_path_that_would_land_in_a_sibling_of_the_library()
    {
        Directory.CreateDirectory(_temp.Full("library2"));
        var source = _temp.CreateFile("downloads/track.mp3", "audio");

        var result = await Placer().PlaceAsync(
            Request(source, "../library2/track", TransferMode.Move),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        File.Exists(_temp.Full("library2/track.mp3")).Should().BeFalse();
        File.ReadAllText(source).Should().Be("audio");
    }

    [Fact]
    public async Task Fails_without_touching_anything_when_the_recycle_bin_cannot_be_used()
    {
        // A bin inside the library would have Wondarr recycle a file into the tree it is being moved
        // within, and clean the library later: the placer reports it instead of moving anything.
        _options.RecycleBinPath = _temp.Full("library/recycle");

        var replaced = _temp.CreateFile("library/Artist/Album/track.mp3", "old");
        var source = _temp.CreateFile("downloads/track.mp3", "new");

        var result = await Placer().PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.Move, replaced),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.FinalPath.Should().BeNull();
        result.RecycledPath.Should().BeNull();
        result.Error.Should().Contain("outside the library");
        File.ReadAllText(replaced).Should().Be("old");
        File.ReadAllText(source).Should().Be("new");
        Directory.Exists(_temp.Full("library/recycle")).Should().BeFalse();
    }

    [Fact]
    public async Task A_refused_time_stamp_after_the_recycle_does_not_fail_the_placement()
    {
        // The library files belong to another uid, so the move into the bin works and the stamp does
        // not. The upgrade must still go through, with the old file reported in the bin.
        var replaced = _temp.CreateFile("library/Artist/Album/track.mp3", "old");
        var source = _temp.CreateFile("downloads/track.mp3", "new");

        var result = await Placer(new FaultyDisk { FailStamp = true }).PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.Move, replaced),
            CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        result.RecycledPath.Should().Be(_temp.Full("recycle/Artist/Album/track.mp3"));
        File.ReadAllText(result.RecycledPath!).Should().Be("old");
        File.ReadAllText(result.FinalPath!).Should().Be("new");
    }

    [Fact]
    public async Task A_recycle_that_throws_after_the_move_is_not_reported_as_untouched()
    {
        var replaced = _temp.CreateFile("library/Artist/Album/track.mp3", "old");
        var source = _temp.CreateFile("downloads/track.mp3", "new");

        // A bin that moves the file and then fails: the old file has left its path.
        var bin = Substitute.For<IRecycleBin>();
        bin.RecycleAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<string>>(_ =>
            {
                Directory.CreateDirectory(RecycleRoot);
                File.Move(replaced, Path.Combine(RecycleRoot, "track.mp3"));

                throw new IOException("Simulated a failure after the move.");
            });

        var placer = new FilePlacer(
            new DiskOperations(),
            TestLibraryRoots.Real,
            bin,
            new TestOptionsMonitor<ImportOptions>(_options),
            NullLogger<FilePlacer>.Instance);

        var result = await placer.PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.Move, replaced),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("no longer at that path").And.NotContain("untouched");
        File.ReadAllText(source).Should().Be("new", "the source stays for a later attempt");
    }

    [Fact]
    public async Task The_recycle_bin_reports_where_the_file_is_when_a_step_after_the_move_fails()
    {
        var replaced = _temp.CreateFile("library/Artist/Album/track.mp3", "old");
        var bin = new RecycleBin(
            new FaultyDisk { StampFailure = new InvalidOperationException("unforeseen") },
            new TestOptionsMonitor<ImportOptions>(_options),
            new WondarrPaths(_temp.Full("config")),
            TimeProvider.System,
            NullLogger<RecycleBin>.Instance);

        var act = async () => await bin.RecycleAsync(replaced, Library, CancellationToken.None);

        var exception = await act.Should().ThrowAsync<RecycleMovedException>();
        exception.Which.RecycledPath.Should().Be(_temp.Full("recycle/Artist/Album/track.mp3"));
        File.ReadAllText(exception.Which.RecycledPath).Should().Be("old");
    }

    [Fact]
    public async Task Puts_the_file_back_when_the_bin_reports_a_failure_after_the_move()
    {
        var replaced = _temp.CreateFile("library/Artist/Album/track.mp3", "old");
        var source = _temp.CreateFile("downloads/track.mp3", "new");
        var inBin = _temp.Full("recycle/track.mp3");

        var bin = MovingThenFailingBin(replaced, inBin);

        var result = await new FilePlacer(
                new DiskOperations(),
                TestLibraryRoots.Real,
                bin,
                new TestOptionsMonitor<ImportOptions>(_options),
                NullLogger<FilePlacer>.Instance)
            .PlaceAsync(Request(source, "Artist/Album/track", TransferMode.Move, replaced), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.RecycledPath.Should().BeNull("the old file is back where it was");
        File.ReadAllText(replaced).Should().Be("old");
        File.Exists(inBin).Should().BeFalse();
    }

    [Fact]
    public async Task Reports_the_recycled_path_when_the_file_cannot_be_put_back()
    {
        var replaced = _temp.CreateFile("library/Artist/Album/track.mp3", "old");
        var source = _temp.CreateFile("downloads/track.mp3", "new");
        var inBin = _temp.Full("recycle/track.mp3");

        var bin = MovingThenFailingBin(replaced, inBin);
        var disk = new FaultyDisk { FailMoveTarget = target => string.Equals(target, replaced, StringComparison.Ordinal) };

        var result = await new FilePlacer(
                disk,
                TestLibraryRoots.Over(disk),
                bin,
                new TestOptionsMonitor<ImportOptions>(_options),
                NullLogger<FilePlacer>.Instance)
            .PlaceAsync(Request(source, "Artist/Album/track", TransferMode.Move, replaced), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.RecycledPath.Should().Be(inBin, "callers record where the old file is");
        File.ReadAllText(inBin).Should().Be("old");
    }

    private static IRecycleBin MovingThenFailingBin(string replaced, string inBin)
    {
        var bin = Substitute.For<IRecycleBin>();
        bin.RecycleAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<string>>(_ =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(inBin)!);
                File.Move(replaced, inBin);

                throw new RecycleMovedException(inBin, new InvalidOperationException("unforeseen"));
            });

        return bin;
    }

    [Fact]
    public async Task Keeps_the_replaced_file_in_the_bin_when_the_new_file_landed_but_the_download_stayed()
    {
        var replaced = _temp.CreateFile("library/Artist/Album/track.mp3", "old");
        var source = _temp.CreateFile("downloads/track.mp3", "new");

        // A cross-device move: the copy lands, the download cannot be removed. The new file is in the
        // library, so the old one must not be put back beside it as an untracked copy.
        var disk = new FaultyDisk
        {
            FailMoveTarget = target => target.StartsWith(Library, StringComparison.Ordinal),
            FailDelete = path => string.Equals(path, source, StringComparison.Ordinal),
        };

        var result = await Placer(disk).PlaceAsync(
            Request(source, "Artist/Album/track", TransferMode.Move, replaced),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.FinalPath.Should().Be(replaced);
        File.ReadAllText(result.FinalPath!).Should().Be("new");
        result.RecycledPath.Should().Be(_temp.Full("recycle/Artist/Album/track.mp3"));
        File.ReadAllText(result.RecycledPath!).Should().Be("old");
    }

    private string RecycleRoot => _temp.Full("recycle");

    /// <summary>
    /// A disk that can be told to fail one call, so the placer's fallbacks and its rollback are
    /// reachable from a test. Everything else is the real file system.
    /// </summary>
    internal sealed class FaultyDisk : IDiskOperations
    {
        private readonly DiskOperations _inner = new();
        private bool _moveFailed;

        /// <summary>Fails the first move whose target this matches, as a cross-device move would.</summary>
        public Func<string, bool>? FailMoveTarget { get; init; }

        /// <summary>Fails every copy whose target this matches.</summary>
        public Func<string, bool>? FailCopyTarget { get; init; }

        /// <summary>Fails every delete whose path this matches.</summary>
        public Func<string, bool>? FailDelete { get; init; }

        /// <summary>Fails every attempt to set a file's time, as a file owned by another uid does.</summary>
        public bool FailStamp { get; init; }

        /// <summary>Refuses to set the time of the files this matches, as a file owned by another uid does.</summary>
        public Func<string, bool>? FailStampPath { get; init; }

        /// <summary>
        /// A move to a target this matches copies the file there and then throws, as .NET's
        /// cross-device move does when it cannot unlink the source.
        /// </summary>
        public Func<string, bool>? MoveCopiesThenFails { get; init; }

        /// <summary>Makes <see cref="MoveCopiesThenFails"/> throw an access error instead of an IO error.</summary>
        public bool MoveFailsWithAccessDenied { get; init; }

        /// <summary>
        /// A file that lands at this path once the placer has created its folder (so after the
        /// collision check and before the move), as another song's placement would put it there.
        /// The move then throws an IO error, as a move onto an existing name does.
        /// </summary>
        public (string Path, string Contents)? OtherFileAppears { get; init; }

        /// <summary>Makes <see cref="MoveCopiesThenFails"/> leave a hard link to the source, as a same-device move does.</summary>
        public bool MoveLeavesHardLink { get; init; }

        /// <summary>Fails every move whose source this matches.</summary>
        public Func<string, bool>? FailMoveSource { get; init; }

        /// <summary>How many bytes of the source the failed move leaves at the target; null for all.</summary>
        public int? LeftoverBytes { get; init; }

        /// <summary>Throws this from every attempt to set a file's time.</summary>
        public Exception? StampFailure { get; init; }

        public bool FileExists(string path) => _inner.FileExists(path);

        public bool DirectoryExists(string path) => _inner.DirectoryExists(path);

        public void CreateDirectory(string path)
        {
            _inner.CreateDirectory(path);

            if (OtherFileAppears is { } other && PathRules.AreEqual(Path.GetDirectoryName(other.Path)!, path))
            {
                File.WriteAllText(other.Path, other.Contents);
            }
        }

        public void CreateEmptyFile(string path) => _inner.CreateEmptyFile(path);

        public void WriteNewFile(string path, byte[] bytes) => _inner.WriteNewFile(path, bytes);

        public bool HasAnyEntry(string directory) => _inner.HasAnyEntry(directory);

        public long GetFileSize(string path) => _inner.GetFileSize(path);

        public void MoveFile(string source, string target)
        {
            if (MoveCopiesThenFails?.Invoke(target) == true)
            {
                if (MoveLeavesHardLink)
                {
                    _inner.TryCreateHardLink(source, target).Should().BeTrue("the test needs a real hard link");
                }
                else
                {
                    var bytes = File.ReadAllBytes(source);
                    File.WriteAllBytes(target, LeftoverBytes is { } count ? bytes[..count] : bytes);
                }

                throw MoveFailsWithAccessDenied
                    ? new UnauthorizedAccessException($"Simulated a move to '{target}' that could not unlink the source.")
                    : new IOException($"Simulated a move to '{target}' that could not unlink the source.");
            }

            if (OtherFileAppears is not null && PathRules.AreEqual(target, OtherFileAppears.Value.Path))
            {
                throw new IOException($"Simulated a move to '{target}' that found the name taken.");
            }

            if (FailMoveSource?.Invoke(source) == true)
            {
                throw new IOException($"Simulated a failed move of '{source}'.");
            }

            if (!_moveFailed && FailMoveTarget?.Invoke(target) == true)
            {
                // Once only: the rollback that follows a failure is a move to the same folder.
                _moveFailed = true;

                throw new IOException($"Simulated a failed move to '{target}'.");
            }

            _inner.MoveFile(source, target);
        }

        public void CopyFile(string source, string target)
        {
            if (FailCopyTarget?.Invoke(target) == true)
            {
                throw new IOException($"Simulated a failed copy to '{target}'.");
            }

            _inner.CopyFile(source, target);
        }

        public void WriteAllBytes(string path, byte[] bytes) => _inner.WriteAllBytes(path, bytes);

        public bool TryCreateHardLink(string source, string target) => _inner.TryCreateHardLink(source, target);

        public void DeleteFile(string path)
        {
            if (FailDelete?.Invoke(path) == true)
            {
                throw new IOException($"Simulated a failed delete of '{path}'.");
            }

            _inner.DeleteFile(path);
        }

        public void SetUnixFileMode(string path, UnixFileMode mode) => _inner.SetUnixFileMode(path, mode);

        public bool AreSameFile(string first, string second) => _inner.AreSameFile(first, second);

        public IEnumerable<string> EnumerateFiles(string directory) => _inner.EnumerateFiles(directory);

        public DateTime GetLastWriteTimeUtc(string path) => _inner.GetLastWriteTimeUtc(path);

        public void SetLastWriteTimeUtc(string path, DateTime utc)
        {
            if (StampFailure is not null)
            {
                throw StampFailure;
            }

            if (FailStampPath?.Invoke(path) == true)
            {
                throw new UnauthorizedAccessException($"Simulated a refused time stamp on '{path}'.");
            }

            if (FailStamp)
            {
                throw new UnauthorizedAccessException($"Simulated a refused time stamp on '{path}'.");
            }

            _inner.SetLastWriteTimeUtc(path, utc);
        }

        public void DeleteEmptyDirectory(string path) => _inner.DeleteEmptyDirectory(path);
    }
}
