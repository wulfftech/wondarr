using Microsoft.AspNetCore.Mvc;
using Wondarr.Api.Authentication;
using Wondarr.Core.Domain;
using Wondarr.Core.Searching;

namespace Wondarr.Api.Searching;

/// <summary>
/// The search settings on Settings &gt; Indexers: whether torrents and usenet are asked before YouTube
/// (<c>search.torrents_before_youtube</c>) and whether the best quality wins over the highest score
/// (<c>search.best_quality_first</c>). The rules live in <see cref="ISearchSettingsService"/>; this
/// controller maps resources and turns a refusal into an RFC 7807 validation problem.
/// </summary>
[ApiController]
[RequiresAccess(AccessLevel.Admin)]
[Route("api/v1/config/search")]
public sealed class SearchSettingsController : ControllerBase
{
    private readonly ISearchSettingsService _settings;

    /// <summary>Initialises a new instance of the <see cref="SearchSettingsController"/> class.</summary>
    /// <param name="settings">Reads and writes the settings.</param>
    public SearchSettingsController(ISearchSettingsService settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        _settings = settings;
    }

    /// <summary>Reports the search settings and which of them the environment owns.</summary>
    [HttpGet]
    [Produces("application/json")]
    public ActionResult<SearchSettingsResource> GetSettings() =>
        Ok(SearchSettingsResource.From(_settings.Current()));

    /// <summary>
    /// Changes the search settings. The file is written and reloaded, so it takes effect without a restart.
    /// </summary>
    /// <param name="resource">The change.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>200 with the settings as they are now stored, or 400 when the environment owns one being changed.</returns>
    [HttpPut]
    [Consumes("application/json")]
    [Produces("application/json")]
    public async Task<ActionResult<SearchSettingsResource>> UpdateSettings(
        [FromBody] SearchSettingsUpdateResource resource,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);

        var result = await _settings
            .UpdateAsync(resource.TorrentsBeforeYouTube, resource.BestQualityFirst, cancellationToken)
            .ConfigureAwait(false);

        if (!result.Success)
        {
            foreach (var error in result.Errors)
            {
                ModelState.AddModelError("settings", error);
            }

            return ValidationProblem(ModelState);
        }

        return Ok(SearchSettingsResource.From(_settings.Current()));
    }
}
