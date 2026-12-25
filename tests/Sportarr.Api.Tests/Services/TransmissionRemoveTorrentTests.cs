using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Sportarr.Api.Models;
using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

/// <summary>
/// Sportarr#512: torrent-remove only deletes the files when the argument is spelled
/// delete-local-data. Transmission ignores a name it does not know and keeps the data.
/// </summary>
public class TransmissionRemoveTorrentTests
{
    private sealed class RpcHandler : HttpMessageHandler
    {
        public List<JsonElement> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var rpc = body.RootElement.Clone();
            Requests.Add(rpc);
            var response = rpc.GetProperty("method").GetString() == "torrent-get"
                ? """{"result":"success","arguments":{"torrents":[{"id":7,"hashString":"abc123"}]}}"""
                : """{"result":"success","arguments":{}}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response, Encoding.UTF8, "application/json")
            };
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RemoveTorrent_SendsDeleteLocalDataUnderTheRpcName(bool deleteFiles)
    {
        using var handler = new RpcHandler();
        using var http = new HttpClient(handler);
        var client = new TransmissionClient(http, NullLogger<TransmissionClient>.Instance);
        var config = new DownloadClient
        {
            Name = "Transmission",
            Type = DownloadClientType.Transmission,
            Host = "localhost",
            Port = 9091
        };

        var removed = await client.DeleteTorrentAsync(config, "abc123", deleteFiles);

        removed.Should().BeTrue();
        var remove = handler.Requests.Single(r => r.GetProperty("method").GetString() == "torrent-remove");
        remove.GetProperty("arguments").GetProperty("delete-local-data").GetBoolean().Should().Be(deleteFiles);
    }
}
