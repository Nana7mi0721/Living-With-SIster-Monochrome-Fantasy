using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Xunit;

namespace Lwsmf.Core.Tests;

public sealed class MediaPakCachePolicyTests
{
    private sealed class DecodeBudget : IDisposable
    {
        public delegate bool ReserveCanvas(int width, int height, out string? error);
        public delegate bool ReserveDelta(int width, int height, int patchWidth, int patchHeight, bool cacheable, out string? error);

        private readonly IDisposable _budget;
        private readonly Func<long> _reserved;
        public readonly ReserveCanvas Canvas;
        public readonly ReserveDelta Delta;
        public long ReservedBytes => _reserved();

        public DecodeBudget(bool mobile)
        {
            string bin = Path.Combine(AuditTestFixtures.FindGodotRoot(), ".godot", "mono", "temp", "bin", "Release");
            var assembly = Assembly.LoadFrom(Path.Combine(bin, "Lwsmf.dll"));
            Type type = assembly.GetType("Lwsmf.Presentation.MediaPakDecodeBudget", throwOnError: true)!;
            _budget = (IDisposable)Activator.CreateInstance(type, [mobile])!;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            Canvas = type.GetMethod("TryReserveCanvas", flags)!.CreateDelegate<ReserveCanvas>(_budget);
            Delta = type.GetMethod("TryReserveDelta", flags)!.CreateDelegate<ReserveDelta>(_budget);
            _reserved = type.GetProperty("ReservedBytes", flags)!.GetMethod!.CreateDelegate<Func<long>>(_budget);
        }

        public void Dispose() => _budget.Dispose();
    }

    [Theory]
    [InlineData(true, 4096, 0)]
    [InlineData(false, 4096, 1)]
    [InlineData(true, 2048, 2)]
    public void DecodeBudget_RejectsOversizedChainsBeforeAllocatingTheNextPatch(bool mobile, int height, int accepted)
    {
        var budget = new DecodeBudget(mobile);
        using (budget)
        {
            for (int i = 0; i < accepted; i++)
                Assert.True(budget.Delta(8192, height, 8192, height, false, out _));
            long before = budget.ReservedBytes;
            Assert.False(budget.Delta(8192, height, 8192, height, false, out string? error));
            Assert.Contains("decode memory budget", error);
            Assert.Equal(before, budget.ReservedBytes);
        }
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Theory]
    [InlineData(1536, 7488, false)]
    [InlineData(2048, 2048, false)]
    [InlineData(1024, 576, true)]
    public void DecodeBudget_MaxDepthSharesOneCanvasAndOneWorkspace(int width, int height, bool cacheable)
    {
        long rgba = (long)width * height * 4;
        var budget = new DecodeBudget(mobile: true);
        using (budget)
        {
            for (int i = 1; i <= WolfDeltaHeader.MaxDeltaDepth; i++)
            {
                Assert.True(budget.Delta(width, height, width, height, cacheable, out string? error), error);
                Assert.Equal((i + (cacheable ? 4 : 2)) * rgba, budget.ReservedBytes);
            }
            long peak = budget.ReservedBytes;
            Assert.True(budget.Canvas(width, height, out _));
            Assert.Equal(peak, budget.ReservedBytes);
        }
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public void DecodeBudget_BaseDimensionsMustMatchEvenWhenPixelCountsAgree()
    {
        using var budget = new DecodeBudget(true);
        Assert.True(budget.Delta(1024, 576, 32, 16, true, out _));
        Assert.Equal(3L * 1024 * 576 * 4 + 2L * 32 * 16 * 4, budget.ReservedBytes);
        Assert.False(budget.Canvas(576, 1024, out string? error));
        Assert.Contains("size mismatch", error);
        Assert.False(budget.Delta(8192, 4096, 1, 1, false, out _));
    }

    [Fact]
    public async Task DecodeBudget_LargeWorkersSerializeAcrossReadersWhileSmallCanvasesProceed()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TimeSpan timeout = TimeSpan.FromSeconds(5);
        Task worker;
        using (var owner = new DecodeBudget(true))
        {
            Assert.True(owner.Delta(2048, 2048, 1, 1, false, out _));
            Assert.True(owner.Canvas(2048, 2048, out _));
            worker = Task.Run(() =>
            {
                using var other = new DecodeBudget(false);
                started.SetResult();
                Assert.True(other.Canvas(8192, 4096, out _));
            });
            await started.Task.WaitAsync(timeout);
            await Task.Run(() =>
            {
                using var small = new DecodeBudget(true);
                Assert.True(small.Canvas(2048, 2047, out _));
            }).WaitAsync(timeout);
            Assert.NotSame(worker, await Task.WhenAny(worker, Task.Delay(100)));
            Assert.False(owner.Canvas(8192, 4096, out _));
        }
        await worker.WaitAsync(timeout);
    }

    [Fact]
    public void CachedBaseConsumesTheSameDepthAsWalkingEachDelta()
    {
        for (int ancestors = 0; ancestors <= WolfDeltaHeader.MaxDeltaDepth; ancestors++)
        {
            for (int baseDepth = 0; baseDepth <= WolfDeltaHeader.MaxDeltaDepth; baseDepth++)
            {
                Assert.Equal(ancestors + baseDepth < 3, WolfDeltaHeader.AllowsDelta(ancestors, baseDepth));
            }
        }
    }

    [Fact]
    public void ScratchAndBaseRetentionLimitsAreIndependentOfDecodeLimits()
    {
        string source = File.ReadAllText(Path.Combine(
            AuditTestFixtures.FindGodotRoot(), "presentation", "MediaPakReader.cs"));

        Assert.Matches(@"MobileLargePoolMaxBytes\s*=\s*4\s*\*\s*1024\s*\*\s*1024;", source);
        Assert.Matches(@"DesktopLargePoolMaxBytes\s*=\s*16\s*\*\s*1024\s*\*\s*1024;", source);
        Assert.Matches(@"(?m)^\s*private const int MobileBaseImageCacheMaxSlots\s*=\s*3;", source);
        Assert.Matches(@"(?m)^\s*private const long MobileBaseImageCacheMaxBytes\s*=\s*8L\s*\*\s*1024\s*\*\s*1024;", source);
        Assert.Matches(@"DesktopBaseImageCacheMaxSlots\s*=\s*4;", source);
        Assert.Matches(@"DesktopBaseImageCacheMaxBytes\s*=\s*8L\s*\*\s*1024\s*\*\s*1024;", source);
        Assert.Matches(@"MaxDecodedImageDimension\s*=\s*8192;", source);
        Assert.Matches(@"MaxDecodedImagePixels\s*=\s*33_554_432L;", source);
    }
}
