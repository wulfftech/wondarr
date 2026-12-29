using System.Runtime.CompilerServices;
using Wondarr.Core.MusicVideos;
using Wondarr.Core.Organizer;

namespace Wondarr.Core.Tests.Support;

/// <summary>
/// How long the tests let a disk call take. A CI machine can stall for longer than the product's five seconds,
/// and then a test whose folder is fine would fail as if its share had hung.
/// </summary>
internal static class DiskTimeouts
{
    /// <summary>For a test whose disk does hang: short, since it always waits for all of it.</summary>
    internal static void ExpectAHang() => MusicVideoDisk.UseTimeout(TimeSpan.FromSeconds(1));

    [ModuleInitializer]
    internal static void Raise() => LibraryRoots.DefaultTimeout = TimeSpan.FromMinutes(2);
}
