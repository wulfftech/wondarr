using Microsoft.AspNetCore.Mvc;
using Wondarr.Core.Searching;

namespace Wondarr.Api.Searching;

/// <summary>
/// The search setting on Settings &gt; Indexers: whether torrents and usenet are asked before YouTube
/// (<c>search.torrents_before_youtube</c>). The rules live in <see cref="ISearchSettingsService"/>; this
/// controller maps resources and turns a refusal into an RFC 7807 validation problem.
/// </summary>
[ApiController]
[Route("api/v1/config/search")]
public sealed class SearchSettingsController : ControllerBase
{
    private readonly ISearchSettingsService _settings;

    /// <summary>Initialises a new instance of the <see cref="SearchSettingsController"/> class.</summary>
    /// <param name="settings">Reads and writes <c>search.torrents_before_youtube</c>.</param>
    public SearchSettingsController(ISearchSettingsService settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        _settings = settings;
    }

    /// <summary>Reports whether torrents and usenet come before YouTube and whether the environment owns the setting.</summary>
    [HttpGet]
    [Produces("application/json")]
    public ActionResult<SearchSettingsResource> GetSettings() =>
        Ok(SearchSettingsResource.From(_settings.Current()));

    /// <summary>
    /// Switches the source order. The file is written and reloaded, so it takes effect without a restart.
    /// </summary>
    /// <param name="resource">The change.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>200 with the settings as they are now stored, or 400 when the environment owns the setting.</returns>
    [HttpPut]
    [Consumes("application/json")]
    [Produces("application/json")]
    public async Task<ActionResult<SearchSettingsResource>> UpdateSettings(
        [FromBody] SearchSettingsUpdateResource resource,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);

        var result = await _settings.UpdateAsync(resource.TorrentsBeforeYouTube, cancellationToken).ConfigureAwait(false);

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
