using FluentAssertions;
using Wondarr.Core.Organizer;
using Wondarr.Testing;
using Xunit;

namespace Wondarr.Core.Tests.Organizer;

public sealed class PathRulesResolvedTests : IDisposable
{
    private readonly TempRoot _temp = new();

    public void Dispose()
    {
        _temp.Dispose();
        GC.SuppressFinalize(this);
    }

    [SymlinkFact]
    public void A_root_that_is_a_link_into_another_root_overlaps_it()
    {
        Directory.CreateDirectory(_temp.Full("library/inner"));
        Directory.CreateDirectory(_temp.Full("elsewhere"));
        Directory.CreateSymbolicLink(_temp.Full("elsewhere/videos"), _temp.Full("library/inner"));

        PathRules.IsInside(_temp.Full("library"), _temp.Full("elsewhere/videos")).Should().BeFalse("the lexical check is blind to the link");
        PathRules.Overlaps(_temp.Full("library"), _temp.Full("elsewhere/videos")).Should().BeTrue();
        PathRules.Overlaps(_temp.Full("elsewhere/videos"), _temp.Full("library")).Should().BeTrue();
        PathRules.IsInsideResolved(_temp.Full("library"), _temp.Full("elsewhere/videos")).Should().BeTrue();
    }

    [SymlinkFact]
    public void A_link_pointing_elsewhere_does_not_overlap()
    {
        Directory.CreateDirectory(_temp.Full("library"));
        Directory.CreateDirectory(_temp.Full("other"));
        Directory.CreateDirectory(_temp.Full("holder"));
        Directory.CreateSymbolicLink(_temp.Full("holder/link"), _temp.Full("other"));

        PathRules.Overlaps(_temp.Full("library"), _temp.Full("holder/link")).Should().BeFalse();
    }

    [SymlinkFact]
    public void A_root_that_does_not_exist_yet_is_resolved_through_its_existing_parent()
    {
        Directory.CreateDirectory(_temp.Full("library"));
        Directory.CreateDirectory(_temp.Full("elsewhere"));
        Directory.CreateSymbolicLink(_temp.Full("elsewhere/link"), _temp.Full("library"));

        PathRules.Overlaps(_temp.Full("library"), _temp.Full("elsewhere/link/new/videos")).Should().BeTrue();
        PathRules.Resolve(_temp.Full("elsewhere/link/new/videos"))
            .Should().Be(Path.Combine(PathRules.Resolve(_temp.Full("library")), "new", "videos"));
    }

    [SymlinkFact]
    public void A_link_loop_is_left_as_written_and_never_throws()
    {
        Directory.CreateSymbolicLink(_temp.Full("a"), _temp.Full("b"));
        Directory.CreateSymbolicLink(_temp.Full("b"), _temp.Full("a"));

        var resolve = () => PathRules.Resolve(_temp.Full("a/child"));

        resolve.Should().NotThrow();
        resolve().Should().Be(_temp.Full("a/child"));
    }

    [SymlinkFact]
    public void A_relative_link_target_is_followed()
    {
        Directory.CreateDirectory(_temp.Full("library/inner"));
        Directory.CreateDirectory(_temp.Full("elsewhere"));
        Directory.CreateSymbolicLink(_temp.Full("elsewhere/rel"), Path.Combine("..", "library", "inner"));

        PathRules.Resolve(_temp.Full("elsewhere/rel/new")).Should().Be(Path.Combine(PathRules.Resolve(_temp.Full("library")), "inner", "new"));
        PathRules.Overlaps(_temp.Full("library"), _temp.Full("elsewhere/rel")).Should().BeTrue();
    }

    [SymlinkFact]
    public void A_chain_of_links_is_followed_to_the_end()
    {
        Directory.CreateDirectory(_temp.Full("library"));
        Directory.CreateDirectory(_temp.Full("hop"));
        Directory.CreateSymbolicLink(_temp.Full("hop/second"), _temp.Full("library"));
        Directory.CreateSymbolicLink(_temp.Full("hop/first"), _temp.Full("hop/second"));

        PathRules.Overlaps(_temp.Full("library"), _temp.Full("hop/first/x")).Should().BeTrue();
    }

    [Fact]
    public void A_root_resolves_without_a_dot_segment()
    {
        var root = Path.GetPathRoot(Path.GetFullPath(_temp.Root))!;

        PathRules.Resolve(root).Should().Be(root);
    }

    [Fact]
    public void Paths_without_links_compare_as_before()
    {
        Directory.CreateDirectory(_temp.Full("library"));

        PathRules.Overlaps(_temp.Full("library"), _temp.Full("library/sub")).Should().BeTrue();
        PathRules.Overlaps(_temp.Full("library"), _temp.Full("library2")).Should().BeFalse();
    }
}
