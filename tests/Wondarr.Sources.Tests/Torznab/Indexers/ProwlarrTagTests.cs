using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Wondarr.Core.Domain;
using Wondarr.Core.Logging;
using Wondarr.Core.Sources;
using Wondarr.Sources.Torznab.Indexers;
using Xunit;

namespace Wondarr.Sources.Tests.Torznab.Indexers;

/// <summary>A Prowlarr row that picks its indexers by tag (M-95): settings, validation, parsing, the filter and the search.</summary>
public sealed class ProwlarrTagTests
{
    private const string Key = "prowlarr-secret-key";
    private static readonly ReleaseQuery Query = new("Daft Punk", "Discovery", 2001);

    private const string IndexersJson = """
        [
          {"id":1,"name":"Music One","enable":true,"protocol":"torrent","tags":[1],"capabilities":{"categories":[{"id":3000,"subCategories":[]}]}},
          {"id":2,"name":"Lossless Two","enable":true,"protocol":"torrent","tags":[2],"capabilities":{"categories":[{"id":3000,"subCategories":[]}]}},
          {"id":3,"name":"Both Three","enable":true,"protocol":"torrent","tags":[1,2],"capabilities":{"categories":[{"id":3000,"subCategories":[]}]}},
          {"id":4,"name":"Untagged Four","enable":true,"protocol":"torrent","tags":[],"capabilities":{"categories":[{"id":3000,"subCategories":[]}]}},
          {"id":5,"name":"Usenet Five","enable":true,"protocol":"usenet","tags":[1],"capabilities":{"categories":[{"id":3000,"subCategories":[]}]}},
          {"id":6,"name":"Disabled Six","enable":false,"protocol":"torrent","tags":[1],"capabilities":{"categories":[{"id":3000,"subCategories":[]}]}},
          {"id":7,"name":"Video Seven","enable":true,"protocol":"torrent","tags":[1],"capabilities":{"categories":[{"id":5000,"subCategories":[]}]}},
          {"id":8,"name":"Bare Eight","enable":true,"protocol":"torrent","tags":[1]},
          {"id":9,"name":"No Tags Field Nine","enable":true,"protocol":"torrent","capabilities":{"categories":[{"id":3000,"subCategories":[]}]}}
        ]
        """;

    private const string TagsJson = """[{"id":1,"label":"music"},{"id":2,"label":"lossless"},{"id":3,"label":"unused"}]""";

    [Fact]
    public void Tags_are_read_trimmed_lowercased_without_empties_or_duplicates()
    {
        var settings = ProwlarrSettings.Read(Json("""{"url":"http://prowlarr:9696","apiKey":"k","tags":" Music, lossless ,,MUSIC, "}"""));

        settings.Tags.Should().Equal("music", "lossless");
        ProwlarrSettings.Read(Json("""{"url":"http://prowlarr:9696","apiKey":"k"}""")).Tags.Should().BeEmpty();
    }

    [Fact]
    public void The_tags_field_follows_the_indexer_ids_field()
    {
        var fields = Type().Fields.Select(field => field.Name).ToList();

        fields.IndexOf("tags").Should().Be(fields.IndexOf("indexerIds") + 1);
        Type().Fields.Single(field => field.Name == "tags").Required.Should().BeFalse();
    }

    [Fact]
    public void Indexer_ids_and_tags_together_are_refused()
    {
        Type().Validate(Json("""{"url":"http://prowlarr:9696","apiKey":"k","indexerIds":"1","tags":"music"}""")).Should().Equal("Set indexer ids or tags, not both.");
        Type().Validate(Json("""{"url":"http://prowlarr:9696","apiKey":"k","indexerIds":"1"}""")).Should().BeEmpty();
        Type().Validate(Json("""{"url":"http://prowlarr:9696","apiKey":"k","tags":"Music, hi-fi2"}""")).Should().BeEmpty();
    }

    [Theory]
    [InlineData("hi fi", "hi fi")]
    [InlineData("music, a_b", "a_b")]
    [InlineData("caf\u00e9", "caf\u00e9")]
    public void A_label_with_other_characters_than_letters_digits_and_hyphens_is_refused(string tags, string bad)
    {
        Type().Validate(Json($$"""{"url":"http://prowlarr:9696","apiKey":"k","tags":"{{tags}}"}""")).Should().Equal($"Tag \"{bad}\" is not a Prowlarr tag name.");
    }

    [Fact]
    public void The_indexer_list_reads_tags_and_a_missing_field_means_none()
    {
        var list = ProwlarrUpstreams.ParseList(IndexersJson)!;

        list.Single(info => info.Id == 3).TagIds.Should().Equal(1, 2);
        list.Single(info => info.Id == 9).TagIds.Should().BeEmpty();
        ProwlarrUpstreams.ParseList("""[{"id":1,"tags":[1,"x",null,2.5,3]}]""")![0].TagIds.Should().Equal(1, 3);
    }

    [Fact]
    public void The_tag_list_is_read_with_lowercase_labels_and_a_bad_answer_is_null()
    {
        ProwlarrUpstreams.ParseTags("""[{"id":1,"label":"Music"},{"id":2},{"label":"x"},{"id":3,"label":""},{"id":4,"label":"hi-fi"}]""")
            .Should().Equal(new ProwlarrTag(1, "music"), new ProwlarrTag(4, "hi-fi"));
        ProwlarrUpstreams.ParseTags("{}").Should().BeNull();
        ProwlarrUpstreams.ParseTags("<html>").Should().BeNull();
    }

    [Fact]
    public void The_tag_filter_keeps_any_overlap_and_drops_untagged_indexers()
    {
        var list = ProwlarrUpstreams.ParseList(IndexersJson)!;

        ProwlarrUpstreams.WithTags(list, new HashSet<int> { 1 }).Select(info => info.Id).Should().Equal(1, 3, 5, 6, 7, 8);
        ProwlarrUpstreams.WithTags(list, new HashSet<int> { 2 }).Select(info => info.Id).Should().Equal(2, 3);
        ProwlarrUpstreams.WithTags(list, new HashSet<int> { 1, 2 }).Select(info => info.Id).Should().Equal(1, 2, 3, 5, 6, 7, 8);
        ProwlarrUpstreams.WithTags(list, new HashSet<int>()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_tagged_row_asks_only_the_tagged_indexers_that_fit_its_protocol_and_categories()
    {
        var rig = new Rig();

        var releases = await rig.Client.SearchAsync(Row("music"), Query, CancellationToken.None);

        rig.Handler.Searches.Should().BeEquivalentTo([1, 3, 8], "7 has only video categories, 5 is usenet, 6 is off, 4 and 9 are untagged");
        releases.Select(release => release.ReleaseId).Should().Equal("g-1", "g-3", "g-8");
        rig.Handler.Requests.Should().OnlyContain(request => request.Key == Key);
    }

    [Fact]
    public async Task Several_tags_ask_the_indexers_that_carry_any_of_them()
    {
        var rig = new Rig();

        await rig.Client.SearchAsync(Row("lossless, Music"), Query, CancellationToken.None);

        rig.Handler.Searches.Should().BeEquivalentTo([1, 2, 3, 8]);
    }

    [Fact]
    public async Task A_usenet_row_with_a_tag_asks_the_tagged_usenet_indexers_only()
    {
        var rig = new Rig();

        await rig.Client.SearchAsync(Row("music", DownloadProtocol.Usenet), Query, CancellationToken.None);

        rig.Handler.Searches.Should().Equal(5);
    }

    [Fact]
    public async Task An_unknown_label_is_skipped_with_one_warning_per_list_read()
    {
        var rig = new Rig();

        await rig.Client.SearchAsync(Row("lossless,nope,gone"), Query, CancellationToken.None);
        await rig.Client.SearchAsync(Row("lossless,nope,gone"), Query, CancellationToken.None);

        rig.Handler.Searches.Should().BeEquivalentTo([2, 3, 2, 3]);
        rig.Logger.Lines.Should().ContainSingle(line => line.Contains("nope, gone", StringComparison.Ordinal));
        rig.Handler.TagReads.Should().Be(1);
    }

    [Fact]
    public async Task When_no_label_resolves_nothing_is_searched_and_nothing_is_broadened()
    {
        var rig = new Rig();

        var releases = await rig.Client.SearchAsync(Row("nope"), Query, CancellationToken.None);

        releases.Should().BeEmpty();
        rig.Handler.Searches.Should().BeEmpty();
        rig.Logger.Lines.Should().Contain(line => line.Contains("nothing was searched", StringComparison.Ordinal));
    }

    [Fact]
    public async Task When_nothing_tagged_fits_nothing_is_searched()
    {
        var rig = new Rig();

        var releases = await rig.Client.SearchAsync(Row("unused"), Query, CancellationToken.None);

        releases.Should().BeEmpty();
        rig.Handler.Searches.Should().BeEmpty();
        rig.Logger.Lines.Should().Contain(line => line.Contains("nothing was searched", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(Failure.ServerError)]
    [InlineData(Failure.NotJson)]
    [InlineData(Failure.NotAnArray)]
    public async Task An_unreadable_indexer_list_fails_a_tagged_row_without_the_all_at_once_request(Failure failure)
    {
        var rig = new Rig { Handler = { IndexerFailure = failure } };

        var search = async () => await rig.Client.SearchAsync(Row("music"), Query, CancellationToken.None);

        await search.Should().ThrowAsync<IndexerException>();
        rig.Handler.Searches.Should().BeEmpty();
    }

    [Theory]
    [InlineData(Failure.ServerError)]
    [InlineData(Failure.NotJson)]
    [InlineData(Failure.NotAnArray)]
    public async Task An_unreadable_tag_list_fails_a_tagged_row_without_any_search(Failure failure)
    {
        var rig = new Rig { Handler = { TagFailure = failure } };

        var search = async () => await rig.Client.SearchAsync(Row("music"), Query, CancellationToken.None);

        await search.Should().ThrowAsync<IndexerException>();
        await search.Should().ThrowAsync<IndexerException>();
        rig.Handler.Searches.Should().BeEmpty();
        rig.Handler.TagReads.Should().Be(1, "the failure is remembered like the indexer list's");
    }

    [Fact]
    public async Task The_tag_list_is_read_once_for_three_queries_and_again_after_ten_minutes()
    {
        var rig = new Rig();

        for (var query = 0; query < 3; query++)
        {
            await rig.Client.SearchAsync(Row("music"), Query, CancellationToken.None);
        }

        rig.Handler.TagReads.Should().Be(1);

        rig.Time.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        await rig.Client.SearchAsync(Row("music"), Query, CancellationToken.None);

        rig.Handler.TagReads.Should().Be(2);
    }

    [Fact]
    public async Task A_row_without_tags_never_reads_the_tag_list_and_behaves_as_before()
    {
        var rig = new Rig();

        await rig.Client.SearchAsync(Row(""), Query, CancellationToken.None);

        rig.Handler.TagReads.Should().Be(0);
        rig.Handler.Searches.Should().BeEquivalentTo([1, 2, 3, 4, 8, 9]);
    }

    [Fact]
    public async Task A_row_without_tags_still_falls_back_to_the_single_request_when_the_list_is_unreadable()
    {
        var rig = new Rig { Handler = { IndexerFailure = Failure.ServerError } };

        var releases = await rig.Client.SearchAsync(Row(""), Query, CancellationToken.None);

        rig.Handler.Searches.Should().HaveCount(1);
        releases.Should().ContainSingle().Which.ReleaseId.Should().Be("g-all");
    }

    [Fact]
    public async Task The_test_fails_naming_the_unknown_labels()
    {
        var rig = new Rig();

        var result = await rig.Type.TestAsync(Settings("music, nope, Gone"), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("Prowlarr has no tag: nope, gone");
    }

    [Fact]
    public async Task The_test_passes_when_every_label_is_known_and_reads_no_tags_without_any()
    {
        var rig = new Rig();

        (await rig.Type.TestAsync(Settings("music,LOSSLESS"), CancellationToken.None)).Success.Should().BeTrue();
        rig.Handler.TagReads.Should().Be(1);

        (await rig.Type.TestAsync(Settings(""), CancellationToken.None)).Success.Should().BeTrue();
        rig.Handler.TagReads.Should().Be(1);
    }

    [Fact]
    public async Task The_test_does_not_read_tags_when_the_status_check_fails_and_refuses_a_bad_label_first()
    {
        var rig = new Rig { Handler = { StatusFailure = Failure.ServerError } };

        var result = await rig.Type.TestAsync(Settings("music"), CancellationToken.None);

        result.Success.Should().BeFalse();
        rig.Handler.TagReads.Should().Be(0);

        var bad = await rig.Type.TestAsync(Settings("bad label"), CancellationToken.None);
        bad.Error.Should().Be("Tag \"bad label\" is not a Prowlarr tag name.");
    }

    [Fact]
    public async Task The_test_fails_when_the_tag_list_is_not_readable()
    {
        var rig = new Rig { Handler = { TagFailure = Failure.NotJson } };

        var result = await rig.Type.TestAsync(Settings("music"), CancellationToken.None);

        result.Success.Should().BeFalse();
    }

    private static ProwlarrIndexerType Type() => new(new StaticHttpClientFactory(new TagHandler()), new SecretRegistry());

    private static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);

        return document.RootElement.Clone();
    }

    private static JsonElement Settings(string tags) => Json($$"""{"url":"http://prowlarr:9696","apiKey":"{{Key}}","tags":"{{tags}}"}""");

    private static Indexer Row(string tags, DownloadProtocol protocol = DownloadProtocol.Torrent) => new()
    {
        Id = 9,
        Name = "MediaServer",
        Type = "prowlarr",
        Protocol = protocol,
        Settings = $$"""{"url":"http://prowlarr:9696","apiKey":"{{Key}}","tags":"{{tags}}","categories":"3000"}""",
    };

    public enum Failure
    {
        None,
        ServerError,
        NotJson,
        NotAnArray,
    }

    private sealed class Rig
    {
        public Rig()
        {
            Handler = new TagHandler();
            Time = new FakeTimeProvider();
            Logger = new CapturingLogger<ProwlarrSearchClient>();
            Client = new ProwlarrSearchClient(new StaticHttpClientFactory(Handler), new SecretRegistry(), new ProwlarrUpstreams(Time), Logger);
            Type = new ProwlarrIndexerType(new StaticHttpClientFactory(Handler), new SecretRegistry());
        }

        public TagHandler Handler { get; }

        public FakeTimeProvider Time { get; }

        public CapturingLogger<ProwlarrSearchClient> Logger { get; }

        public ProwlarrSearchClient Client { get; }

        public ProwlarrIndexerType Type { get; }
    }

    private sealed record Seen(Uri Uri, string? Key, int? UpstreamId);

    private sealed class TagHandler : HttpMessageHandler
    {
        private readonly ConcurrentQueue<Seen> _requests = new();
        private int _tagReads;

        public Failure IndexerFailure { get; set; }

        public Failure TagFailure { get; set; }

        public Failure StatusFailure { get; set; }

        public IReadOnlyList<Seen> Requests => [.. _requests];

        /// <summary>The indexer id of every search request, in the order they arrived; -1 for one with no single id.</summary>
        public IReadOnlyList<int> Searches => [.. _requests.Where(request => request.Uri.AbsolutePath == "/api/v1/search").Select(request => request.UpstreamId ?? -1)];

        public int TagReads => Volatile.Read(ref _tagReads);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            request.Headers.TryGetValues("X-Api-Key", out var keys);
            var ids = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Where(part => part.StartsWith("indexerIds=", StringComparison.Ordinal))
                .Select(part => int.Parse(part["indexerIds=".Length..], System.Globalization.CultureInfo.InvariantCulture))
                .ToList();
            _requests.Enqueue(new Seen(uri, keys?.SingleOrDefault(), ids.Count == 1 ? ids[0] : null));

            switch (uri.AbsolutePath)
            {
                case "/api/v1/system/status":
                    return Task.FromResult(Answer(StatusFailure, "{}"));
                case "/api/v1/indexer":
                    return Task.FromResult(Answer(IndexerFailure, IndexersJson));
                case "/api/v1/tag":
                    Interlocked.Increment(ref _tagReads);

                    return Task.FromResult(Answer(TagFailure, TagsJson));
                default:
                    var upstream = ids.Count == 1 ? ids[0].ToString(System.Globalization.CultureInfo.InvariantCulture) : "all";

                    return Task.FromResult(Answer(Failure.None, $$"""[{"guid":"g-{{upstream}}","title":"Daft Punk - Discovery","protocol":"torrent","seeders":5,"indexer":"Upstream"}]"""));
            }
        }

        private static HttpResponseMessage Answer(Failure failure, string body) => failure switch
        {
            Failure.ServerError => new HttpResponseMessage(HttpStatusCode.InternalServerError),
            Failure.NotJson => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>nope</html>", Encoding.UTF8, "text/html") },
            Failure.NotAnArray => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"message\":\"nope\"}", Encoding.UTF8, "application/json") },
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") },
        };
    }
}
