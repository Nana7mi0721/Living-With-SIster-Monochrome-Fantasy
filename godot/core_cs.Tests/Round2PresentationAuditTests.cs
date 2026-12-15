using System.Threading;
using Lwsmf.Core;
using Xunit;

namespace Lwsmf.Core.Tests;

public sealed class Round2PresentationAuditTests
{
    [Fact]
    public void LanPullGenerationGate_CompleteExecution_ResetsInFlightWithoutClobberingNewerPull()
    {
        var gate = new LanPullGenerationGate<string>();

        Assert.True(gate.TryBeginPull(out long gen1, out CancellationTokenSource? cts1));
        Assert.NotNull(cts1);
        Assert.True(gate.IsInFlight);

        // Simulate unhandled exception path where TrySetCompletedResult was never called.
        gate.CompleteExecution(cts1!);
        Assert.False(gate.IsInFlight);

        // Subsequent pull must succeed.
        Assert.True(gate.TryBeginPull(out long gen2, out CancellationTokenSource? cts2));
        Assert.NotNull(cts2);
        Assert.True(gen2 > gen1);
        Assert.True(gate.IsInFlight);

        // Cancel Pull 2 and immediately start Pull 3 before Pull 2's finally runs CompleteExecution(cts2).
        gate.CancelPull();
        Assert.False(gate.IsInFlight);
        Assert.True(gate.TryBeginPull(out long gen3, out CancellationTokenSource? cts3));
        Assert.NotNull(cts3);
        Assert.True(gen3 > gen2);

        gate.CompleteExecution(cts2!);
        Assert.True(gate.IsInFlight);

        gate.CompleteExecution(cts3!);
        Assert.False(gate.IsInFlight);
    }
}
