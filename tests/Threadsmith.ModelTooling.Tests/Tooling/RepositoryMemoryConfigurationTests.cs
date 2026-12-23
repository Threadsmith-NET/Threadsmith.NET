namespace Threadsmith.ModelTooling.Tests.Tooling;

using Microsoft.Extensions.Configuration;
using Threadsmith.Core;
using Threadsmith.Tools;
using Xunit;

public static class RepositoryMemoryConfigurationTests
{
    [Fact]
    public static void Missing_automatic_settings_use_disabled_independent_defaults()
    {
        // Arrange ordinary limits that must not restrict automatic history.
        var configuration = Configure(new()
        {
            ["tools:config:memories:MaxNumberOfRepoMemories"] = "1",
            ["tools:config:memories:Recall:MaximumResults"] = "0",
        });
        var empty = Configure(new());

        // Act through the production binding path.
        var options = new RepositoryMemoryConfiguration(configuration, empty, Repository("first")).CaptureCurrent();
        var automatic = options.AutomaticMemory;

        // Assert the opt-in, retention, extraction and independent recall policy.
        Assert.False(automatic.Enabled);
        Assert.Equal(14, automatic.RetentionDays);
        Assert.Equal(192, automatic.MaximumSummaryTokens);
        Assert.Equal(60, automatic.TimeoutSeconds);
        Assert.True(automatic.DisplayWhenIdle);
        Assert.Equal(5, automatic.Recall.MaximumResults);
        Assert.Equal(0.47, automatic.Recall.SemanticMinimum);
        Assert.False(automatic.Recall.RerankerEnabled);
        Assert.Equal(32, automatic.Recall.RerankerCandidateLimit);
        Assert.True(automatic.Recall.ConceptRecallEnabled);
        Assert.Equal(16, automatic.Recall.ConceptCandidateLimit);
        Assert.Equal(0, options.EffectiveContextMaximum);
    }

    [Fact]
    public static void Trusted_automatic_settings_bind_through_shared_search_policy()
    {
        // Arrange independent ordinary and automatic policy in trusted layers.
        var trusted = Configure(new()
        {
            ["tools:config:memories:AutomaticMemory:Enabled"] = "true",
            ["tools:config:memories:AutomaticMemory:RetentionDays"] = "30",
            ["tools:config:memories:AutomaticMemory:MaximumSummaryTokens"] = "256",
            ["tools:config:memories:AutomaticMemory:TimeoutSeconds"] = "120",
            ["tools:config:memories:AutomaticMemory:DisplayWhenIdle"] = "false",
            ["tools:config:memories:AutomaticMemory:Recall:MaximumResults"] = "9",
            ["tools:config:memories:AutomaticMemory:Recall:SemanticMinimum"] = "0.7",
            ["tools:config:memories:AutomaticMemory:Recall:RerankerEnabled"] = "true",
            ["tools:config:memories:AutomaticMemory:Recall:RerankerCandidateLimit"] = "48",
            ["tools:config:memories:AutomaticMemory:Recall:Concepts:Enabled"] = "false",
            ["tools:config:memories:AutomaticMemory:Recall:Concepts:CandidateLimit"] = "12",
            ["tools:config:memories:AutomaticMemory:Recall:Fuzzy:Enabled"] = "true",
            ["tools:config:memories:AutomaticMemory:Recall:Fuzzy:MaximumDistance"] = "2",
            ["tools:config:memories:AutomaticMemory:Recall:Lexical:MaximumExpansionsPerTerm"] = "3",
            ["tools:config:memories:AutomaticMemory:Recall:Lexical:MaximumExpansions"] = "7",
        });
        var effective = new ConfigurationBuilder().AddConfiguration(trusted).AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["tools:config:memories:Recall:MaximumResults"] = "1",
            ["tools:config:memories:Recall:SemanticMinimum"] = "0.2",
            ["tools:config:memories:AutomaticMemory:Enabled"] = "false",
            ["tools:config:memories:AutomaticMemory:RetentionDays"] = "1",
        }).Build();

        // Act with a separate effective configuration.
        var options = new RepositoryMemoryConfiguration(effective, trusted, Repository("first")).CaptureCurrent();
        var automatic = options.AutomaticMemory;
        var recall = automatic.Recall;

        // Assert trusted extraction and shared fuzzy/lexical binding.
        Assert.True(automatic.Enabled);
        Assert.Equal(30, automatic.RetentionDays);
        Assert.Equal(256, automatic.MaximumSummaryTokens);
        Assert.Equal(120, automatic.TimeoutSeconds);
        Assert.False(automatic.DisplayWhenIdle);
        Assert.Equal(9, recall.MaximumResults);
        Assert.Equal(0.7, recall.SemanticMinimum);
        Assert.True(recall.RerankerEnabled);
        Assert.Equal(48, recall.RerankerCandidateLimit);
        Assert.False(recall.ConceptRecallEnabled);
        Assert.Equal(12, recall.ConceptCandidateLimit);
        Assert.True(recall.ConceptFuzzyEnabled);
        Assert.True(recall.Lexical.FuzzyEnabled);
        Assert.Equal(2, recall.ConceptFuzzyMaximumDistance);
        Assert.Equal(2, recall.Lexical.FuzzyMaximumDistance);
        Assert.Equal(3, recall.Lexical.MaximumExpansionsPerTerm);
        Assert.Equal(7, recall.Lexical.MaximumExpansions);
        Assert.Equal(1, options.MaxRepoMemoriesInContext);
        Assert.Equal(0.2, options.SemanticMinimum);
    }

    [Fact]
    public static void Repository_settings_cannot_enable_or_invalidate_automatic_memory()
    {
        // Arrange untrusted activation and malformed search settings.
        var repository = Configure(new()
        {
            ["tools:config:memories:AutomaticMemory:Enabled"] = "true",
            ["tools:config:memories:AutomaticMemory:RetentionDays"] = "not-a-number",
            ["tools:config:memories:AutomaticMemory:Recall:Scoring:Mode"] = "Weighted",
        });
        var empty = Configure(new());

        // Act without trusted activation.
        var source = new RepositoryMemoryConfiguration(repository, empty, Repository("first"));
        var prepared = source.ReadRepositoryOptions(repository);
        source.BindRepository(Repository("second"), repository);

        // Assert repository contents have no automatic configuration authority.
        Assert.False(prepared.AutomaticMemory.Enabled);
        Assert.Equal(14, prepared.AutomaticMemory.RetentionDays);
        Assert.Equal(prepared.AutomaticMemory, source.CaptureCurrent().AutomaticMemory);
    }

    [Fact]
    public static void Repository_switch_restores_fallback_and_keeps_trusted_automatic_policy()
    {
        // Arrange a trusted history window and a repository-only ordinary override.
        var trusted = Configure(new()
        {
            ["tools:config:memories:AutomaticMemory:Enabled"] = "true",
            ["tools:config:memories:AutomaticMemory:RetentionDays"] = "21",
        });
        var repository = Configure(new()
        {
            ["tools:config:memories:Recall:MaximumResults"] = "1",
        });
        var first = Repository("first");
        var second = Repository("second");
        var source = new RepositoryMemoryConfiguration(repository, trusted, first);
        var before = source.CaptureCurrent();

        // Act through preparation and host snapshot publication.
        var prepared = source.ReadRepositoryOptions(Configure(new()));
        Assert.Same(before, source.CaptureCurrent());
        source.BindRepository(second, prepared);

        // Assert old repository overrides and identity cannot leak.
        var current = source.Capture(RepositoryIdentity.Create(second));
        Assert.Equal(3, current.MaxRepoMemoriesInContext);
        Assert.True(current.AutomaticMemory.Enabled);
        Assert.Equal(21, current.AutomaticMemory.RetentionDays);
        Assert.Throws<InvalidOperationException>(() => source.Capture(RepositoryIdentity.Create(first)));
    }

    [Theory]
    [InlineData("RetentionDays", "0")]
    [InlineData("MaximumSummaryTokens", "257")]
    [InlineData("TimeoutSeconds", "3601")]
    [InlineData("Recall:SemanticMinimum", "NaN")]
    [InlineData("Recall:Lexical:MaximumExpansions", "0")]
    [InlineData("Recall:Scoring:Mode", "Weighted")]
    public static void Invalid_trusted_automatic_settings_are_rejected_even_when_disabled(string key, string value)
    {
        // Arrange an invalid trusted policy without enabling background requests.
        var trusted = Configure(new()
        {
            [$"tools:config:memories:AutomaticMemory:{key}"] = value,
        });

        // Act and assert validation before the initial snapshot exists.
        Assert.ThrowsAny<ArgumentException>(() => new RepositoryMemoryConfiguration(Configure(new()), trusted, Repository("first")));
    }

    [Fact]
    public static void Non_whole_retention_is_rejected()
    {
        // Arrange a trusted window that cannot be represented in whole days.
        var trusted = Configure(new()
        {
            ["tools:config:memories:AutomaticMemory:RetentionDays"] = "1.5",
        });

        // Act and assert that the binder does not round or replace the value.
        Assert.Throws<InvalidOperationException>(() => new RepositoryMemoryConfiguration(Configure(new()), trusted, Repository("first")));
    }

    [Fact]
    public static void Invalid_prepared_automatic_options_do_not_replace_active_snapshot()
    {
        // Arrange a valid active repository and invalid host-prepared options.
        var empty = Configure(new());
        var first = Repository("first");
        var source = new RepositoryMemoryConfiguration(empty, empty, first);
        var before = source.CaptureCurrent();
        var invalid = before with { AutomaticMemory = before.AutomaticMemory with { RetentionDays = 0 } };

        // Act at the same publication boundary used by repository settings.
        Assert.Throws<ArgumentOutOfRangeException>(() => source.BindRepository(Repository("second"), invalid));

        // Assert both options and repository identity remain unchanged.
        Assert.Same(before, source.Capture(RepositoryIdentity.Create(first)));
        Assert.Throws<InvalidOperationException>(() => source.Capture(RepositoryIdentity.Create(Repository("second"))));
    }

    private static IConfigurationRoot Configure(Dictionary<string, string?> settings)
    {
        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    private static string Repository(string name)
    {
        return Path.Combine(Path.GetTempPath(), "threadsmith-automatic-configuration", name);
    }
}
