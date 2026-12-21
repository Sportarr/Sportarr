using Sportarr.Api.Services;

namespace Sportarr.Api.Tests.Services;

public sealed class HlsProxyTokenStoreTests
{
    [Fact]
    public void ANewTokenResolvesWhenTheStoreIsFull()
    {
        var url = "https://cdn.example.com/" + new string('a', 7_000) + "/";
        var budget = HlsProxyTokenStore.EntrySize(url + "000") * 20;
        using var store = new HlsProxyTokenStore(budget);

        var first = store.GetOrCreateToken(url + "000");
        for (var i = 1; i < 200; i++)
        {
            var segment = url + i.ToString("000");
            var token = store.GetOrCreateToken(segment);

            Assert.True(store.TryResolve(token, out var resolved), $"token {i} was not stored");
            Assert.Equal(segment, resolved);
        }

        // Long URLs count by their length, so old entries leave the store.
        Assert.False(store.TryResolve(first, out _));
    }

    [Fact]
    public void AUrlOverTheCeilingGetsNoToken()
    {
        using var store = new HlsProxyTokenStore();

        Assert.Null(store.GetOrCreateToken("https://cdn.example.com/" + new string('a', HlsProxyTokenStore.MaxUrlLength)));
    }

    [Fact]
    public void TheSameUrlKeepsItsToken()
    {
        using var store = new HlsProxyTokenStore();

        var token = store.GetOrCreateToken("https://cdn.example.com/a.ts");

        Assert.Equal(token, store.GetOrCreateToken("https://cdn.example.com/a.ts"));
    }
}
