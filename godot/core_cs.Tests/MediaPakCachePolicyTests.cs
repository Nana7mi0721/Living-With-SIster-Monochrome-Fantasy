using System.IO;
using Xunit;

namespace Lwsmf.Core.Tests;

public sealed class MediaPakCachePolicyTests
{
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
