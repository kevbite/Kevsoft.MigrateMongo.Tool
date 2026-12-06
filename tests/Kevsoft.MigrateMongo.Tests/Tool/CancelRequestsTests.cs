using Kevsoft.MigrateMongo.Tool;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Tool;

public sealed class CancelRequestsTests
{
    [Fact]
    public void The_first_request_is_graceful()
    {
        var requests = new CancelRequests(TimeSpan.FromMilliseconds(500), () => TimeSpan.Zero);

        requests.Request(out var first).ShouldBeTrue();
        first.ShouldBeTrue();
    }

    [Fact]
    public void A_request_right_after_the_first_is_the_same_interrupt()
    {
        var now = TimeSpan.Zero;
        var requests = new CancelRequests(TimeSpan.FromMilliseconds(500), () => now);
        requests.Request(out _);

        now = TimeSpan.FromMilliseconds(100);

        requests.Request(out var first).ShouldBeTrue();
        first.ShouldBeFalse();
    }

    [Fact]
    public void A_later_request_lets_the_process_die()
    {
        var now = TimeSpan.Zero;
        var requests = new CancelRequests(TimeSpan.FromMilliseconds(500), () => now);
        requests.Request(out _);

        now = TimeSpan.FromSeconds(2);

        requests.Request(out _).ShouldBeFalse();
    }
}
