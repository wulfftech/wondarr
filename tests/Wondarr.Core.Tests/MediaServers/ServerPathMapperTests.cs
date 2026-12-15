using Wondarr.Core.MediaServers;
using FluentAssertions;
using Xunit;

namespace Wondarr.Core.Tests.MediaServers;

public class ServerPathMapperTests
{
    [Theory]
    [InlineData("/music", "/media/music", "/music/Artist/Album", "/media/music/Artist/Album")]
    [InlineData("/music", "/media/music/", "/music/Artist/Album", "/media/music/Artist/Album")]
    [InlineData("/music/", "/media/music", "/music/Artist", "/media/music/Artist")]
    [InlineData("/music", "/media/music", "/music", "/media/music")]
    [InlineData("/music", "/media/music", "/music/", "/media/music")]
    [InlineData("/music", "D:\\Music", "/music/Artist/Album", "D:\\Music\\Artist\\Album")]
    [InlineData("/music", "D:\\Music\\", "/music/Artist", "D:\\Music\\Artist")]
    [InlineData("D:\\Music", "/media/music", "D:\\Music\\Artist\\Album", "/media/music/Artist/Album")]
    [InlineData("D:\\Music", "E:\\Library", "D:\\Music\\Artist\\Album", "E:\\Library\\Artist\\Album")]
    [InlineData("/", "/media/music", "/Artist/Album", "/media/music/Artist/Album")]
    [InlineData("/music", "D:\\", "/music/Artist", "D:\\Artist")]
    public void A_path_under_the_library_root_moves_under_the_server_root(
        string localRoot,
        string serverRoot,
        string path,
        string expected) =>
        ServerPathMapper.ToServerPath(localRoot, serverRoot, path).Should().Be(expected);

    [Theory]
    [InlineData("/music", null)]
    [InlineData("/music", "")]
    [InlineData("/music", "   ")]
    public void A_blank_server_root_means_the_same_path(string localRoot, string? serverRoot) =>
        ServerPathMapper.ToServerPath(localRoot, serverRoot, "/music/Artist/Album").Should().Be("/music/Artist/Album");

    [Theory]
    [InlineData("/music", "/media/music", "/music2/Artist")]
    [InlineData("/music", "/media/music", "/elsewhere/Artist")]
    [InlineData("/music", "/media/music", "relative/path")]
    public void A_path_outside_the_library_root_is_passed_through(string localRoot, string serverRoot, string path) =>
        ServerPathMapper.ToServerPath(localRoot, serverRoot, path).Should().Be(path);

    [Fact]
    public void A_backslash_in_a_posix_file_name_is_not_a_separator()
    {
        ServerPathMapper.ToServerPath("/music", "/media/music", "/music/AC\\DC/Back in Black")
            .Should().Be("/media/music/AC\\DC/Back in Black");
    }

    [Theory]
    [InlineData("/media/music", "/media/music", true)]
    [InlineData("/media/music", "/media/music/", true)]
    [InlineData("/media/music/", "/media/music", true)]
    [InlineData("/media/music", "/media/music/Artist/Album", true)]
    [InlineData("/media/music", "/media/music2", false)]
    [InlineData("/media/music", "/media/music2/Artist", false)]
    [InlineData("/media/music", "/media", false)]
    [InlineData("/media/music", "/media/Music", false)]
    [InlineData("/", "/media/music", true)]
    [InlineData("D:\\Music", "D:\\Music\\Artist", true)]
    [InlineData("D:\\Music", "d:\\music\\artist", true)]
    [InlineData("D:\\Music", "D:/Music/Artist", true)]
    [InlineData("D:\\Music", "D:\\Music2", false)]
    [InlineData("D:\\Music", "E:\\Music", false)]
    [InlineData("D:\\", "D:\\Music\\Artist", true)]
    [InlineData("\\\\nas\\share", "\\\\nas\\share\\Artist", true)]
    [InlineData("\\\\nas\\share", "\\\\nas\\share2", false)]
    [InlineData(null, "/media/music", false)]
    [InlineData("/media/music", null, false)]
    [InlineData("", "/media/music", false)]
    public void A_path_is_inside_a_location_by_segment_and_by_the_servers_case_rules(
        string? location,
        string? path,
        bool expected) =>
        ServerPathMapper.IsInside(location, path).Should().Be(expected);
}
