using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

public sealed class TorrentFileResolverSecurityTests
{
    [Fact]
    public async Task ARedirectToAPublicHostKeepsCertificateValidation()
    {
        var factory = new RoutingFactory(request => request.RequestUri!.Host == "192.168.1.20"
            ? Redirect("https://tracker.example.com/file.torrent")
            : Torrent());

        var result = await TorrentFileResolver.ResolveAsync(
            "https://192.168.1.20/download/1", true, factory, NullLogger.Instance);

        Assert.True(result.IsSuccess);
        Assert.Equal(["TorrentResolverSkipSsl", "TorrentResolver"], factory.ClientNames);
    }

    [Fact]
    public async Task ARedirectFromHttpsToHttpIsFollowed()
    {
        var factory = new RoutingFactory(request => request.RequestUri!.Scheme == "https"
            ? Redirect("http://tracker.example.com/file.torrent")
            : Torrent());

        var result = await TorrentFileResolver.ResolveAsync(
            "https://indexer.example.com/download/1", false, factory, NullLogger.Instance);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, factory.Requests.Count);
    }

    [Fact]
    public async Task ARedirectToAnotherSchemeIsRefused()
    {
        var factory = new RoutingFactory(_ => Redirect("ftp://tracker.example.com/file.torrent"));

        var result = await TorrentFileResolver.ResolveAsync(
            "https://indexer.example.com/download/1", false, factory, NullLogger.Instance);

        Assert.False(result.IsSuccess);
        Assert.Contains("unsupported URL scheme", result.ErrorMessage);
        Assert.Single(factory.Requests);
    }

    [Fact]
    public async Task AHostNameOnThisMachineCanSkipCertificateValidation()
    {
        var factory = new RoutingFactory(_ => Torrent());

        var result = await TorrentFileResolver.ResolveAsync(
            "https://localhost/download/1", true, factory, NullLogger.Instance);

        Assert.True(result.IsSuccess);
        Assert.Equal(["TorrentResolverSkipSsl"], factory.ClientNames);
    }

    [Fact]
    public async Task ARedirectFromHttpToHttpsIsFollowed()
    {
        var factory = new RoutingFactory(request => request.RequestUri!.Scheme == "http"
            ? Redirect("https://tracker.example.com/file.torrent")
            : Torrent());

        var result = await TorrentFileResolver.ResolveAsync(
            "http://indexer.example.com/download/1", false, factory, NullLogger.Instance);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, factory.Requests.Count);
    }

    [Fact]
    public async Task AnEndlessBodyStopsAtTheCeiling()
    {
        var body = new CountingEndlessStream((byte)'d');
        var factory = new RoutingFactory(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(body)
        });

        var result = await TorrentFileResolver.ResolveAsync(
            "https://indexer.example.com/download/1", false, factory, NullLogger.Instance);

        Assert.False(result.IsSuccess);
        Assert.Contains("ceiling", result.ErrorMessage);
        Assert.True(body.BytesRead < 21L * 1024 * 1024, $"read {body.BytesRead} bytes");
    }

    [Fact]
    public async Task AnErrorBodyIsReadOnlyAsAPreview()
    {
        var body = new CountingEndlessStream((byte)'x');
        var factory = new RoutingFactory(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StreamContent(body)
        });

        var result = await TorrentFileResolver.ResolveAsync(
            "https://indexer.example.com/download/1", false, factory, NullLogger.Instance);

        Assert.False(result.IsSuccess);
        Assert.Contains("HTTP 500", result.ErrorMessage);
        Assert.True(body.BytesRead <= 64 * 1024, $"read {body.BytesRead} bytes");
    }

    private static HttpResponseMessage Redirect(string location) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(location) } };

    private static HttpResponseMessage Torrent() =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent("d4:infod4:name1:aee"u8.ToArray()) };

    private sealed class RoutingFactory(Func<HttpRequestMessage, HttpResponseMessage> responder) : IHttpClientFactory
    {
        public List<string> ClientNames { get; } = [];
        public List<Uri> Requests { get; } = [];

        public HttpClient CreateClient(string name)
        {
            ClientNames.Add(name);
            return new HttpClient(new Handler(request =>
            {
                Requests.Add(request.RequestUri!);
                return responder(request);
            }));
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class CountingEndlessStream(byte fill) : Stream
    {
        public long BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => BytesRead; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            Array.Fill(buffer, fill, offset, count);
            BytesRead += count;
            return count;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
