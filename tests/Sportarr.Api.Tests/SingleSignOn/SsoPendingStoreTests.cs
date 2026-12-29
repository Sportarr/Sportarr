using FluentAssertions;
using Sportarr.Api.Services.SingleSignOn;

namespace Sportarr.Api.Tests.SingleSignOn;

/// <summary>
/// A state and a test id are capabilities. Each one works one time and
/// for ten minutes.
/// </summary>
public class SsoPendingStoreTests
{
    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public void Advance(TimeSpan by) => Now += by;
    }

    private static readonly SsoProviderSettings Settings = new SsoProviderSettings
    {
        Issuer = "https://auth.example.com/",
        ClientId = "sportarr",
        ClientSecret = "s3cret",
        AppUrl = "https://sportarr.example.com",
    }.Normalized();

    private static SsoPendingFlow Flow(string state, string? testId = null) => new()
    {
        State = state,
        Settings = Settings,
        Nonce = "nonce",
        Verifier = "verifier",
        BindingHash = "hash",
        TestId = testId,
    };

    [Fact]
    public void A_state_gives_its_sign_in_one_time()
    {
        var store = new SsoPendingStore(new ManualTime());
        store.AddFlow(Flow("state-1"));

        store.TakeFlow("state-1").Should().NotBeNull();
        store.TakeFlow("state-1").Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown")]
    [InlineData("STATE-1")]
    public void An_unknown_state_gives_nothing(string? state)
    {
        var store = new SsoPendingStore(new ManualTime());
        store.AddFlow(Flow("state-1"));

        store.TakeFlow(state).Should().BeNull();
    }

    [Fact]
    public void A_sign_in_ends_after_ten_minutes()
    {
        var time = new ManualTime();
        var store = new SsoPendingStore(time);
        store.AddFlow(Flow("in-time"));
        store.AddFlow(Flow("too-late"));

        time.Advance(TimeSpan.FromMinutes(10));
        store.TakeFlow("in-time").Should().NotBeNull();

        time.Advance(TimeSpan.FromSeconds(1));
        store.TakeFlow("too-late").Should().BeNull();
        // The late try removed it. A clock change must not bring it back.
        time.Advance(TimeSpan.FromMinutes(-5));
        store.TakeFlow("too-late").Should().BeNull();
    }

    [Fact]
    public void A_full_store_drops_its_oldest_sign_in_for_a_new_one()
    {
        var time = new ManualTime();
        var store = new SsoPendingStore(time);
        for (var i = 0; i < SsoPendingStore.FlowCapacity; i++)
        {
            store.AddFlow(Flow($"state-{i}"));
            time.Advance(TimeSpan.FromMilliseconds(1));
        }

        // A flood of starts must not keep a new sign-in out.
        store.AddFlow(Flow("one-more"));
        store.AddFlow(Flow("and-one-more"));

        store.TakeFlow("state-0").Should().BeNull("the oldest one made room");
        store.TakeFlow("state-1").Should().BeNull("the second oldest one made room for the second new one");
        store.TakeFlow("state-2").Should().NotBeNull("only as many go as new ones come");
        store.TakeFlow($"state-{SsoPendingStore.FlowCapacity - 1}").Should().NotBeNull();
        store.TakeFlow("one-more").Should().NotBeNull();
        store.TakeFlow("and-one-more").Should().NotBeNull();
        store.PrepareTest(Settings, freshSignIn: false).Should().NotBeNull("the tests have room of their own");
    }

    [Fact]
    public void What_ran_out_of_time_leaves_the_memory_at_the_next_add()
    {
        var time = new ManualTime();
        var store = new SsoPendingStore(time);
        store.AddFlow(Flow("old-1"));
        store.AddFlow(Flow("old-2"));
        store.PrepareTest(Settings, freshSignIn: false);
        store.Count.Should().Be(3);

        time.Advance(TimeSpan.FromMinutes(11));
        store.AddFlow(Flow("new"));

        store.Count.Should().Be(1, "an old entry must not stay in memory until the store is full");

        time.Advance(TimeSpan.FromMinutes(11));
        store.PrepareTest(Settings, freshSignIn: false);

        store.Count.Should().Be(1, "a new test drops what is old in the same way");
    }

    [Fact]
    public void A_store_full_of_tests_has_room_again_when_they_run_out()
    {
        var time = new ManualTime();
        var store = new SsoPendingStore(time);
        for (var i = 0; i < SsoPendingStore.TestCapacity; i++)
        {
            store.PrepareTest(Settings, freshSignIn: false).Should().NotBeNull();
        }

        store.PrepareTest(Settings, freshSignIn: false).Should().BeNull();
        store.AddFlow(Flow("own-room"));
        store.TakeFlow("own-room").Should().NotBeNull("the sign-ins have room of their own");

        time.Advance(TimeSpan.FromMinutes(11));
        store.PrepareTest(Settings, freshSignIn: false).Should().NotBeNull("the old tests are dropped, not only read as expired");
    }

    [Fact]
    public void A_test_id_starts_one_sign_in_only()
    {
        var store = new SsoPendingStore(new ManualTime());
        var test = store.PrepareTest(Settings, freshSignIn: true)!;

        test.Id.Should().HaveLength(43);
        store.PeekPreparedTest(test.Id).Should().NotBeNull();
        store.PeekPreparedTest(test.Id).Should().NotBeNull("a look does not use the id up");

        var started = store.StartTest(test.Id);
        started.Should().NotBeNull();
        started!.FreshSignIn.Should().BeTrue();
        started.Settings.Should().Be(Settings);

        store.StartTest(test.Id).Should().BeNull();
        store.PeekPreparedTest(test.Id).Should().BeNull();
        store.StartTest("unknown").Should().BeNull();
        store.StartTest(null).Should().BeNull();
    }

    [Fact]
    public void A_passed_test_proves_the_values_for_ten_minutes()
    {
        var time = new ManualTime();
        var store = new SsoPendingStore(time);
        var test = store.PrepareTest(Settings, freshSignIn: false)!;
        store.PassedTest(test.Id).Should().BeNull("a prepared test proves nothing");
        store.StartTest(test.Id);
        store.PassedTest(test.Id).Should().BeNull("a started test proves nothing");

        time.Advance(TimeSpan.FromMinutes(3));
        store.PassTest(test.Id, "subject-1", "Jane");

        var passed = store.PassedTest(test.Id);
        passed.Should().NotBeNull();
        passed!.Subject.Should().Be("subject-1");
        passed.Label.Should().Be("Jane");

        time.Advance(TimeSpan.FromMinutes(10));
        store.PassedTest(test.Id).Should().NotBeNull();

        time.Advance(TimeSpan.FromSeconds(1));
        store.PassedTest(test.Id).Should().BeNull();
        store.GetTest(test.Id)!.Status.Should().Be(SsoTestStatus.Expired);
    }

    [Fact]
    public void A_failed_test_keeps_its_reason_and_proves_nothing()
    {
        var store = new SsoPendingStore(new ManualTime());
        var test = store.PrepareTest(Settings, freshSignIn: false)!;
        store.StartTest(test.Id);

        store.FailTest(test.Id, "The provider did not answer.");

        store.GetTest(test.Id)!.Status.Should().Be(SsoTestStatus.Failed);
        store.GetTest(test.Id)!.Error.Should().Be("The provider did not answer.");
        store.PassedTest(test.Id).Should().BeNull();
    }

    [Fact]
    public void The_first_end_of_a_test_stands()
    {
        var store = new SsoPendingStore(new ManualTime());
        var test = store.PrepareTest(Settings, freshSignIn: false)!;
        store.StartTest(test.Id);
        store.FailTest(test.Id, "first");

        store.PassTest(test.Id, "subject-1", "Jane");
        store.FailTest(test.Id, "second");

        store.PassedTest(test.Id).Should().BeNull();
        store.GetTest(test.Id)!.Error.Should().Be("first");
    }

    [Fact]
    public void A_test_that_never_started_cannot_pass()
    {
        var store = new SsoPendingStore(new ManualTime());
        var test = store.PrepareTest(Settings, freshSignIn: false)!;

        store.PassTest(test.Id, "subject-1", "Jane");

        store.PassedTest(test.Id).Should().BeNull();
        store.GetTest(test.Id)!.Status.Should().Be(SsoTestStatus.Prepared);
    }

    [Fact]
    public void A_test_that_waits_too_long_reads_as_expired_and_does_not_start()
    {
        var time = new ManualTime();
        var store = new SsoPendingStore(time);
        var test = store.PrepareTest(Settings, freshSignIn: false)!;

        time.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));

        store.GetTest(test.Id)!.Status.Should().Be(SsoTestStatus.Expired);
        store.StartTest(test.Id).Should().BeNull();
    }

    [Fact]
    public void An_unknown_test_id_reads_as_nothing()
    {
        var store = new SsoPendingStore(new ManualTime());

        store.GetTest("unknown").Should().BeNull();
        store.GetTest(null).Should().BeNull();
        store.PassedTest("").Should().BeNull();
    }
}
