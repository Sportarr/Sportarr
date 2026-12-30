using FluentAssertions;
using Novell.Directory.Ldap;
using Sportarr.Api.Services.Ldap;

namespace Sportarr.Api.Tests.Ldap;

/// <summary>
/// A reference or a referral in the search answer must not fail the search
/// and is never followed. Only entries count toward the limit of two.
/// The made-up answer stands in for the directory server; a real server
/// run follows in the rig.
/// </summary>
public class LdapSearchReferralTests
{
    /// <summary>
    /// A made-up search answer. Each item is an entry or a referral, in
    /// the order the library raises them from NextAsync.
    /// </summary>
    private sealed class FakeSearchResults : ILdapSearchResults
    {
        private readonly Queue<Func<Task<LdapEntry>>> _answers = new();

        public LdapControl[] ResponseControls => null!;

        public void AddEntry(string dn) => _answers.Enqueue(() => Task.FromResult(new LdapEntry(dn)));

        public void AddReferral() => _answers.Enqueue(() => throw new LdapReferralException("Reference not followed"));

        public Task<bool> HasMoreAsync(CancellationToken ct = default) => Task.FromResult(_answers.Count > 0);

        public Task<LdapEntry> NextAsync(CancellationToken ct = default) => _answers.Dequeue()();

        public async IAsyncEnumerator<LdapEntry> GetAsyncEnumerator(CancellationToken ct = default)
        {
            while (await HasMoreAsync(ct))
            {
                yield return await NextAsync(ct);
            }
        }
    }

    [Fact]
    public async Task A_reference_before_the_entry_is_skipped()
    {
        var results = new FakeSearchResults();
        results.AddReferral();
        results.AddEntry("uid=jane,dc=example,dc=com");

        var entries = await NovellLdapDirectory.CollectEntriesAsync(results, 2, CancellationToken.None);

        entries.Should().ContainSingle().Which.Dn.Should().Be("uid=jane,dc=example,dc=com");
    }

    [Fact]
    public async Task Several_references_before_the_entries_are_skipped()
    {
        var results = new FakeSearchResults();
        results.AddReferral();
        results.AddReferral();
        results.AddEntry("uid=jane,dc=example,dc=com");

        var entries = await NovellLdapDirectory.CollectEntriesAsync(results, 2, CancellationToken.None);

        entries.Should().ContainSingle();
    }

    [Fact]
    public async Task Only_entries_count_toward_the_limit_of_two()
    {
        var results = new FakeSearchResults();
        results.AddEntry("uid=jane,dc=example,dc=com");
        results.AddReferral();
        results.AddEntry("uid=other,dc=example,dc=com");
        results.AddEntry("uid=third,dc=example,dc=com");

        var entries = await NovellLdapDirectory.CollectEntriesAsync(results, 2, CancellationToken.None);

        entries.Should().HaveCount(2);
    }

    [Fact]
    public async Task An_answer_with_only_references_is_no_entry()
    {
        var results = new FakeSearchResults();
        results.AddReferral();

        var entries = await NovellLdapDirectory.CollectEntriesAsync(results, 2, CancellationToken.None);

        entries.Should().BeEmpty();
    }
}