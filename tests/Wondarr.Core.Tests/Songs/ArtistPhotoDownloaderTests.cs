using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Wondarr.Core.Songs.ArtistImages;
using Xunit;

namespace Wondarr.Core.Tests.Songs;

/// <summary>The bounds on the one download Wondarr makes for artist pictures. No test here reaches the internet.</summary>
public sealed class ArtistPhotoDownloaderTests
{
    private const string Good = "https://cdn-images.dzcdn.net/images/artist/638e69b9caaf9f9f3f8826febea7b543/1000x1000-000000-80-0-0.jpg";

    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, 0x4A, 0x46, 0x49, 0x46, 0, 1, 1, 0];
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];
    private static readonly byte[] WebP = [.. "RIFF"u8, 0x10, 0, 0, 0, .. "WEBP"u8, 0, 0];

    [Theory]
    [InlineData("https://cdn-images.dzcdn.net/images/artist/x.jpg", true)]
    [InlineData("https://e-cdns-images.dzcdn.net/images/artist/x.jpg", true)]
    [InlineData("HTTPS://CDN.DZCDN.NET/x.jpg", true)]
    [InlineData("http://cdn-images.dzcdn.net/images/artist/x.jpg", false)]
    [InlineData("https://dzcdn.net/x.jpg", false)]
    [InlineData("https://evildzcdn.net/x.jpg", false)]
    [InlineData("https://cdn-images.dzcdn.net.evil.example/x.jpg", false)]
    [InlineData("https://evil.example/cdn.dzcdn.net/x.jpg", false)]
    [InlineData("https://user:pw@cdn-images.dzcdn.net/x.jpg", false)]
    [InlineData("https://cdn-images.dzcdn.net:8443/x.jpg", false)]
    [InlineData("https://api.deezer.com/artist/27/image", false)]
    public void Only_https_deezer_image_hosts_are_allowed(string url, bool allowed) =>
        ArtistPhotoDownloader.IsAllowed(new Uri(url)).Should().Be(allowed);

    [Fact]
    public async Task Downloads_a_jpeg_and_names_it_by_its_bytes()
    {
        var handler = new Handler(_ => Respond(Jpeg, "application/octet-stream"));

        var photo = await Downloader(handler).DownloadAsync(Good, CancellationToken.None);

        photo.Should().NotBeNull();
        photo!.Image.ContentType.Should().Be("image/jpeg");
        photo.Image.Extension.Should().Be(".jpg");
        photo.Bytes.Should().Equal(Jpeg);
    }

    [Theory]
    [InlineData("png", "image/png")]
    [InlineData("webp", "image/webp")]
    public async Task Png_and_webp_are_accepted_too(string kind, string contentType)
    {
        var handler = new Handler(_ => Respond(kind == "png" ? Png : WebP, "image/jpeg"));

        (await Downloader(handler).DownloadAsync(Good, CancellationToken.None))!.Image.ContentType.Should().Be(contentType);
    }

    [Theory]
    [InlineData("http://cdn-images.dzcdn.net/images/artist/x.jpg")]
    [InlineData("https://evil.example/x.jpg")]
    [InlineData("https://cdn-images.dzcdn.net.evil.example/x.jpg")]
    [InlineData("not a url")]
    public async Task A_refused_host_is_never_contacted(string url)
    {
        var handler = new Handler(_ => Respond(Jpeg, "image/jpeg"));

        (await Downloader(handler).DownloadAsync(url, CancellationToken.None)).Should().BeNull();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_redirect_to_another_deezer_image_host_is_followed()
    {
        var handler = new Handler(request => request.RequestUri!.Host == "cdn-images.dzcdn.net"
            ? Redirect("https://e-cdns-images.dzcdn.net/moved.jpg")
            : Respond(Jpeg, "image/jpeg"));

        (await Downloader(handler).DownloadAsync(Good, CancellationToken.None)).Should().NotBeNull();
        handler.Requests.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("https://evil.example/x.jpg")]
    [InlineData("http://cdn-images.dzcdn.net/x.jpg")]
    [InlineData("https://127.0.0.1/x.jpg")]
    public async Task A_redirect_anywhere_else_is_refused_and_never_requested(string destination)
    {
        var handler = new Handler(_ => Redirect(destination));

        (await Downloader(handler).DownloadAsync(Good, CancellationToken.None)).Should().BeNull();
        handler.Requests.Should().HaveCount(1, "the destination was refused before any request was made to it");
    }

    [Fact]
    public async Task A_redirect_loop_stops()
    {
        var handler = new Handler(_ => Redirect(Good));

        (await Downloader(handler).DownloadAsync(Good, CancellationToken.None)).Should().BeNull();
        handler.Requests.Should().HaveCount(ArtistPhotoDownloader.MaxRedirects + 1);
    }

    [Fact]
    public async Task A_body_over_the_limit_is_refused_even_when_it_does_not_say_how_long_it_is()
    {
        var oversized = new byte[ArtistPhotoDownloader.MaxBytes + 1];

        Jpeg.CopyTo(oversized, 0);

        var handler = new Handler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(oversized)) };

            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            response.Content.Headers.ContentLength = null;

            return response;
        });

        (await Downloader(handler).DownloadAsync(Good, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_body_that_announces_more_than_the_limit_is_refused()
    {
        var handler = new Handler(_ =>
        {
            var response = Respond(Jpeg, "image/jpeg");

            response.Content.Headers.ContentLength = ArtistPhotoDownloader.MaxBytes + 1;

            return response;
        });

        (await Downloader(handler).DownloadAsync(Good, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_body_of_exactly_the_limit_is_accepted()
    {
        var exact = new byte[ArtistPhotoDownloader.MaxBytes];

        Jpeg.CopyTo(exact, 0);

        var handler = new Handler(_ => Respond(exact, "image/jpeg"));

        (await Downloader(handler).DownloadAsync(Good, CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task A_body_that_is_not_an_image_is_refused_whatever_it_claims_to_be()
    {
        var handler = new Handler(_ => Respond("<html>captive portal</html>"u8.ToArray(), "image/jpeg"));

        (await Downloader(handler).DownloadAsync(Good, CancellationToken.None)).Should().BeNull();
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task A_failing_server_is_no_photo(HttpStatusCode status)
    {
        var handler = new Handler(_ => new HttpResponseMessage(status));

        (await Downloader(handler).DownloadAsync(Good, CancellationToken.None)).Should().BeNull();
    }

    private static ArtistPhotoDownloader Downloader(Handler handler) =>
        new(new Factory(handler), NullLogger<ArtistPhotoDownloader>.Instance);

    private static HttpResponseMessage Respond(byte[] body, string contentType)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

        response.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);

        return response;
    }

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);

        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);

        return response;
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);

            return Task.FromResult(respond(request));
        }
    }

    private sealed class Factory(Handler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
