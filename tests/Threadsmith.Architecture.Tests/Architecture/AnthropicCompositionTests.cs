namespace Threadsmith.Architecture.Tests.Architecture;

using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Threadsmith.App;
using Threadsmith.Core;
using Threadsmith.Models;
using Threadsmith.Models.Anthropic;
using Threadsmith.Models.OpenAiCompatible;
using Threadsmith.Tools;
using Xunit;

/// <summary>Exercises actual composition ordering and credential authority with isolated SDK HTTP fixtures.</summary>
public sealed class AnthropicCompositionTests
{
    /// <summary>Hydration occurs once before explicit defaults and repository model policy are materialized.</summary>
    [Fact]
    public async Task OneTrustedDiscoveryFeedsIndependentCatalogsAndExplicitDefault()
    {
        // Arrange trusted discovery and a separate repository policy view.
        using var fixture = new Fixture();
        var id = AnthropicProfileIdentifiers.Create("primary", "claude-opus-5");
        fixture.WriteUser(new ModelProviderCatalogConfiguration
        {
            Providers = [Provider("primary")],
            DefaultProviderId = "primary",
            DefaultModelId = id,
        });
        fixture.WriteRepository(
            $$"""{"providers":[{"id":"primary","models":[{"id":"{{id.Value:D}}","name":"Repository Claude","defaultReasoningLevel":"low"}]}]}""");

        // Materialize both policy views from the same trusted discovery.
        var (ordinary, trusted) = await fixture.LoadAsync();

        // Assert that discovery is shared but policy views remain separate.
        Assert.Equal(1, fixture.Handler.Calls);
        Assert.Equal(SecretProviderTrust.UserOwned, Assert.Single(fixture.Secrets.Requests).MinimumTrust);
        Assert.Equal(id, ordinary?.DefaultModelId);
        Assert.Equal(id, trusted?.DefaultModelId);
        Assert.Equal("Repository Claude", Assert.Single(ordinary?.ModelCatalog.Profiles ?? []).Name);
        Assert.Equal("Fixture Claude [primary/claude-opus-5]", Assert.Single(trusted?.ModelCatalog.Profiles ?? []).Name);
        Assert.Equal(ReasoningLevel.Low, ordinary?.ModelCatalog.Profiles[0].DefaultReasoningLevel);
        Assert.Equal(ReasoningLevel.High, trusted?.ModelCatalog.Profiles[0].DefaultReasoningLevel);
        Assert.Equal("secrets:models:primary", ordinary?.ModelCatalog.Profiles[0].SecretKeyReference);
    }

    /// <summary>Repository-only discovery descriptors cannot cause privileged secret resolution or network access.</summary>
    [Fact]
    public async Task RepositoryOnlyProviderIsRejectedBeforeCredentialResolution()
    {
        using var fixture = new Fixture();
        var json = JsonSerializer.Serialize(new ModelProviderCatalogConfiguration { Providers = [Provider("repository")] }, fixture.Registry.CreateSerializerOptions());
        fixture.WriteRepository(json);
        await Assert.ThrowsAsync<InvalidOperationException>(fixture.LoadAsync);
        Assert.Empty(fixture.Secrets.Requests);
        Assert.Equal(0, fixture.Handler.Calls);
    }

    /// <summary>Unavailable optional discovery does not prevent unrelated configured models from materializing.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OptionalAnthropicOutagePreservesExistingProvider(bool missingKey)
    {
        // Arrange an unavailable optional provider beside a configured provider.
        using var fixture = new Fixture();
        fixture.Secrets.Available = !missingKey;
        fixture.Handler.Status = HttpStatusCode.ServiceUnavailable;
        var other = new OpenAiCompatibleProviderConfiguration
        {
            Id = "other",
            Name = "Existing",
            BaseUri = new Uri("https://other.example.test/v1/"),
            Models = [new OpenAiCompatibleModelConfiguration
            {
                Id = new ModelProfileId(Guid.Parse("6052b50b-57c6-426d-b91d-9ff48c27f80e")), Name = "Existing model", ModelId = "existing",
                ContextWindow = 32000, MaximumOutputTokens = 8192, Capabilities = new ModelCapabilitySet { Streaming = true },
                SensitiveDataPolicy = ModelSensitiveDataPolicy.Allowed,
            }
            ],
        };
        fixture.WriteUser(new ModelProviderCatalogConfiguration { Providers = [Provider("primary"), other] });

        // Act through catalog loading with optional discovery unavailable.
        var (ordinary, trusted) = await fixture.LoadAsync();

        // Assert that both views retain the unrelated model.
        Assert.Equal("Existing model", Assert.Single(ordinary?.ModelCatalog.Profiles ?? []).Name);
        Assert.Equal("Existing model", Assert.Single(trusted?.ModelCatalog.Profiles ?? []).Name);
        Assert.Equal(missingKey ? 0 : 1, fixture.Handler.Calls);
    }

    /// <summary>Disabled setup descriptors parse with defaults and do not resolve a key.</summary>
    [Fact]
    public async Task DisabledSetupDescriptorDoesNotDiscover()
    {
        using var fixture = new Fixture();
        fixture.WriteUser(new ModelProviderCatalogConfiguration { Providers = [Provider("primary") with { Enabled = false }] });
        var (ordinary, trusted) = await fixture.LoadAsync();
        Assert.Empty(ordinary?.ModelCatalog.Profiles ?? []);
        Assert.Empty(trusted?.ModelCatalog.Profiles ?? []);
        Assert.Empty(fixture.Secrets.Requests);
        Assert.Equal(0, fixture.Handler.Calls);
    }

    /// <summary>Repository provider policy cannot redirect a hydrated credentialed instance.</summary>
    [Theory]
    [InlineData("\"secretKeyReference\":\"secrets:other\"")]
    [InlineData("\"defaults\":{\"retryMaxAttempts\":20}")]
    [InlineData("\"modelOverrides\":[{\"modelId\":\"claude-opus-5\",\"enabled\":false}]")]
    [InlineData("\"enabled\":false")]
    public async Task RepositoryProviderPolicyIsRejected(string property)
    {
        using var fixture = new Fixture();
        fixture.WriteUser(new ModelProviderCatalogConfiguration { Providers = [Provider("primary")] });
        fixture.WriteRepository("{\"providers\":[{\"id\":\"primary\"," + property + "}]}");
        await Assert.ThrowsAsync<InvalidOperationException>(fixture.LoadAsync);
    }

    private static AnthropicProviderConfiguration Provider(string id)
    {
        return new AnthropicProviderConfiguration { Id = id, Name = "Anthropic " + id, SecretKeyReference = "secrets:models:" + id, Models = [] };
    }

    private sealed class Fixture : IDisposable, IModelProviderCatalogFiles
    {
        private readonly Dictionary<string, byte[]> _files = [];
        private readonly HttpClient _http;
        private readonly IConfigurationRoot _configuration = new ConfigurationBuilder().Build();

        internal Fixture()
        {
            // Only the path identities are needed; each fixture owns its catalog bytes.
            var directory = AppContext.BaseDirectory;
            Paths = new ConfigurationPaths
            {
                RepositoryRoot = directory,
                MachineConfiguration = Path.Combine(directory, "machine.json"),
                UserConfiguration = Path.Combine(directory, "user-config.json"),
                RepositoryConfigurationDirectory = directory,
                RepositoryConfigurationDirectoryExistedAtStartup = true,
                RepositoryConfiguration = Path.Combine(directory, "repo-config.json"),
                UserProviderCatalog = Path.Combine(directory, "user-providers.json"),
                RepositoryProviderCatalog = Path.Combine(directory, "repo-providers.json"),
                SessionConfiguration = Path.Combine(directory, "session.json"),
                SecretsConfiguration = Path.Combine(directory, "secrets.json"),
            };

            // Keep discovery under fixture control without a client deadline.
            _http = new HttpClient(Handler) { Timeout = Timeout.InfiniteTimeSpan };
        }

        internal ConfigurationPaths Paths { get; }

        internal ModelProviderRegistry Registry { get; } = new([new AnthropicProviderRegistration(), new OpenAiCompatibleProviderRegistration()]);

        internal DiscoveryHandler Handler { get; } = new();

        internal CapturingSecrets Secrets { get; } = new();

        public void Dispose()
        {
            _http.Dispose();
            (_configuration as IDisposable)?.Dispose();
        }

        public bool Exists(string path) => _files.ContainsKey(path);

        public long GetLength(string path) => _files[path].Length;

        public byte[] ReadAllBytes(string path) => _files[path];

        internal void WriteUser(ModelProviderCatalogConfiguration descriptor) =>
            _files[Paths.UserProviderCatalog] = JsonSerializer.SerializeToUtf8Bytes(descriptor, Registry.CreateSerializerOptions());

        internal void WriteRepository(string json) => _files[Paths.RepositoryProviderCatalog] = Encoding.UTF8.GetBytes(json);

        internal Task<(EffectiveModelProviderCatalog? Ordinary, EffectiveModelProviderCatalog? Trusted)> LoadAsync()
        {
            var storage = new ModelComposition.CatalogStorage(this, null, new FakeTimeProvider());
            return ModelComposition.LoadCatalogsAsync(_configuration, _configuration, Paths, new OpenAiCompatibleProviderRegistration(), Registry, NullLoggerFactory.Instance, Secrets, _http, null, storage, TestContext.Current.CancellationToken);
        }
    }

    private sealed class CapturingSecrets : ISecretResolver
    {
        internal bool Available { get; set; } = true;

        internal List<SecretResolutionRequest> Requests { get; } = [];

        public Task<SecretResolutionResult> ResolveAsync(SecretResolutionRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            return Task.FromResult(new SecretResolutionResult { Value = Available ? new SecretValue("fixture-" + request.Reference.CanonicalName) : null });
        }
    }

    private sealed class DiscoveryHandler : HttpMessageHandler
    {
        internal int Calls { get; private set; }

        internal HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Record the request before returning the controlled discovery response.
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;

            // Return the fixture catalog with the selected status.
            return Task.FromResult(new HttpResponseMessage(Status)
            {
                Content = new StringContent("""{"data":[{"id":"claude-opus-5","display_name":"Fixture Claude","created_at":"2026-07-24T00:00:00Z","type":"model","max_input_tokens":200000,"max_tokens":32000,"capabilities":null}],"has_more":false,"first_id":"claude-opus-5","last_id":"claude-opus-5"}""", Encoding.UTF8, "application/json"),
            });
        }
    }
}
