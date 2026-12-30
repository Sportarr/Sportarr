using FluentAssertions;
using Sportarr.Api.Services.Ldap;

namespace Sportarr.Api.Tests.Ldap;

/// <summary>
/// A save reads a passed test as the proof of the values. The store keeps
/// it for ten minutes, holds 100 at most, and gives nothing to a guess.
/// </summary>
public class LdapTestStoreTests
{
    private static readonly LdapSettings Settings = new("ldap.test", 636, LdapSettings.Ldaps, "", "",
        "dc=example,dc=com", "(uid={username})", "entryUUID", "enabled");

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    [Fact]
    public void A_test_is_found_for_ten_minutes_and_not_after()
    {
        var time = new ManualTime();
        var store = new LdapTestStore(time);
        var id = store.Add(Settings, "id-jane", "jane");

        store.PassedTest(id).Should().NotBeNull();

        time.Advance(LdapTestStore.Lifetime);
        store.PassedTest(id).Should().NotBeNull("the tenth minute still counts");

        time.Advance(TimeSpan.FromSeconds(1));
        store.PassedTest(id).Should().BeNull();
    }

    [Fact]
    public void An_unknown_id_and_null_give_null()
    {
        var store = new LdapTestStore();
        store.Add(Settings, "id-jane", "jane");

        store.PassedTest("made-up-test-id").Should().BeNull();
        store.PassedTest(null).Should().BeNull();
        store.PassedTest("").Should().BeNull();
    }

    [Fact]
    public void The_101st_test_pushes_the_oldest_out()
    {
        var store = new LdapTestStore();
        var ids = Enumerable.Range(0, 101).Select(i => store.Add(Settings, $"id-{i}", $"user-{i}")).ToList();

        store.PassedTest(ids[0]).Should().BeNull("the oldest went out with the 101st");
        store.PassedTest(ids[1]).Should().NotBeNull();
        store.PassedTest(ids[100]).Should().NotBeNull();
    }

    [Fact]
    public void Two_tests_get_different_ids()
    {
        var store = new LdapTestStore();

        var first = store.Add(Settings, "id-jane", "jane");
        var second = store.Add(Settings, "id-jane", "jane");

        first.Should().NotBe(second);
        store.PassedTest(first).Should().NotBeNull();
        store.PassedTest(second).Should().NotBeNull();
    }

    [Fact]
    public void A_passed_test_holds_the_values_that_prove_it()
    {
        var store = new LdapTestStore();

        var test = store.PassedTest(store.Add(Settings, "id-jane", "jane"))!;

        test.Fingerprint.Should().Be(Settings.Fingerprint());
        test.DirectoryKey.Should().Be(Settings.DirectoryKey);
        test.Subject.Should().Be("id-jane");
        test.Label.Should().Be("jane");
    }
}