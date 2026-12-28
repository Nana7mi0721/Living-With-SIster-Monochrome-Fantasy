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
    public void MobileBaseImageCacheIsBoundedToSixSlotsAndSixteenMiB()
    {
        string source = File.ReadAllText(Path.Combine(
            AuditTestFixtures.FindGodotRoot(), "presentation", "MediaPakReader.cs"));

        Assert.Matches(@"(?m)^\s*private const int MobileBaseImageCacheMaxSlots\s*=\s*6;", source);
        Assert.Matches(@"(?m)^\s*private const long MobileBaseImageCacheMaxBytes\s*=\s*16L\s*\*\s*1024\s*\*\s*1024;", source);
    }
}
