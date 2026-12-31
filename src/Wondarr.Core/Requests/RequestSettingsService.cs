using Wondarr.Core.Domain;
using Wondarr.Core.Persistence;
using Wondarr.Core.Plex;
using Microsoft.EntityFrameworkCore;

namespace Wondarr.Core.Requests;

/// <summary>The settings of requests, one JSON row of the <c>setting</c> table.</summary>
public sealed record RequestSettings
{
    /// <summary>The songs a new requester may ask for in seven days, until the owner changes it.</summary>
    public const int DefaultWeeklySongLimit = 20;

    /// <summary>The highest weekly limit; 0 is no limit.</summary>
    public const int MaxWeeklySongLimit = 500;

    /// <summary>Whether the request page and its API answer at all.</summary>
    public bool Enabled { get; init; }

    /// <summary>Whether signed-in users of the app may request (ADR-0017). On in settings saved without it.</summary>
    public bool UsersMayRequest { get; init; } = true;

    /// <summary>The profile requested songs are wanted at, or <see langword="null"/> for the standard one.</summary>
    public long? QualityProfileId { get; init; }

    /// <summary>The library requested songs are filed in, or <see langword="null"/> for the default one.</summary>
    public long? LibraryId { get; init; }

    /// <summary>The approval a new requester starts with.</summary>
    public RequestApproval NewRequesterApproval { get; init; } = RequestApproval.Ask;

    /// <summary>The weekly limit a new requester starts with.</summary>
    public int NewRequesterWeeklySongLimit { get; init; } = DefaultWeeklySongLimit;
}

/// <summary>A settings value that cannot be saved, with the field it belongs to.</summary>
public sealed class RequestSettingsException : Exception
{
    /// <summary>Initialises a new instance of the <see cref="RequestSettingsException"/> class.</summary>
    /// <param name="field">The camelCase field name.</param>
    /// <param name="message">What to change.</param>
    public RequestSettingsException(string field, string message)
        : base(message) => Field = field;

    /// <summary>The camelCase name of the field at fault.</summary>
    public string Field { get; }
}

/// <summary>Reads and writes <see cref="RequestSettings"/>.</summary>
public interface IRequestSettingsService
{
    /// <summary>Reads the settings; the defaults, with the request page off, when none were saved.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<RequestSettings> GetAsync(CancellationToken cancellationToken);

    /// <summary>Replaces the settings.</summary>
    /// <param name="settings">The new values.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <exception cref="RequestSettingsException">A value is not usable.</exception>
    Task<RequestSettings> UpdateAsync(RequestSettings settings, CancellationToken cancellationToken);
}

/// <summary>The default <see cref="IRequestSettingsService"/>.</summary>
public sealed class RequestSettingsService : IRequestSettingsService
{
    /// <summary>The settings key.</summary>
    public const string SettingKey = "requests";

    private readonly ISettingsRepository _repository;
    private readonly WondarrDbContext _database;

    /// <summary>Initialises a new instance of the <see cref="RequestSettingsService"/> class.</summary>
    /// <param name="repository">Where the settings live.</param>
    /// <param name="database">Checks the profile and the library.</param>
    public RequestSettingsService(ISettingsRepository repository, WondarrDbContext database)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(database);

        _repository = repository;
        _database = database;
    }

    /// <inheritdoc />
    public async Task<RequestSettings> GetAsync(CancellationToken cancellationToken) =>
        await _repository.GetAsync<RequestSettings>(SettingKey, cancellationToken).ConfigureAwait(false)
            ?? new RequestSettings();

    /// <inheritdoc />
    public async Task<RequestSettings> UpdateAsync(RequestSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        CheckLimit(settings.NewRequesterWeeklySongLimit, "newRequesterWeeklySongLimit");
        CheckApproval(settings.NewRequesterApproval, "newRequesterApproval");

        if (settings.QualityProfileId is { } profileId
            && !await _database.QualityProfiles.AnyAsync(row => row.Id == profileId, cancellationToken).ConfigureAwait(false))
        {
            throw new RequestSettingsException("qualityProfileId", "That quality profile does not exist.");
        }

        if (settings.LibraryId is { } libraryId
            && !await _database.Libraries.AnyAsync(row => row.Id == libraryId, cancellationToken).ConfigureAwait(false))
        {
            throw new RequestSettingsException("libraryId", "That library does not exist.");
        }

        if (settings.Enabled)
        {
            // Without a selected server there is nothing to check a requester's access against. Read from the
            // stored row: the connection service would come along into every request that reads these settings.
            var plex = await _repository
                .GetAsync<PlexConnectionSettings>(PlexConnectionService.SettingKey, cancellationToken)
                .ConfigureAwait(false);

            if (string.IsNullOrEmpty(plex?.MachineIdentifier))
            {
                throw new RequestSettingsException("enabled", "Select a Plex server in Settings → Plex first.");
            }
        }

        await _repository.SetAsync(SettingKey, settings, cancellationToken).ConfigureAwait(false);

        return settings;
    }

    /// <summary>Refuses an approval that is only a number: the JSON reader lets any integer through as an enum.</summary>
    internal static void CheckApproval(RequestApproval approval, string field)
    {
        if (!Enum.IsDefined(approval))
        {
            throw new RequestSettingsException(field, "Choose ask or auto.");
        }
    }

    /// <summary>Refuses a weekly limit outside 0 to <see cref="RequestSettings.MaxWeeklySongLimit"/>.</summary>
    internal static void CheckLimit(int limit, string field)
    {
        if (limit is < 0 or > RequestSettings.MaxWeeklySongLimit)
        {
            throw new RequestSettingsException(field, $"Enter 0 to {RequestSettings.MaxWeeklySongLimit}.");
        }
    }
}
