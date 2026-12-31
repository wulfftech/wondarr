using System.Text.Json;
using Wondarr.Core.Albums;
using Wondarr.Core.Domain;
using Wondarr.Core.ImportLists;
using Wondarr.Core.Media;
using Wondarr.Core.MusicVideos;
using Wondarr.Core.Profiles;
using Wondarr.Core.Requests;
using Wondarr.Core.Searching;
using Wondarr.Core.Songs;

namespace Wondarr.Api.Commands;

/// <summary>
/// The level a command takes (ADR-0017). The ones that work on named songs are for
/// Manage, because the Library and Song pages start them. Everything else needs Admin: what runs over a whole
/// library, what looks after the app, and what is only offered under Settings or System. A new command is one of
/// those until it is added here.
/// </summary>
public static class CommandAccess
{
    private static readonly HashSet<string> ForManage = new(StringComparer.OrdinalIgnoreCase)
    {
        AddAlbumCommandHandler.CommandName,
        AddRequestCommandHandler.CommandName,
        BulkAddSongsCommandHandler.CommandName,
        ConvertFilesCommandHandler.CommandName,
        MoveSongsCommandHandler.CommandName,
        MusicVideoDownloadCommandHandler.CommandName,
        MusicVideoScanCommandHandler.CommandName,
        MusicVideoSearchCommandHandler.CommandName,
        RefileSongCommandHandler.CommandName,
        SongSearchCommandHandler.CommandName,
    };

    /// <summary>
    /// The lowest level that may start the command with this body. Converting a whole library is offered under
    /// Settings only, and has the same name as converting a few songs.
    /// </summary>
    /// <param name="name">The command's name.</param>
    /// <param name="body">The body, an object.</param>
    public static AccessLevel ToStart(string name, JsonElement body) =>
        string.Equals(name, ConvertFilesCommandHandler.CommandName, StringComparison.OrdinalIgnoreCase) &&
        body.EnumerateObject().Any(field =>
            field.Name.Equals("libraryId", StringComparison.OrdinalIgnoreCase) && field.Value.ValueKind != JsonValueKind.Null)
            ? AccessLevel.Admin
            : LevelOf(name);

    /// <summary>The lowest level that may see and cancel the command, and start it by its name alone.</summary>
    /// <param name="name">The command's name.</param>
    public static AccessLevel LevelOf(string name) => ForManage.Contains(name) ? AccessLevel.Manage : AccessLevel.Admin;
}
