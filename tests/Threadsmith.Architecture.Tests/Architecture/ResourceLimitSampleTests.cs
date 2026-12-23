namespace Threadsmith.Architecture.Tests.Architecture;

using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Threadsmith.App;
using Threadsmith.Core;
using Threadsmith.Tools;
using Xunit;

/// <summary>Ensures the published defaults bind without silently ignored or misstated fields.</summary>
public sealed class ResourceLimitSampleTests
{
    /// <summary>Every documented typed section accepts its sample and retains exact compiled defaults.</summary>
    [Theory]
    [InlineData("limits", "Threadsmith.Core.OperationalLimits", "Threadsmith.Core")]
    [InlineData("limits:semantic", "Threadsmith.Core.SemanticResourceLimits", "Threadsmith.Core")]
    [InlineData("limits:semantic:editAnalysis", "Threadsmith.Core.EditAnalysisOptions", "Threadsmith.Core")]
    [InlineData("limits:semantic:editAnalysis:analyzers", "Threadsmith.Core.EditAnalyzerOptions", "Threadsmith.Core")]
    [InlineData("tui:limits", "Threadsmith.Interaction.Contracts.TuiResourceLimits", "Threadsmith.Interaction")]
    [InlineData("mcp:limits", "Threadsmith.Mcp.McpResourceLimits", "Threadsmith.Mcp")]
    [InlineData("hooks:limits", "Threadsmith.Hooks.HookResourceLimits", "Threadsmith.Hooks")]
    [InlineData("secretResolution:limits", "Threadsmith.Tools.SecretResourceLimits", "Threadsmith.Tools")]
    [InlineData("tools:runtime", "Threadsmith.Tools.ToolRuntimeOptions", "Threadsmith.Tools")]
    [InlineData("model:catalogLimits", "Threadsmith.Models.ModelProviderCatalogLimits", "Threadsmith.Models")]
    [InlineData("skills:catalogLimits", "Threadsmith.Skills.SkillCatalogOptions", "Threadsmith.Skills")]
    [InlineData("skills:schemaLimits", "Threadsmith.Skills.SkillSchemaOptions", "Threadsmith.Skills")]
    [InlineData("skills:claudeLimits", "Threadsmith.Skills.ClaudeSkillCompatibilityOptions", "Threadsmith.Skills")]
    [InlineData("skills:installerLimits", "Threadsmith.Skills.SkillInstallerOptions", "Threadsmith.Skills")]
    [InlineData("skills:runtimeLimits", "Threadsmith.Skills.SkillRuntimeLimits", "Threadsmith.Skills")]
    [InlineData("context:instructions:limits", "Threadsmith.Context.RepositoryInstructionLimits", "Threadsmith.Context")]
    [InlineData("context:promptAppends:limits", "Threadsmith.Context.PromptAppendLimits", "Threadsmith.Context")]
    [InlineData("context:deployedPrompts:limits", "Threadsmith.Context.DeployedPromptLoadLimits", "Threadsmith.Context")]
    [InlineData("semanticRefresh:limits", "Threadsmith.DotNet.SemanticRefreshResourceLimits", "Threadsmith.DotNet")]
    [InlineData("tools:config:memories", "Threadsmith.Core.RepositoryMemoryOptions", "Threadsmith.Core")]
    public void SampleMatchesTypedDefaults(string section, string typeName, string assemblyName)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, ".threadsmith", "resource-limits.example")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(directory.FullName, ".threadsmith", "resource-limits.example"))
            .Build();
        var type = Assembly.Load(assemblyName).GetType(typeName, throwOnError: true)!;
        if (type == typeof(RepositoryMemoryOptions))
        {
            AssertMemoryDefaults(configuration, directory.FullName);
            return;
        }

        var configured = configuration.GetSection(section).Get(type, options => options.ErrorOnUnknownConfiguration = true);
        if (type == typeof(EditAnalysisOptions))
        {
            // The host replaces initialized ID arrays rather than accepting binder append semantics.
            configured = HostFoundation.LoadOperationalLimits(configuration).Semantic.EditAnalysis;
            var editDefaults = new EditAnalysisOptions();
            var editOptions = Assert.IsType<EditAnalysisOptions>(configured);
            Assert.Equal(editDefaults.CompilerWarningIds, editOptions.CompilerWarningIds);
            Assert.Equal(editDefaults.ExcludedDiagnosticIds, editOptions.ExcludedDiagnosticIds);
        }

        Assert.NotNull(configured);
        if (type == typeof(EditAnalyzerOptions))
        {
            Assert.Equal(new EditAnalyzerOptions().DiagnosticIds, HostFoundation.LoadOperationalLimits(configuration).Semantic.EditAnalysis.Analyzers.DiagnosticIds);
        }

        // Construct compiled defaults independently of binding before comparing primitive fields.
        var constructor = Assert.Single(type.GetConstructors(), candidate => candidate.GetParameters().All(parameter => parameter.HasDefaultValue));
        var defaults = constructor.Invoke([.. constructor.GetParameters().Select(parameter => parameter.DefaultValue)]);
        foreach (var property in type.GetProperties().Where(property => property.PropertyType.IsPrimitive))
        {
            Assert.Equal(property.GetValue(defaults), property.GetValue(configured));
        }

        type.GetMethod("Validate", Type.EmptyTypes)?.Invoke(configured, null);
    }

    private static void AssertMemoryDefaults(IConfiguration configuration, string repositoryPath)
    {
        // Use the trusted parser: nested configuration keys do not mirror the runtime options.
        var configured = new RepositoryMemoryConfiguration(configuration, configuration, repositoryPath).CaptureCurrent();
        Assert.Equal(JsonSerializer.Serialize(new RepositoryMemoryOptions()), JsonSerializer.Serialize(configured));
        configured.Validate();

        // Each numeric or Boolean sample leaf must be consumed, not silently ignored.
        var section = configuration.GetSection(RepositoryMemoryConfiguration.SectionName);
        foreach (var setting in section.AsEnumerable().Where(setting => !configuration.GetSection(setting.Key).GetChildren().Any()))
        {
            var invalid = new ConfigurationBuilder()
                .AddConfiguration(configuration)
                .AddInMemoryCollection(new Dictionary<string, string?> { [setting.Key] = "invalid-resource-limit" })
                .Build();
            var exception = Record.Exception(() => new RepositoryMemoryConfiguration(invalid, invalid, repositoryPath));
            Assert.True(exception is InvalidOperationException, $"Memory sample key '{setting.Key}' must reject an invalid scalar value.");
        }
    }
}
