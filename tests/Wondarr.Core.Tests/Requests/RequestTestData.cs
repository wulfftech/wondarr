using NSubstitute;
using Wondarr.Core.Domain;
using Wondarr.Core.Jobs;
using Wondarr.Core.Persistence;
using Wondarr.Core.Requests;
using Wondarr.Core.Tests.Songs;

namespace Wondarr.Core.Tests.Requests;

/// <summary>Rows and fakes the request tests share. Every name is invented.</summary>
internal static class RequestTestData
{
    public const string Mbid = "0b6f1a52-6a0e-4c0c-9a51-3f5a5c0d1e11";
    public const string OtherMbid = "5d1f7c2e-2f0b-4f7e-8a65-0c3f8a9b2c22";

    public static async Task<Requester> AddRequesterAsync(
        WondarrDbContext database,
        string externalId = "1001",
        int limit = 20,
        RequestApproval approval = RequestApproval.Ask,
        bool enabled = true)
    {
        var requester = new Requester
        {
            ExternalId = externalId,
            Name = "User " + externalId,
            WeeklySongLimit = limit,
            Approval = approval,
            Enabled = enabled,
            SessionStamp = "stamp-" + externalId,
        };
        database.Requesters.Add(requester);
        await database.SaveChangesAsync();

        return requester;
    }

    public static async Task<Song> AddSongAsync(
        WondarrDbContext database,
        string title,
        string artist = "The Tin Meridians",
        string? mbid = null,
        long? deezerId = null,
        bool monitored = true,
        bool withFile = false)
    {
        var song = await SongSeed.AddAsync(database, title, artist);
        song.MbRecordingId = mbid;
        song.DeezerId = deezerId;
        song.Monitored = monitored;

        if (withFile)
        {
            song.File = File(title);
        }

        await database.SaveChangesAsync();

        return song;
    }

    public static SongFile File(string title) => new()
    {
        Path = $"/music/{title}.flac",
        Codec = "flac",
        Container = "flac",
        QualityId = 1,
        SourceType = "manual",
        ImportedAt = DateTime.UnixEpoch,
    };

    public static RequestTarget Target(string title, params RequestTargetSong[] songs) =>
        new(null, title, "The Tin Meridians", null, songs);

    public static RequestTargetSong Song(int number, long? held = null, bool hasFile = false) =>
        new("Song " + number, null, 5000 + number, held, hasFile);

    public static ICommandQueue Commands()
    {
        var commands = Substitute.For<ICommandQueue>();
        commands.EnqueueAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CommandTrigger>(), Arg.Any<CancellationToken>())
            .Returns(new CommandRecord());

        return commands;
    }
}
