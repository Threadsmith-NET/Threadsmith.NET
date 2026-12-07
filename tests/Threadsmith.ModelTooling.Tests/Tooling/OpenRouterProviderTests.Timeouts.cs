namespace Threadsmith.ModelTooling.Tests.Tooling;

using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Threadsmith.Models;
using Threadsmith.Models.OpenAiCompatible.OpenRouter;
using Xunit;

public static partial class OpenRouterProviderTests
{
    /// <summary>Catalog deadlines govern both HTTP submission and response streaming.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static async Task ConfiguredTimeout_AppliesBeforeHeadersAndDuringStreaming(bool bodyRead)
    {
        // Load the model deadline from the same JSON contract as the user provider catalog.
        const string json = """
            {
              "providers": [{
                "type": "openrouter",
                "id": "router",
                "name": "Router",
                "secretKeyReference": "secrets:router",
                "models": [{
                  "type": "openrouter",
                  "id": "c09555b1-7a77-47be-90f3-020587705959",
                  "name": "GPT-6.1 Sol (OpenAI)",
                  "modelId": "vendor/model",
                  "contextWindow": 32000,
                  "maximumOutputTokens": 4000,
                  "capabilities": { "streaming": true, "toolCalls": true },
                  "timeoutSeconds": 600,
                  "retryMaxAttempts": 1
                }]
              }]
            }
            """;
        var registry = new ModelProviderRegistry([new OpenRouterProviderRegistration()]);
        var configuration = JsonSerializer.Deserialize<ModelProviderCatalogConfiguration>(json, registry.CreateSerializerOptions())!;
        var catalog = new EffectiveModelProviderCatalog(configuration, registry);
        var clock = new FakeTimeProvider();
        using var handler = new DeadlineProbeHandler(clock, bodyRead);
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var provider = new ConfiguredModelProvider(client, catalog, (_, _) => Task.FromResult<string?>("test-key"), timeProvider: clock);

        // Advance only virtual time at the selected HTTP boundary, never a wall-clock deadline.
        var error = await Assert.ThrowsAsync<ModelProviderTimeoutException>(() => CollectAsync(provider, Request(), []));

        // Neither the default two minutes nor a shorter transport timer may cancel this request.
        Assert.Equal(TimeSpan.FromSeconds(600), Assert.Single(catalog.ModelCatalog.Profiles).Timeout);
        Assert.Contains("00:10:00", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, handler.Calls);
    }

    private static void ProbeConfiguredDeadline(FakeTimeProvider clock, CancellationToken cancellationToken)
    {
        clock.Advance(TimeSpan.FromSeconds(120));
        Assert.False(cancellationToken.IsCancellationRequested);
        clock.Advance(TimeSpan.FromSeconds(479));
        Assert.False(cancellationToken.IsCancellationRequested);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(cancellationToken.IsCancellationRequested);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private sealed class DeadlineProbeHandler : HttpMessageHandler
    {
        private readonly FakeTimeProvider _clock;
        private readonly bool _bodyRead;

        public DeadlineProbeHandler(FakeTimeProvider clock, bool bodyRead)
        {
            _clock = clock;
            _bodyRead = bodyRead;
        }

        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            if (!_bodyRead)
            {
                ProbeConfiguredDeadline(_clock, cancellationToken);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new DeadlineProbeStream(_clock)),
            });
        }
    }

    private sealed class DeadlineProbeStream : MemoryStream
    {
        private readonly FakeTimeProvider _clock;

        public DeadlineProbeStream(FakeTimeProvider clock) => _clock = clock;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ProbeConfiguredDeadline(_clock, cancellationToken);
            return ValueTask.FromResult(0);
        }
    }
}
