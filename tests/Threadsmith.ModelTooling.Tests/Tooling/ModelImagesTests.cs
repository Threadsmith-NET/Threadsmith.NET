namespace Threadsmith.ModelTooling.Tests.Tooling;

using Threadsmith.Core;
using Threadsmith.Models;
using Xunit;

/// <summary>Advisory image pricing must not weaken conservative admission.</summary>
public sealed class ModelImagesTests
{
    /// <summary>Specific patch and mini schedules take precedence over the broader tile families.</summary>
    [Theory]
    [InlineData("gpt-4o", 765)]
    [InlineData("gpt-4.1-2025-04-14", 765)]
    [InlineData("gpt-4o-mini", 25501)]
    [InlineData("gpt-5", 630)]
    [InlineData("gpt-5.6-sol", 630)]
    [InlineData("o3", 765)]
    [InlineData("gpt-5.4-mini", 1659)]
    [InlineData("gpt-5-mini", 1659)]
    [InlineData("gpt-5-nano", 2520)]
    [InlineData("o4-mini", 1762)]
    public void PressureEstimateSelectsTileOrPatchScheduleByModel(string model, int expected)
    {
        var image = CreateImage(1024, 1024);

        var result = ModelImages.EstimatePressureTokens(image, model);

        Assert.Equal(expected, result);
    }

    /// <summary>Patch rounding precedes the multiplier and large-image cap.</summary>
    [Fact]
    public void PressureEstimateRoundsPatchesUpAndCapsLargeImages()
    {
        // Arrange images on both sides of the patch-count bound.
        var small = CreateImage(33, 32);
        var large = CreateImage(4096, 4096);

        // Act and assert exact rounded patch allowances.
        Assert.Equal(4, ModelImages.EstimatePressureTokens(small, "gpt-5-mini"));
        Assert.Equal(2489, ModelImages.EstimatePressureTokens(large, "gpt-5-mini"));
        Assert.Equal(3779, ModelImages.EstimatePressureTokens(large, "gpt-5-nano"));
    }

    /// <summary>Tile estimates are bounded across orientations.</summary>
    [Fact]
    public void PressureEstimateResizesTilesWithoutUpscalingSmallImages()
    {
        // Arrange images at the small-image and maximum tile boundaries.
        var small = CreateImage(32, 32);
        var panorama = CreateImage(4096, 1536);

        // Act and assert the one-tile and eight-tile allowances.
        Assert.Equal(210, ModelImages.EstimatePressureTokens(small, "gpt-5.1"));
        Assert.Equal(1190, ModelImages.EstimatePressureTokens(panorama, "gpt-5.1"));
        Assert.Equal(48169, ModelImages.EstimatePressureTokens(panorama, "gpt-4o-mini"));
        Assert.Equal(1190, ModelImages.EstimatePressureTokens(panorama with { Width = 1536, Height = 4096 }, "gpt-5.1"));
    }

    /// <summary>Claude estimates apply both long-side and pixel-area constraints.</summary>
    [Fact]
    public void PressureEstimateUsesClaudeResizedPixelSchedule()
    {
        // Arrange images that exercise each resize constraint.
        var small = CreateImage(750, 500);
        var large = CreateImage(4096, 4096);
        var panorama = CreateImage(8192, 32);

        // Act and assert the resized pixel allowances.
        Assert.Equal(500, ModelImages.EstimatePressureTokens(small, "claude-sonnet-4-6"));
        Assert.InRange(ModelImages.EstimatePressureTokens(large, "claude-opus-5"), 1533, 1534);
        Assert.Equal(13, ModelImages.EstimatePressureTokens(panorama, "claude-haiku-4-5-20251001"));
    }

    /// <summary>Router naming and compression do not change the underlying image schedule.</summary>
    [Fact]
    public void PressureEstimateAcceptsProviderNamespacesAndIgnoresEncodedByteCount()
    {
        // Arrange one image with a fixed pixel size.
        var image = CreateImage(1024, 1024);

        // Act with namespaced and plain model IDs and different transport sizes.
        var result = ModelImages.EstimatePressureTokens(image, " OPENAI/GPT-5.2-CODEX ");
        var largerTransport = ModelImages.EstimatePressureTokens(image with { ByteLength = ImageArtifactLimits.MaximumBytes }, "gpt-5.2-codex");

        // Assert that model identity and pixels determine the allowance.
        Assert.Equal(630, result);
        Assert.Equal(result, largerTransport);
        Assert.Equal(500, ModelImages.EstimatePressureTokens(CreateImage(750, 500), "anthropic/claude-sonnet-4.6"));
    }

    /// <summary>Unknown providers and lookalike names receive no discount.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("my-coding-profile")]
    [InlineData("gpt-50")]
    [InlineData("local/gpt-5")]
    [InlineData("gemini-2.5-pro")]
    [InlineData("claude-unknown")]
    public void PressureEstimateRetainsConservativeFallbackForUnknownNames(string? model)
    {
        var image = CreateImage(3796, 165);

        var result = ModelImages.EstimatePressureTokens(image, model);

        Assert.Equal(48169, result);
        Assert.Equal(ModelImages.EstimateTokens(image), result);
    }

    /// <summary>Only visible screenshot allowances change; replay, framing and reserve remain intact.</summary>
    [Fact]
    public void ReportScreenshotsHaveLowerPressureWithoutChangingAdmissionEstimate()
    {
        // Arrange the three screenshot dimensions from the compaction report.
        var images = new[] { CreateImage(3796, 165), CreateImage(3004, 184), CreateImage(2134, 337) };

        // Act through both public estimates, without bytes or provider calls.
        var admission = images.Sum(ModelImages.EstimateTokens);
        var message = new ModelMessage
        {
            SectionId = "screenshots",
            Role = ModelMessageRole.User,
            Content = ModelImages.Append([new() { IsModelVisible = false, Image = images[0] }], images),
        };
        var estimate = ModelWireEstimator.Estimate([message], [], ToolTransportMode.Native, 0, 8192);
        var prepared = estimate.WireInputTokens + 300;
        var pressure = ModelWireEstimator.EstimatePressureInputTokens(prepared, [message], "gpt-5.2-codex");

        // Assert that pressure no longer applies the 4o-mini pre-resize allowance.
        Assert.Equal(116172, admission);
        Assert.True(estimate.WireInputTokens >= admission);
        Assert.Equal(1890, pressure - (prepared - admission));
        Assert.Equal(prepared, ModelWireEstimator.EstimatePressureInputTokens(prepared, [message], "unknown"));
        Assert.Equal(estimate.WireInputTokens + 8192, estimate.TotalCapacityTokens);
    }

    // Build pixel metadata without loading or encoding an image.
    private static ImageArtifact CreateImage(int width, int height)
        => new()
        {
            Id = "image",
            ContentHash = "unused",
            MediaType = "image/png",
            ByteLength = 100,
            Width = width,
            Height = height,
            Source = "unit-test",
        };
}
