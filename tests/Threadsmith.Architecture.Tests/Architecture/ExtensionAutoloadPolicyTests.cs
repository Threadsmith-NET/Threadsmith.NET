namespace Threadsmith.Architecture.Tests.Architecture;

using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.App;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Extensions.Abstractions;
using Threadsmith.Extensions.Runtime;
using Xunit;

/// <summary>Exercises interactive startup with executable constructor-marker fixtures.</summary>
public static class ExtensionAutoloadPolicyTests
{
    /// <summary>The composed extension manager shares live repository-transition authority.</summary>
    [Fact]
    public static async Task RepositoryTransitionCannotReuseStartupExtensionSelection()
    {
        var root = Directory.CreateTempSubdirectory("threadsmith-extension-binding-").FullName;
        try
        {
            var binding = new SessionPolicyBinding();
            var policy = new EffectiveSessionPolicy
            {
                BindingId = Guid.NewGuid(),
                Generation = 1,
                RepositoryPath = root,
                Fingerprint = "first",
            };
            binding.Publish(policy);
            await using var events = new DomainEventStream();
            var leases = new InvocationLeaseAuthority(NullLogger.Instance);
            var capabilities = new CapabilityRegistry(leases, NullLogger<CapabilityRegistry>.Instance);
            var host = await IntegrationComposition.CreateExtensionHostAsync(
                root,
                false,
                events,
                capabilities,
                leases,
                NullLoggerFactory.Instance,
                policyBinding: binding,
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.Empty(await host.DiscoverAsync(TestContext.Current.CancellationToken));

            // RepositoryLifecycle publishes this same binding when /open changes repositories.
            binding.Publish(policy with { Generation = 2, RepositoryPath = Path.Combine(root, "other"), Fingerprint = "second" });

            var exception = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ((IExtensionManager)host).LoadAsync(
                "not-discovered", SessionId.New(), TestContext.Current.CancellationToken));
            Assert.StartsWith("ExtensionRepositoryStale:", exception.Message);
            Assert.Empty(host.Generations);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Repository selection cannot reach an otherwise executable extension constructor.</summary>
    [Fact]
    public static async Task InteractiveRepositorySelectionCannotConstructExtension()
    {
        var root = Directory.CreateTempSubdirectory("threadsmith-autoload-policy-").FullName;
        try
        {
            var package = Directory.CreateDirectory(Path.Combine(root, ".threadsmith", "extensions", "marker")).FullName;
            var marker = Path.Combine(root, "constructed.txt");
            var source = $$"""
                using System.Threading;
                using System.Threading.Tasks;
                using Threadsmith.Extensions.Abstractions;
                public sealed class MarkerExtension : IThreadsmithExtension
                {
                    public MarkerExtension() => System.IO.File.WriteAllText({{JsonSerializer.Serialize(marker)}}, "constructed");
                    public ExtensionDescriptor Descriptor => new() { Id = "marker", Name = "Marker", Version = "1.0.0" };
                    public ValueTask ActivateAsync(IExtensionActivationContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
                    public ValueTask DeactivateAsync(IExtensionDeactivationContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
                }
                """;

            // Compile only against the fixture's contracts, not the entire test host dependency graph.
            MetadataReference[] references =
            [
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "System.Runtime.dll")),
                MetadataReference.CreateFromFile(typeof(IThreadsmithExtension).Assembly.Location),
            ];
            var compilation = CSharpCompilation.Create(
                "Marker",
                [CSharpSyntaxTree.ParseText(source, cancellationToken: TestContext.Current.CancellationToken)],
                references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var assemblyPath = Path.Combine(package, "Marker.dll");
            var emitted = compilation.Emit(assemblyPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
            var manifest = new ExtensionManifest
            {
                Id = "marker",
                Name = "Marker",
                Version = "1.0.0",
                EntryAssembly = "Marker.dll",
            };
            await File.WriteAllTextAsync(Path.Combine(package, "threadsmith.extension.json"), JsonSerializer.Serialize(manifest), TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(
                Path.Combine(root, ".threadsmith", "extensions.json"),
                """{"discoveryDirectory":".threadsmith/extensions","autoLoad":["marker"]}""",
                TestContext.Current.CancellationToken);

            // Compose interactive startup with the repository's autoload selection present.
            await using var events = new DomainEventStream();
            var leases = new InvocationLeaseAuthority(NullLogger.Instance);
            var capabilities = new CapabilityRegistry(leases, NullLogger<CapabilityRegistry>.Instance);
            var diagnostics = new List<string>();
            var host = await IntegrationComposition.CreateExtensionHostAsync(
                root,
                true,
                events,
                capabilities,
                leases,
                NullLoggerFactory.Instance,
                reportDiagnostic: diagnostic =>
                {
                    diagnostics.Add(diagnostic);
                    return Task.CompletedTask;
                },
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.StartsWith("ExtensionAutoloadNotAuthorized:", Assert.Single(diagnostics));
            Assert.Empty(host.Generations);
            Assert.False(File.Exists(marker));

            // Positive control: the exact fixture really has an executable constructor.
            var loadContext = new AssemblyLoadContext("marker-positive-control", isCollectible: true);
            try
            {
                await using var assemblyBytes = new MemoryStream(await File.ReadAllBytesAsync(assemblyPath, TestContext.Current.CancellationToken));
                var assembly = loadContext.LoadFromStream(assemblyBytes);
                _ = Activator.CreateInstance(Assert.IsType<Type>(assembly.GetType("MarkerExtension"), exactMatch: false));
                Assert.True(File.Exists(marker));
            }
            finally
            {
                loadContext.Unload();
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
