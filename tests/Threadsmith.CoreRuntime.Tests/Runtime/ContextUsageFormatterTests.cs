namespace Threadsmith.CoreRuntime.Tests.Runtime;

using System.Text.Json;
using Threadsmith.Core;
using Threadsmith.Interaction.Coordination;
using Threadsmith.Interaction.Presentation;
using Xunit;

/// <summary>Shared memory rendering preserves inspection data while neutralizing terminal controls.</summary>
public static class ContextUsageFormatterTests
{
    /// <summary>Only actual reports may supply a signed comparison.</summary>
    [Fact]
    public static void InputReportsDistinguishPendingMissingAndEstimatedUsage()
    {
        // Arrange a fixed request with no report yet.
        var snapshot = UsageSnapshot(100);
        var pending = ContextUsageFormatter.Format(snapshot);
        var missing = ContextUsageFormatter.Format(snapshot with { HasUsageObservation = true });
        var estimated = ContextUsageFormatter.Format(snapshot with
        {
            HasUsageObservation = true,
            ObservedInputTokens = 40,
            UsageIsEstimate = true,
        });

        // Assert no unavailable or estimated report is presented as an actual comparison.
        Assert.Contains("usage not yet observed", pending, StringComparison.Ordinal);
        Assert.Contains("usage was not supplied", missing, StringComparison.Ordinal);
        Assert.Contains("Observed input: 40 tokens (estimated, not provider-reported)", estimated, StringComparison.Ordinal);
        Assert.DoesNotContain("Estimate - reported:", pending + missing + estimated, StringComparison.Ordinal);
    }

    /// <summary>Differences use reported input as the denominator only when positive.</summary>
    [Theory]
    [InlineData(100, 40, "+60 tokens (+150.0%)")]
    [InlineData(40, 100, "-60 tokens (-60.0%)")]
    [InlineData(100, 0, "+100 tokens.")]
    [InlineData(long.MaxValue, long.MaxValue, "0 tokens (0.0%)")]
    public static void InputComparisonShowsSignedDifferenceWithoutDividingByZero(long estimate, long reported, string expected)
    {
        // Arrange a provider report for the same captured invocation.
        var snapshot = UsageSnapshot(estimate) with { HasUsageObservation = true, ObservedInputTokens = reported };

        // Act through the shared full formatter, not a separate diagnostic path.
        var text = ContextUsageFormatter.Format(snapshot);

        // Assert signed overestimates and underestimates, including zero and large counts.
        Assert.Contains("Estimated input:", text, StringComparison.Ordinal);
        Assert.Contains("Provider-reported input:", text, StringComparison.Ordinal);
        Assert.Contains("Estimate - reported: " + expected, text, StringComparison.Ordinal);
        Assert.DoesNotContain("NaN", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Infinity", text, StringComparison.Ordinal);
    }

    /// <summary>Automatic output shows situational notes while inspection also shows preferences.</summary>
    [Fact]
    public static void AutomaticMemoryOutputOmitsOnlyStandingPreferences()
    {
        // Arrange one situational memory and one standing preference.
        var situational = new RepositoryMemoryContextItemProjection
        {
            Id = RepositoryMemoryId.New(),
            Included = true,
            EstimatedTokens = 1,
            Text = "situational-fixture",
            Rationale = string.Empty,
        };
        var preference = situational with
        {
            Id = RepositoryMemoryId.New(),
            MemoryType = RepositoryMemoryType.StandingPreference,
            Text = "preference-fixture",
        };
        RepositoryMemoryContextItemProjection[] items = [situational, preference];

        // Act through automatic transcript output.
        var transcript = new ConversationTranscript(string.Empty);
        Assert.True(transcript.Apply(new MemoriesIncluded(SessionId.New(), DateTimeOffset.UnixEpoch, RunId.New(), items)));
        var automatic = transcript.Text;

        // Assert that inspection still includes the standing preference.
        Assert.Contains(situational.Text, automatic, StringComparison.Ordinal);
        Assert.DoesNotContain(preference.Text, automatic, StringComparison.Ordinal);
        Assert.Contains(preference.Text, ContextUsageFormatter.FormatMemoryContext(items), StringComparison.Ordinal);
    }

    /// <summary>Durable inclusion events retain raw sanitized content; presentation encodes controls only at output.</summary>
    [Fact]
    public static void MemoryContentEncodesControlsAndPreservesMultilineUnicode()
    {
        // Arrange memory text with line breaks and terminal controls.
        var item = new RepositoryMemoryContextItemProjection
        {
            Id = RepositoryMemoryId.New(),
            Included = true,
            EstimatedTokens = 10,
            Text = "first\r\nsecond λ\u009dtitle\u009c\u001b[2J",
            Rationale = "selected\u009b31m",
        };

        // Act through the shared memory formatter.
        var output = ContextUsageFormatter.FormatMemoryContext([item]);

        // Assert that output is safe and stored text is unchanged.
        Assert.Contains("first\n  second λ\\u009Dtitle\\u009C\\u001B[2J", output, StringComparison.Ordinal);
        Assert.DoesNotContain("selected", output, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u000D", output, StringComparison.Ordinal);
        Assert.DoesNotContain(output, character => character is (< ' ' and not '\n' and not '\t') or (>= '\u007f' and <= '\u009f'));
        Assert.Equal("first\r\nsecond λ\u009dtitle\u009c\u001b[2J", item.Text);

        // Round-trip both event representations before applying presentation encoding again.
        IDomainEvent expected = new MemoriesIncluded(SessionId.New(), DateTimeOffset.UnixEpoch, RunId.New(), [item]);
        var durable = Assert.IsType<MemoriesIncluded>(DomainEventJson.Deserialize(
            DomainEventJson.GetDiscriminator(expected), expected.SchemaVersion, DomainEventJson.Serialize(expected)));
        var polymorphic = Assert.IsType<MemoriesIncluded>(JsonSerializer.Deserialize<IDomainEvent>(JsonSerializer.Serialize(expected)));

        // Check that each event representation preserves the memory data.
        foreach (var restored in new[] { durable, polymorphic })
        {
            var actual = Assert.Single(restored.Items);
            Assert.Equal(item.Id, actual.Id);
            Assert.Equal(item.Text, actual.Text);
            Assert.Equal(item.Ownership, actual.Ownership);
            Assert.Equal(item.Included, actual.Included);
            Assert.Equal(output, ContextUsageFormatter.FormatMemoryContext([actual]));
        }
    }

    private static ContextUsageSnapshot UsageSnapshot(long estimate)
    {
        // Build a fixed request snapshot without provider usage.
        return new()
        {
            RunId = RunId.New(),
            InvocationId = Guid.NewGuid(),
            Stage = "conversation",
            CapturedAt = DateTimeOffset.UnixEpoch,
            InputTokens = estimate,
            EstimationBasis = "Test estimate.",
        };
    }
}
