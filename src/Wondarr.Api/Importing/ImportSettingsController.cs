using Microsoft.AspNetCore.Mvc;
using Wondarr.Api.Authentication;
using Wondarr.Core.Domain;
using Wondarr.Core.Importing;

namespace Wondarr.Api.Importing;

/// <summary>
/// The import settings on Settings &gt; Download clients: whether an import cleans up what the download
/// left behind (<c>import.clean_leftover_folders</c>) and whether finished torrents are removed
/// (<c>import.remove_finished_torrents</c>). The rules live in <see cref="IImportSettingsService"/>;
/// this controller maps resources and turns a refusal into an RFC 7807 validation problem.
/// </summary>
[ApiController]
[RequiresAccess(AccessLevel.Admin)]
[Route("api/v1/config/import")]
public sealed class ImportSettingsController : ControllerBase
{
    private readonly IImportSettingsService _settings;

    /// <summary>Initialises a new instance of the <see cref="ImportSettingsController"/> class.</summary>
    /// <param name="settings">Reads and writes the settings.</param>
    public ImportSettingsController(IImportSettingsService settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        _settings = settings;
    }

    /// <summary>Reports the import settings and whether the environment owns them.</summary>
    [HttpGet]
    [Produces("application/json")]
    public ActionResult<ImportSettingsResource> GetSettings() =>
        Ok(ImportSettingsResource.From(_settings.Current()));

    /// <summary>
    /// Changes the import settings. The file is written and reloaded, so it takes effect without a
    /// restart.
    /// </summary>
    /// <param name="resource">The change.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>200 with the settings as they are now stored, or 400 when the environment owns one of them.</returns>
    [HttpPut]
    [Consumes("application/json")]
    [Produces("application/json")]
    public async Task<ActionResult<ImportSettingsResource>> UpdateSettings(
        [FromBody] ImportSettingsUpdateResource resource,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);

        var result = await _settings
            .UpdateAsync(new ImportSettingsUpdate(resource.CleanLeftoverFolders, resource.RemoveFinishedTorrents), cancellationToken)
            .ConfigureAwait(false);

        if (!result.Success)
        {
            foreach (var error in result.Errors)
            {
                ModelState.AddModelError("settings", error);
            }

            return ValidationProblem(ModelState);
        }

        return Ok(ImportSettingsResource.From(_settings.Current()));
    }
}
