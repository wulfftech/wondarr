# ADR-0005: Source ladder Soulseek → YouTube Music → torrents/usenet behind one SourceProvider interface

**Status:** Accepted · **Date:** 2026-09-28 · **Deciders:** owner

## Context
Soulseek is the only widespread network where single files in high quality are the norm; YouTube Music's auto-generated Art Tracks almost always exist but are capped at Opus ~160 kbps; torrent/usenet releases are album-sized and expose only file names and sizes.

## Decision
Sources implement `ISourceProvider` (availability, `search(song) → candidates`, `grab`, `status`, `cancel`; the status carries the completed path and each candidate its blocklist key) and are run **by tier**, in a fixed order: Soulseek first; YouTube only when Soulseek yields nothing acceptable; torrents/usenet last (interactive search fans out to all). Candidates are normalised to one shape so the decision engine is source-agnostic. YouTube discovery uses YouTube Music search (ISRC first, `songs` filter, Art Tracks preferred) and yt-dlp for the grab; the YouTube source must be enabled by the user (ToS disclaimer) and uses only user-supplied cookies/PO-token providers.

## Consequences
- Adding a source (Bandcamp, SoundCloud, embedded Soulseek) never touches the decision engine or import pipeline.
- Per-source rate limits and error taxonomies live inside each provider.

## References
`docs/architecture/ARCHITECTURE.md` §5.3 · `docs/architecture/MATCHING_ENGINE.md` §6.4

## Amendments
- **Amended 2026-12-25:** the interface members, and the tier order is fixed. There are no source profiles.
- **Amended 2026-12-28:** the tier order has one option, `search.torrents_before_youtube`, off by default. With it on, an automatic search asks Soulseek, then torrents and usenet, then YouTube, and the source score follows the same order. Soulseek is always first. There are still no source profiles and no other order. The default stays because a torrent or usenet release is usually a whole album and gives only file names and sizes to judge by.
- **Amended 2026-12-29:** a second option, `search.best_quality_first`, off by default. With it on, an automatic search goes on to the next tier until an accepted candidate meets the profile's cutoff and does not look like another version of the song, and accepted candidates rank by quality before the score. The tier order stays. The default stays because it asks fewer sources and grabs sooner.
