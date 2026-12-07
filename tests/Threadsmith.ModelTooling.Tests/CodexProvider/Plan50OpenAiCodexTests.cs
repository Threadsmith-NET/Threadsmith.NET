namespace Threadsmith.ModelTooling.Tests.CodexProvider;

using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Threadsmith.Core;
using Threadsmith.Models;
using Threadsmith.Models.OpenAiCodex;
using Threadsmith.Tools;
using Xunit;

/// <summary>Plan 50 native Codex provider and OAuth acceptance coverage.</summary>
public sealed class Plan50OpenAiCodexTests
{
    private const string ProviderInstructions =
        "You are Threadsmith.NET's coding model. Follow the host-owned tool and repository policy.";

    /// <summary>Expired-token refresh propagates cancellation after the HTTP request has started.</summary>
    [Fact]
    public async Task TokenRefresh_HangingEndpoint_ObservesBoundedCancellation()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), $"threadsmith-codex-cancel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "token.json");
            await File.WriteAllTextAsync(path, "{\"AccessToken\":\"old\",\"RefreshToken\":\"refresh\",\"ExpiresAt\":\"2020-01-01T00:00:00Z\"}", token);
            using var handler = new HangingHandler();
            using var oauth = new OpenAiCodexOAuthManager(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, path);
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
            var refresh = oauth.GetAccessTokenAsync(caller.Token);

            // Cancel only after the refresh has reached the HTTP boundary.
            await handler.Started.Task.WaitAsync(token);
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh.WaitAsync(token));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Catalog support alone must not select priority on the wire.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Provider_ServiceTierRequiresOptInEvenWhenAdvertised(bool requestPriority)
    {
        using var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("data: {\"type\":\"response.completed\",\"response\":{}}\n", Encoding.UTF8, "text/event-stream"),
        });
        var provider = await CreateProviderAsync(handler, "token", requestPriority: requestPriority, advertisedTier: "priority");
        var cancellationToken = TestContext.Current.CancellationToken;

        await provider.StreamAsync(CreateStreamRequest(), cancellationToken).ToListAsync(cancellationToken);

        using var payload = JsonDocument.Parse(handler.RequestBody!);
        Assert.Equal(requestPriority, payload.RootElement.TryGetProperty("service_tier", out var tier));
        if (requestPriority)
        {
            Assert.Equal("priority", tier.GetString());
        }
    }

    /// <summary>An unsupported opt-in must not submit a normal request instead.</summary>
    [Fact]
    public async Task Provider_ServiceTierRejectsUnsupportedPriorityBeforeSending()
    {
        using var handler = new RecordingHandler(_ => throw new InvalidOperationException("Unexpected submission."));

        var error = await Assert.ThrowsAsync<ModelProviderException>(() => CreateProviderAsync(handler, "token", requestPriority: true));

        Assert.Contains("does not advertise priority", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, handler.RequestCount);
    }

    /// <summary>Response body timeout failures remain distinct from explicit caller cancellation.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Provider_ResponseStreamClassifiesTimeoutAndCallerCancellation(bool callerCancels)
    {
        var token = TestContext.Current.CancellationToken;
        await using var stream = new WaitingResponseStream { SimulateTimeout = !callerCancels };
        using var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) });
        var provider = await CreateProviderAsync(handler, "token");
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        var response = provider.StreamAsync(CreateStreamRequest(), caller.Token).ToListAsync(caller.Token).AsTask();
        await stream.Started.Task.WaitAsync(token);
        if (callerCancels)
        {
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => response.WaitAsync(token));
        }
        else
        {
            var failure = await Assert.ThrowsAsync<ModelProviderTimeoutException>(() => response.WaitAsync(token));
            Assert.Contains("timed out", failure.Message, StringComparison.Ordinal);
        }

        Assert.Equal(1, handler.RequestCount);
    }

    /// <summary>Common preferences refresh the real Codex HTTP schema without replacing the provider or run.</summary>
    [Theory]
    [InlineData("ask_user")]
    [InlineData("ordinary_default_off")]
    public async Task CommonToggleRefreshesOutboundSchemaWithoutRestart(string toolId)
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "codex-tool-toggle-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, ".threadsmith", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var definition = new ToolDefinition { Id = toolId, Version = "1", Description = "Synthetic fixture", InputSchema = new("input", 1, "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}"), OutputSchema = new("output", 1, "{\"type\":\"string\"}"), EnabledByDefault = false };
            var state = new ToolStateManager([definition], new ConfigurationBuilder().Build(), path);
            var handler = new RecordingHandler(_ => StreamingResponse());
            var provider = await CreateProviderAsync(handler, "synthetic-token");
            var request = CreateStreamRequest();
            foreach (var enabled in new[] { false, true, false, true })
            {
                if (enabled)
                {
                    await state.EnableAsync(toolId, token);
                }
                else
                {
                    await state.DisableAsync(toolId, token);
                }

                request = WithCapacity(request with { Tools = state.IsEnabled(toolId) ? [new ModelToolDefinition { Name = definition.Id, Description = definition.Description, ArgumentsJsonSchema = definition.InputSchema.JsonSchema }] : [] });
                _ = await provider.StreamAsync(request, token).ToListAsync(token);
                using var body = JsonDocument.Parse(handler.RequestBody!);
                Assert.Equal(enabled, body.RootElement.TryGetProperty("tools", out var tools));
                if (enabled)
                {
                    Assert.Equal(toolId, Assert.Single(tools.EnumerateArray()).GetProperty("name").GetString());
                }
            }

            Assert.Equal(4, handler.RequestCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Authenticated discovery projects every distinct model returned by the backend.</summary>
    [Fact]
    public async Task Discovery_ProjectsEveryReturnedModelWithoutCompiledList()
    {
        const string response = """
            {"models":[
              {"slug":"codex-a","display_name":"Codex A","context_window":128000,"default_reasoning_level":"medium","supported_reasoning_levels":[{"effort":"low"},{"effort":"medium"}]},
              {"slug":"gpt-6-astra","display_name":"GPT-6-Astra","max_context_window":1050000,"default_reasoning_level":"xhigh","supported_reasoning_levels":[{"effort":"low"},{"effort":"medium"},{"effort":"high"},{"effort":"xhigh"},{"effort":"max"}]}
            ]}
            """;
        var handler = new RecordingHandler(_ => JsonResponse(response));
        var client = new OpenAiCodexCatalogClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow));

        var catalog = await client.DiscoverAsync(
            CreateJwt("account-1"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, catalog.Models.Count);
        Assert.All(catalog.Models, model => Assert.Equal(600, model.TimeoutSeconds));
        var astra = Assert.Single(catalog.Models, model => model is OpenAiCodexModelConfiguration codex
            && codex.ModelId == "gpt-6-astra");
        Assert.Equal("GPT-6-Astra", astra.Name);
        Assert.Equal(1_050_000, astra.ContextWindow);
        Assert.Equal(new ReasoningLevel("xhigh"), astra.DefaultReasoningLevel);
        Assert.Contains(new ReasoningLevel("max"), astra.SupportedReasoningLevels);
        Assert.Contains("client_version=0.155.1", handler.Request?.RequestUri?.Query, StringComparison.Ordinal);
        Assert.Equal("account-1", handler.Request?.Headers.GetValues("ChatGPT-Account-Id").Single());
    }

    /// <summary>An unavailable release service does not prevent authenticated model discovery.</summary>
    [Fact]
    public async Task Discovery_UsesKnownVersionWhenReleaseLookupFails()
    {
        var handler = new RecordingHandler(request => request.RequestUri?.Host == "api.github.com"
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : JsonResponse("{\"models\":[{\"slug\":\"gpt-5.6-sol\"}]}"));
        var client = new OpenAiCodexCatalogClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow));

        var catalog = await client.DiscoverAsync("not-a-jwt", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, handler.RequestCount);
        Assert.Contains("client_version=0.155.1", handler.Request?.RequestUri?.Query, StringComparison.Ordinal);
        Assert.Single(catalog.Models);
    }

    /// <summary>Discovery requires the source-backed Codex backend model slug.</summary>
    [Fact]
    public async Task Discovery_MissingSlug_ReturnsActionableDiagnostic()
    {
        var client = new OpenAiCodexCatalogClient(
            new HttpClient(new RecordingHandler(_ => JsonResponse(
            "{\"models\":[{\"id\":\"codex-id\",\"display_name\":\"Only Display\"}]}")))
            { Timeout = Timeout.InfiniteTimeSpan },
            timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => client.DiscoverAsync(
            "not-a-jwt",
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal("The Codex model response did not contain any usable model identifiers.", exception.Message);
        Assert.DoesNotContain("codex-id", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Only Display", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>Catalog snapshots contain metadata only and round-trip dynamic models.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CatalogCache_RoundTripsDynamicModelsWithoutToken(bool relativePath)
    {
        var root = Path.Combine(Path.GetTempPath(), $"threadsmith-codex-{Guid.NewGuid():N}");
        var absolutePath = Path.Combine(root, "models.json");
        var path = relativePath ? Path.GetRelativePath(Environment.CurrentDirectory, absolutePath) : absolutePath;
        var cache = new OpenAiCodexCatalogCache(path);
        var configuration = await new OpenAiCodexCatalogClient(
            new HttpClient(new RecordingHandler(_ => JsonResponse(
                "{\"models\":[{\"slug\":\"dynamic\",\"display_name\":\"Dynamic\",\"context_window\":128000,\"service_tiers\":[{\"id\":\"priority\"}]}]}")))
            { Timeout = Timeout.InfiniteTimeSpan },
            timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow))
            .DiscoverAsync("not-a-jwt", cancellationToken: TestContext.Current.CancellationToken);

        try
        {
            await cache.SaveAsync(configuration, TestContext.Current.CancellationToken);
            var loaded = await cache.LoadAsync(TestContext.Current.CancellationToken);

            var discovered = Assert.IsType<OpenAiCodexModelConfiguration>(Assert.Single(loaded?.Models ?? []));
            Assert.Equal("dynamic", discovered.ModelId);
            Assert.True(discovered.SupportsPriorityTier);
            Assert.DoesNotContain("not-a-jwt", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken), StringComparison.Ordinal);
            using var payload = JsonDocument.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
            Assert.Equal(3, payload.RootElement.GetProperty("SchemaVersion").GetInt32());
            Assert.Equal("dynamic", payload.RootElement.GetProperty("Models")[0].GetProperty("ModelId").GetString());

            // Replace and restore the snapshot to exercise metadata updates in both directions.
            var replacement = configuration with { Models = [discovered with { Name = "Replacement", SupportsPriorityTier = false }] };
            await cache.SaveAsync(replacement, TestContext.Current.CancellationToken);
            var refreshed = Assert.IsType<OpenAiCodexModelConfiguration>(Assert.Single((await cache.LoadAsync(TestContext.Current.CancellationToken))!.Models));
            Assert.Equal("Replacement", refreshed.Name);
            Assert.False(refreshed.SupportsPriorityTier);
            await cache.SaveAsync(configuration, TestContext.Current.CancellationToken);
            Assert.True(Assert.IsType<OpenAiCodexModelConfiguration>(Assert.Single((await cache.LoadAsync(TestContext.Current.CancellationToken))!.Models)).SupportsPriorityTier);

            // Preserve the published snapshot when a subsequent save is already canceled.
            var previous = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
            using var canceled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            await canceled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.SaveAsync(configuration, canceled.Token));
            Assert.Equal(previous, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
            Assert.Empty(Directory.GetFiles(root, "*.tmp"));

            await cache.ClearAsync();
            Assert.Null(await cache.LoadAsync(TestContext.Current.CancellationToken));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>Filename-only paths remain unsupported without silently broadening the cache path contract.</summary>
    [Fact]
    public async Task CatalogCache_FilenameOnlyPathRetainsRejection()
    {
        var path = $"threadsmith-codex-{Guid.NewGuid():N}.json";
        var cache = new OpenAiCodexCatalogCache(path);
        var configuration = new OpenAiCodexProviderConfiguration
        {
            Id = "openai-codex",
            Name = "OpenAI Codex",
            Models = [],
        };

        await Assert.ThrowsAsync<ArgumentException>(() => cache.SaveAsync(configuration, TestContext.Current.CancellationToken));

        Assert.False(File.Exists(path));
        Assert.Empty(Directory.GetFiles(Environment.CurrentDirectory, path + "*"));
    }

    /// <summary>Malformed catalog payloads are ignored before model projection.</summary>
    [Theory]
    [InlineData("{\"SchemaVersion\":1,\"Models\":null}")]
    [InlineData("{\"SchemaVersion\":1,\"Models\":[{}]}")]
    public async Task CatalogCache_MalformedPayload_ReturnsNull(string payload)
    {
        var root = Path.Combine(Path.GetTempPath(), $"threadsmith-codex-cache-{Guid.NewGuid():N}");
        var path = Path.Combine(root, "models.json");
        Directory.CreateDirectory(root);

        try
        {
            await File.WriteAllTextAsync(path, payload, TestContext.Current.CancellationToken);
            var cache = new OpenAiCodexCatalogCache(path);

            var loaded = await cache.LoadAsync(TestContext.Current.CancellationToken);

            Assert.Null(loaded);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Browser OAuth uses protected OpenAI authorities, PKCE, state, and loopback only.</summary>
    [Fact]
    public void BrowserChallenge_IsProtectedAndRejectsNonLoopbackRedirect()
    {
        var challenge = OpenAiCodexOAuthManager.CreateBrowserChallenge(
            new Uri("http://localhost:1455/auth/callback"));

        Assert.Equal("auth.openai.com", challenge.AuthorizationUri.Host);
        Assert.Contains("code_challenge_method=S256", challenge.AuthorizationUri.Query, StringComparison.Ordinal);
        Assert.Contains("state=", challenge.AuthorizationUri.Query, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => OpenAiCodexOAuthManager.CreateBrowserChallenge(
            new Uri("https://attacker.example/callback")));
    }

    /// <summary>Browser completion validates state, exchanges through the protected token endpoint, and persists independently.</summary>
    [Fact]
    public async Task BrowserCompletion_ValidatesStateAndStoresThreadsmithGrant()
    {
        var root = Path.Combine(Path.GetTempPath(), $"threadsmith-codex-oauth-{Guid.NewGuid():N}");
        var path = Path.Combine(root, "token.json");
        var handler = new RecordingHandler(_ => JsonResponse(
            "{\"access_token\":\"access-value\",\"refresh_token\":\"refresh-value\",\"expires_in\":3600}"));
        using var oauth = new OpenAiCodexOAuthManager(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, path);
        var challenge = OpenAiCodexOAuthManager.CreateBrowserChallenge(
            new Uri("http://localhost:1455/auth/callback"));

        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => oauth.CompleteBrowserAsync(
                challenge,
                new Uri("http://localhost:1455/auth/callback?code=secret-code&state=wrong"),
                TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<InvalidOperationException>(() => oauth.CompleteBrowserAsync(
                challenge,
                new Uri($"http://localhost:1455/other?code=secret-code&state={challenge.State}"),
                TestContext.Current.CancellationToken));

            // Complete the valid callback after rejecting the state and redirect mismatches.
            await oauth.CompleteBrowserAsync(
                challenge,
                new Uri($"http://localhost:1455/auth/callback?code=secret-code&state={challenge.State}"),
                TestContext.Current.CancellationToken);

            Assert.Equal("access-value", await oauth.GetAccessTokenAsync(TestContext.Current.CancellationToken));
            Assert.Equal("auth.openai.com", handler.Request?.RequestUri?.Host);
            Assert.DoesNotContain("secret-code", handler.Request?.RequestUri?.AbsoluteUri ?? string.Empty, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>Malformed credential JSON reports an unauthenticated status without throwing.</summary>
    [Fact]
    public async Task AuthenticationStatus_MalformedCredentialPayload_IsUnauthenticated()
    {
        var root = Path.Combine(Path.GetTempPath(), $"threadsmith-codex-status-{Guid.NewGuid():N}");
        var path = Path.Combine(root, "token.json");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(path, "{}", TestContext.Current.CancellationToken);
        using var oauth = new OpenAiCodexOAuthManager(new HttpClient(new RecordingHandler(_ => JsonResponse("{}"))) { Timeout = Timeout.InfiniteTimeSpan }, path);

        try
        {
            var status = await oauth.GetStatusAsync(TestContext.Current.CancellationToken);

            Assert.False(status.IsAuthenticated);
            Assert.Null(status.ExpiresAt);
            Assert.Null(status.AccountId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Native Responses requests and SSE events remain provider-neutral at the project boundary.</summary>
    [Theory]
    [InlineData("high")]
    [InlineData("xhigh")]
    [InlineData("provider-Custom")]
    public async Task Provider_UsesResponsesAndNormalizesTextReasoningToolAndUsage(string reasoning)
    {
        const string stream = """
            data: {"type":"response.reasoning_summary_text.delta","delta":"think"}

            data: {"type":"response.output_text.delta","delta":"answer"}

            data: {"type":"response.output_item.done","item":{"type":"function_call","name":"read","arguments":"{\"path\":\"a.cs\"}"}}

            data: {"type":"response.completed","response":{"usage":{"input_tokens":10,"output_tokens":4,"input_tokens_details":{"cached_tokens":3}}}}

            data: [DONE]

            """;
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(stream, Encoding.UTF8, "text/event-stream"),
        });
        var configuration = await new OpenAiCodexCatalogClient(
            new HttpClient(new RecordingHandler(_ => JsonResponse(
                $$"""{"models":[{"slug":"dynamic","display_name":"Dynamic","context_window":128000,"default_reasoning_level":"{{reasoning}}","supported_reasoning_levels":["{{reasoning}}"]}]}""")))
            { Timeout = Timeout.InfiniteTimeSpan },
            timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow))
            .DiscoverAsync("token", cancellationToken: TestContext.Current.CancellationToken);
        var registration = new OpenAiCodexProviderRegistration();
        var effectiveCatalog = new EffectiveModelProviderCatalog(
            new ModelProviderCatalogConfiguration { Providers = [configuration] },
            new ModelProviderRegistry([registration]));
        var profile = Assert.Single(effectiveCatalog.ModelCatalog.Profiles);
        Assert.False(profile.EnforcesRequestOutputTokenLimit);
        Assert.Equal(
            new ModelProviderInstructionAsset
            {
                SectionId = "provider-openai-codex-instructions",
                PromptFileName = PromptFileNames.ProviderOpenAiCodexInstructions,
            },
            registration.ProviderInstructionAsset);
        Assert.Equal(registration.ProviderInstructionAsset, profile.ProviderInstructionAsset);
        var provider = registration.CreateProvider(new ModelProviderActivationContext
        {
            TimeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow),
            HttpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
            Profile = profile,
            ProviderConfiguration = configuration,
            ModelConfiguration = Assert.Single(configuration.Models),
            ResolvedSecret = CreateJwt("account-2"),
        });

        var cacheAffinityId = Guid.NewGuid();
        var streamRequest = WithCapacity(new ModelStreamRequest
        {
            RunId = RunId.New(),
            CacheAffinityId = cacheAffinityId,
            Input = "hello",
            ReasoningLevel = new ReasoningLevel(reasoning),
            MaximumOutputTokens = 4096,
            AllowMultipleToolCalls = true,
            Tools =
            [
                new ModelToolDefinition
                {
                    Name = "read",
                    Description = "Read",
                    ArgumentsJsonSchema = "{\"type\":\"object\"}",
                    PreferStrictArguments = true,
                },
            ],
        });
        var chunks = await provider.StreamAsync(
            streamRequest,
            TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);

        Assert.Contains(chunks, chunk => chunk.Reasoning == "think");
        Assert.Contains(chunks, chunk => chunk.Text == "answer");
        Assert.Contains(chunks, chunk => chunk.Output is ToolRequestModelOutput { ToolName: "read" });
        var usage = Assert.IsType<ModelUsage>(
            Assert.Single(chunks, chunk => chunk.Usage is not null).Usage);
        Assert.Equal(10, usage.InputTokens);
        Assert.Equal(4, usage.OutputTokens);
        Assert.Equal(3, usage.Cache?.CacheReadTokens);
        Assert.Equal(CacheReadInputSemantics.IncludedInInput, usage.Cache?.ReadInputSemantics);
        Assert.Equal(OpenAiCodexProviderRegistration.ResponsesEndpoint, handler.Request?.RequestUri);
        var expectedCacheAffinityKey = cacheAffinityId.ToString("D");
        Assert.Equal(expectedCacheAffinityKey, handler.Request?.Headers.GetValues("session-id").Single());
        var clientRequestId = Assert.Single(handler.ClientRequestIds);
        Assert.True(Guid.TryParseExact(clientRequestId, "D", out _));
        Assert.NotEqual(expectedCacheAffinityKey, clientRequestId);
        var requestBody = handler.RequestBody ?? string.Empty;
        Assert.Contains("\"model\":\"dynamic\"", requestBody, StringComparison.Ordinal);
        Assert.Contains($"\"effort\":\"{reasoning}\"", requestBody, StringComparison.Ordinal);
        Assert.Contains("\"strict\":true", requestBody, StringComparison.Ordinal);
        Assert.Contains("\"parallel_tool_calls\":true", requestBody, StringComparison.Ordinal);
        Assert.Contains("\"additionalProperties\":false", requestBody, StringComparison.Ordinal);
        Assert.DoesNotContain("\"max_output_tokens\"", requestBody, StringComparison.Ordinal);
        using (var document = JsonDocument.Parse(requestBody))
        {
            Assert.Equal(
                ProviderInstructions,
                document.RootElement.GetProperty("instructions").GetString());
            Assert.Equal(
                expectedCacheAffinityKey,
                document.RootElement.GetProperty("prompt_cache_key").GetString());
        }

        // Reuse the request to exercise optional tool controls independently of response normalization.
        var ordinaryTool = Assert.Single(streamRequest.Tools) with { PreferStrictArguments = false };
        _ = await provider.StreamAsync(
            WithCapacity(streamRequest with { Tools = [ordinaryTool] }),
            TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);

        Assert.Contains("\"strict\":false", handler.RequestBody ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("\"strict\":true", handler.RequestBody ?? string.Empty, StringComparison.Ordinal);

        _ = await provider.StreamAsync(
            streamRequest with { AllowMultipleToolCalls = false },
            TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);

        Assert.Contains(
            "\"parallel_tool_calls\":false",
            handler.RequestBody ?? string.Empty,
            StringComparison.Ordinal);

        _ = await provider.StreamAsync(
            streamRequest with { AllowMultipleToolCalls = null },
            TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);

        Assert.DoesNotContain(
            "\"parallel_tool_calls\"",
            handler.RequestBody ?? string.Empty,
            StringComparison.Ordinal);

        // Remove explicit cache affinity to exercise the run-scoped fallback on the wire.
        var fallbackRunId = RunId.New();
        _ = await provider.StreamAsync(
            streamRequest with { RunId = fallbackRunId, CacheAffinityId = null },
            TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);
        var fallbackKey = fallbackRunId.Value.ToString("D");
        Assert.Equal(fallbackKey, handler.Request?.Headers.GetValues("session-id").Single());
        Assert.NotEqual(clientRequestId, handler.ClientRequestIds[^1]);
        using var fallbackBody = JsonDocument.Parse(handler.RequestBody ?? string.Empty);
        Assert.Equal(fallbackKey, fallbackBody.RootElement.GetProperty("prompt_cache_key").GetString());
    }

    /// <summary>Final Responses usage retains optional reasoning without changing output totals.</summary>
    [Theory]
    [InlineData("null", null)]
    [InlineData("{}", null)]
    [InlineData("[]", null)]
    [InlineData("{\"reasoning_tokens\":null}", null)]
    [InlineData("{\"reasoning_tokens\":0}", 0L)]
    [InlineData("{\"reasoning_tokens\":7}", 7L)]
    [InlineData("{\"reasoning_tokens\":-1}", null)]
    [InlineData("{\"reasoning_tokens\":11}", null)]
    [InlineData("{\"reasoning_tokens\":\"7\"}", null)]
    public async Task Provider_ReasoningUsagePreservesMissingAndZero(string details, long? expected)
    {
        using var document = JsonDocument.Parse(details);
        var stream = "data: " + JsonSerializer.Serialize(new
        {
            type = "response.completed",
            response = new { usage = new { input_tokens = 100, output_tokens = 10, output_tokens_details = document.RootElement } },
        }) + "\n\ndata: [DONE]\n\n";
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(stream, Encoding.UTF8, "text/event-stream"),
        });
        var provider = await CreateProviderAsync(handler, "token");
        var chunks = await provider.StreamAsync(CreateStreamRequest(), TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);
        var usage = Assert.Single(chunks, chunk => chunk.Usage is not null).Usage!;
        Assert.Equal(100, usage.InputTokens);
        Assert.Equal(10, usage.OutputTokens);
        Assert.Equal(expected, usage.ReasoningTokens);
    }

    /// <summary>One Codex response can return multiple tool calls while the request keeps parallel execution enabled.</summary>
    [Fact]
    public async Task Provider_BatchedToolCalls_PreserveModelOrderAndParallelAllowance()
    {
        const string stream = """
            data: {"type":"response.output_item.done","item":{"type":"function_call","name":"read_first","arguments":"{\"path\":\"a.cs\"}"}}

            data: {"type":"response.output_item.done","item":{"type":"function_call","name":"read_second","arguments":"{\"path\":\"b.cs\"}"}}

            data: {"type":"response.completed","response":{}}

            data: [DONE]

            """;
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(stream, Encoding.UTF8, "text/event-stream"),
        });
        var provider = await CreateProviderAsync(handler, "token");
        var request = WithCapacity(CreateStreamRequest() with
        {
            AllowMultipleToolCalls = true,
            Tools =
            [
                CreateReadTool("read_first"),
                CreateReadTool("read_second"),
            ],
        });

        var chunks = await provider.StreamAsync(
            request,
            TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);

        var calls = chunks
            .Select(chunk => chunk.Output)
            .OfType<ToolRequestModelOutput>()
            .ToArray();
        Assert.Equal(["read_first", "read_second"], calls.Select(call => call.ToolName));
        Assert.Equal(["{\"path\":\"a.cs\"}", "{\"path\":\"b.cs\"}"], calls.Select(call => call.ArgumentsJson));
        using var document = JsonDocument.Parse(handler.RequestBody ?? string.Empty);
        Assert.True(document.RootElement.GetProperty("parallel_tool_calls").GetBoolean());
        Assert.Equal(2, document.RootElement.GetProperty("tools").GetArrayLength());
        Assert.All(
            document.RootElement.GetProperty("tools").EnumerateArray(),
            tool => Assert.Equal(
                "Repository-relative file path.",
                tool.GetProperty("parameters").GetProperty("properties").GetProperty("path").GetProperty("description").GetString()));
    }

    /// <summary>Codex JSON rejection details expose only safe structured identifiers.</summary>
    [Fact]
    public async Task Provider_BadRequest_PreservesStructuredErrorDetail()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                "{\"error\":{\"code\":\"invalid_request\",\"param\":\"max_output_tokens\",\"message\":\"Capacity detail for credential-canary\"}}",
                Encoding.UTF8,
                "application/json"),
        });
        var provider = await CreateProviderAsync(handler, "credential-canary");

        var exception = await Assert.ThrowsAsync<ModelProviderException>(async () =>
            await provider.StreamAsync(
                CreateStreamRequest(),
                TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Capacity detail for [REDACTED]" + Environment.NewLine + "HTTP 400 · Code: invalid_request · Parameter: max_output_tokens", exception.Message);
    }

    /// <summary>Streaming failures retain the same safe identifiers as HTTP rejections.</summary>
    [Theory]
    [InlineData("response.failed", true)]
    [InlineData("error", false)]
    [InlineData("response.incomplete", true)]
    public async Task Provider_StreamFailure_PreservesSafeExplanation(string type, bool nested)
    {
        const string error = "{\"code\":\"invalid_request\",\"param\":\"input\",\"message\":\"Capacity detail for credential-canary\"}";
        var body = nested ? "{\"response\":{\"usage\":{\"input_tokens\":10,\"output_tokens\":2,\"input_tokens_details\":null},\"error\":" + error + "},\"type\":\"" + type + "\"}" : "{\"error\":" + error + ",\"type\":\"" + type + "\"}";
        var stream = "data: " + body + "\n\n";
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(stream, Encoding.UTF8, "text/event-stream"),
        });
        var provider = await CreateProviderAsync(handler, "credential-canary");
        var exception = await Assert.ThrowsAsync<ModelProviderException>(async () =>
            await provider.StreamAsync(CreateStreamRequest(), TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Capacity detail for [REDACTED]" + Environment.NewLine + "Code: invalid_request · Parameter: input", exception.Message);
    }

    /// <summary>Distinguishes a confirmed text cutoff from an uncertain tool response.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("response.function_call_arguments.delta")]
    [InlineData("response.custom_tool_call_input.delta")]
    public async Task IncompleteOutputLimitClassifiesOnlyText(string? pendingToolEvent)
    {
        var token = TestContext.Current.CancellationToken;
        var stream = "data: {\"type\":\"response.output_text.delta\",\"delta\":\"partial\"}\n\n"
            + (pendingToolEvent is null ? string.Empty : $"data: {JsonSerializer.Serialize(new { type = pendingToolEvent, delta = "{" })}\n\n")
            + "data: {\"type\":\"response.incomplete\",\"response\":{\"incomplete_details\":{\"reason\":\"max_output_tokens\"}}}\n\n";
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(stream, Encoding.UTF8, "text/event-stream"),
        });
        var provider = await CreateProviderAsync(handler, "fixture");
        var chunks = new List<ModelChunk>();
        var error = await Assert.ThrowsAsync<ModelProviderException>(async () =>
        {
            await foreach (var chunk in provider.StreamAsync(CreateStreamRequest(), token))
            {
                chunks.Add(chunk);
            }
        });
        Assert.Equal(pendingToolEvent is null, error.IsTextOutputLimit);
        Assert.Contains(chunks, chunk => chunk.Text == "partial");
        Assert.DoesNotContain(chunks, chunk => chunk.Output is not null);
    }

    /// <summary>A configured byte limit rejects oversized output independently of the model token ceiling.</summary>
    [Fact]
    public async Task Provider_RequestOutputCeiling_RejectsOversizedStream()
    {
        const string stream = "data: {\"type\":\"response.output_text.delta\",\"delta\":\"12345\"}\n\n";
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(stream, Encoding.UTF8, "text/event-stream"),
        });
        var provider = await CreateProviderAsync(handler, "token", configureProfile: profile => profile with { MaximumStreamedBytes = 4 });

        var exception = await Assert.ThrowsAsync<ModelProviderException>(async () =>
            await provider.StreamAsync(
                CreateStreamRequest(),
                TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken));

        Assert.Contains("stream limit of 4 bytes", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>Codex completion is not rejected for exceeding a reserve the endpoint cannot enforce.</summary>
    [Fact]
    public async Task Provider_OutputReserveDoesNotRejectCompletedResponse()
    {
        const string stream = """
            data: {"type":"response.output_text.delta","delta":"abcdefghij"}

            data: {"type":"response.completed","response":{"usage":{"input_tokens":3,"output_tokens":5}}}

            """;
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(stream, Encoding.UTF8, "text/event-stream"),
        });
        var provider = await CreateProviderAsync(handler, "token", configureProfile: profile => profile with { MaximumStreamedBytes = 10 });
        var chunks = await provider.StreamAsync(
            WithCapacity(CreateStreamRequest() with { MaximumOutputTokens = 4 }),
            TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal("abcdefghij", string.Concat(chunks.Select(chunk => chunk.Text)));
        Assert.Equal(5, Assert.Single(chunks, chunk => chunk.Usage is not null).Usage?.OutputTokens);
        Assert.Equal(ModelFinishReason.Stop, chunks[^1].FinishReason);
    }

    /// <summary>Rejected output still reports consumed tokens before enforcing the configured profile maximum.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Provider_ReportedOutputTokensRespectProfileMaximum(bool incomplete)
    {
        const string text = "data: {\"type\":\"response.output_text.delta\",\"delta\":\"partial\"}\n\n";
        const string usageJson = "\"usage\":{\"input_tokens\":3,\"output_tokens\":5}";
        var stream = incomplete
            ? text + "data: {\"type\":\"response.incomplete\",\"response\":{\"incomplete_details\":{\"reason\":\"max_output_tokens\"}," + usageJson + "}}\n\n"
            : "data: {\"type\":\"response.completed\",\"response\":{" + usageJson + "}}\n\n";
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(stream, Encoding.UTF8, "text/event-stream"),
        });
        var provider = await CreateProviderAsync(handler, "token", configureProfile: profile => profile with
        {
            MaximumOutputTokens = 4,
            RequestOutputTokenReserve = 4,
        });
        var chunks = new List<ModelChunk>();
        var exception = await Assert.ThrowsAsync<ModelProviderException>(async () =>
        {
            await foreach (var chunk in provider.StreamAsync(
                WithCapacity(CreateStreamRequest() with { MaximumOutputTokens = 4 }),
                TestContext.Current.CancellationToken))
            {
                chunks.Add(chunk);
            }
        });

        Assert.Contains("profile output-token maximum", exception.Message, StringComparison.Ordinal);
        Assert.False(exception.IsTextOutputLimit);
        var usageChunk = Assert.Single(chunks, chunk => chunk.Usage is not null);
        Assert.Equal(incomplete, usageChunk.IsInterruptedUsage);
        var usage = Assert.IsType<ModelUsage>(usageChunk.Usage);
        Assert.Equal(3, usage.InputTokens);
        Assert.Equal(5, usage.OutputTokens);
    }

    /// <summary>Configured finite tool-call limits reject excess calls and allow larger requested limits.</summary>
    [Theory]
    [InlineData(1, 2, true)]
    [InlineData(300, 257, false)]
    public async Task Provider_ToolCallCountUsesConfiguredLimit(int maximum, int count, bool rejected)
    {
        var stream = string.Join("\n\n", Enumerable.Range(0, count).Select(_ => "data: " + JsonSerializer.Serialize(new
        {
            type = "response.output_item.done",
            item = new { type = "function_call", name = "inspect", arguments = "{}" },
        }))) + "\n\ndata: {\"type\":\"response.completed\"}\n\n";
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(stream, Encoding.UTF8, "text/event-stream"),
        });
        var provider = await CreateProviderAsync(handler, "token", configureProfile: profile => profile with { MaximumToolCalls = maximum });
        var request = WithCapacity(CreateStreamRequest() with
        {
            Tools = [new ModelToolDefinition { Name = "inspect", Description = "Inspect source.", ArgumentsJsonSchema = "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}" }],
        });
        if (rejected)
        {
            await Assert.ThrowsAsync<ModelProviderException>(async () =>
                await provider.StreamAsync(request, TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken));
        }
        else
        {
            var chunks = await provider.StreamAsync(request, TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);
            Assert.Equal(count, chunks.Count(chunk => chunk.Output is ToolRequestModelOutput));
        }
    }

    /// <summary>Provider-unsafe canonical tool ids use reversible wire aliases and return canonical ids.</summary>
    [Fact]
    public async Task Provider_ProviderUnsafeToolNames_AreAliasedAndMappedBack()
    {
        const string stream = """
            data: {"type":"response.output_item.done","item":{"type":"function_call","name":"greenstreet-cre_search_sectors","arguments":"{}"}}

            data: {"type":"response.completed","response":{"usage":{"input_tokens":3,"output_tokens":2}}}

            data: [DONE]

            """;
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(stream, Encoding.UTF8, "text/event-stream"),
        });
        var provider = await CreateProviderAsync(handler, "token");

        var chunks = await provider.StreamAsync(
            WithCapacity(CreateStreamRequest() with
            {
                Tools =
                [
                    new ModelToolDefinition
                    {
                        Name = "greenstreet-cre:search_sectors",
                        Description = "Search Green Street sectors.",
                        ArgumentsJsonSchema = "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}",
                    },
                ],
            }),
            TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);

        Assert.Contains("\"name\":\"greenstreet-cre_search_sectors\"", handler.RequestBody ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("\"name\":\"greenstreet-cre:search_sectors\"", handler.RequestBody ?? string.Empty, StringComparison.Ordinal);
        var tool = Assert.IsType<ToolRequestModelOutput>(
            Assert.Single(chunks, chunk => chunk.Output is not null).Output);
        Assert.Equal("greenstreet-cre:search_sectors", tool.ToolName);
        Assert.Equal("{}", tool.ArgumentsJson);
    }

    /// <summary>A pre-stream authentication rejection refreshes and safely replays exactly once.</summary>
    [Fact]
    public async Task Provider_AuthenticationRejection_RefreshesAndReplaysOnce()
    {
        var handler = new RecordingHandler(request => request.Headers.Authorization?.Parameter == "old-token"
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
            : StreamingResponse());
        var refreshCount = 0;
        var provider = await CreateProviderAsync(
            handler,
            "old-token",
            (rejectedToken, _) =>
            {
                Assert.Equal("old-token", rejectedToken);
                refreshCount++;
                return Task.FromResult<string?>("new-token");
            });

        var chunks = await provider.StreamAsync(
            CreateStreamRequest(),
            TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, refreshCount);
        Assert.Equal(2, handler.RequestCount);
        Assert.Equal(["old-token", "new-token"], handler.AuthorizationParameters);
        Assert.Equal(2, handler.ClientRequestIds.Distinct(StringComparer.Ordinal).Count());
        Assert.Contains(chunks, chunk => chunk.FinishReason == ModelFinishReason.Stop);
    }

    /// <summary>Configured transient attempts are exhausted only after bounded retry delays.</summary>
    [Fact]
    public async Task Provider_TransientResponse_HonorsRetryPolicy()
    {
        var responseCount = 0;
        var handler = new RecordingHandler(_ => ++responseCount == 1
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : StreamingResponse());
        var provider = await CreateProviderAsync(handler, "token");

        var chunks = await provider.StreamAsync(
            CreateStreamRequest(),
            TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, handler.RequestCount);
        Assert.Contains(chunks, chunk => chunk.FinishReason == ModelFinishReason.Stop);
    }

    /// <summary>Sensitive repository content reaches Codex when the discovered profile explicitly allows it.</summary>
    [Fact]
    public async Task Provider_AllowedSensitiveRequest_ReachesCodexEndpoint()
    {
        var handler = new RecordingHandler(_ => StreamingResponse());
        var provider = await CreateProviderAsync(handler, "token");
        var request = CreateStreamRequest() with { ContainsSensitiveData = true };

        var chunks = await provider.StreamAsync(
            request,
            TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, handler.RequestCount);
        Assert.Contains(chunks, chunk => chunk.FinishReason == ModelFinishReason.Stop);
    }

    /// <summary>Codex rejects complete requests beyond the profile window before network I/O.</summary>
    [Fact]
    public async Task Provider_OversizedCompleteRequest_FailsBeforeNetwork()
    {
        const int testContextWindow = 12;
        var handler = new RecordingHandler(_ => StreamingResponse());
        var provider = await CreateProviderAsync(
            handler,
            "token",
            contextWindow: testContextWindow);
        var request = WithCapacity(
            new ModelStreamRequest
            {
                RunId = RunId.New(),
                Input = new string('x', testContextWindow + 1),
                ReasoningLevel = ReasoningLevel.Medium,
                MaximumOutputTokens = 1,
            },
            "i");
        Assert.True(request.WireEstimate?.TotalCapacityTokens > testContextWindow);

        var exception = await Assert.ThrowsAsync<ModelProviderException>(async () =>
            await provider.StreamAsync(
                request,
                TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken));

        Assert.Contains("complete Codex request", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, handler.RequestCount);
    }

    /// <summary>Oversized editable provider instructions fail before any Codex network request.</summary>
    [Fact]
    public async Task Provider_OversizedProviderInstructions_FailsBeforeNetwork()
    {
        const int testContextWindow = 12;
        var handler = new RecordingHandler(_ => StreamingResponse());
        var provider = await CreateProviderAsync(
            handler,
            "token",
            contextWindow: testContextWindow);
        var request = WithCapacity(
            new ModelStreamRequest
            {
                RunId = RunId.New(),
                Input = "hello",
                ReasoningLevel = ReasoningLevel.Medium,
                MaximumOutputTokens = 1,
            },
            new string('i', testContextWindow + 1));
        Assert.True(request.WireEstimate?.TotalCapacityTokens > testContextWindow);

        var exception = await Assert.ThrowsAsync<ModelProviderException>(async () =>
            await provider.StreamAsync(
                request,
                TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken));

        Assert.Contains("complete Codex request", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, handler.RequestCount);
    }

    /// <summary>Request-local host context retains developer authority without disturbing reusable Responses history.</summary>
    [Fact]
    public async Task Provider_HostContext_PreservesNativePrefixAndToolContinuation()
    {
        var handler = new RecordingHandler(_ => StreamingResponse());
        var provider = await CreateProviderAsync(handler, "token");
        static ModelMessage Message(ModelMessageRole role, string section, string text) => new()
        {
            Role = role,
            SectionId = section,
            Content = [new ModelContentPart { Content = text }],
        };
        var request = WithCapacity(CreateStreamRequest() with
        {
            Messages =
            [
                Message(ModelMessageRole.System, "host-policy", "stable host"),
                Message(ModelMessageRole.Developer, "repository-instructions", "stable repository"),
                Message(ModelMessageRole.User, "recent-user", "prior question"),
                Message(ModelMessageRole.Assistant, "recent-assistant", "prior answer"),
                Message(ModelMessageRole.HostContext, "repository-memory", "old memory"),
                Message(ModelMessageRole.HostContext, "governed-request-state", "old evidence"),
                Message(ModelMessageRole.User, "current-user", "current question"),
            ],
            Tools = [CreateReadTool("read")],
        });
        _ = await provider.StreamAsync(request, TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);
        using var first = JsonDocument.Parse(handler.RequestBody!);

        // Refresh request-local context while retaining the reusable conversation prefix.
        var changed = WithCapacity(request with
        {
            Messages = [.. request.Messages.Take(4), Message(ModelMessageRole.HostContext, "governed-request-state", "fresh evidence"), request.Messages[^1]],
        });
        _ = await provider.StreamAsync(changed, TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);
        using var next = JsonDocument.Parse(handler.RequestBody!);
        var originalInput = first.RootElement.GetProperty("input");
        var nextInput = next.RootElement.GetProperty("input");
        for (var index = 0; index < 4; index++)
        {
            Assert.Equal(originalInput[index].GetRawText(), nextInput[index].GetRawText());
        }

        Assert.Equal("developer", nextInput[4].GetProperty("role").GetString());
        Assert.DoesNotContain("old memory", next.RootElement.GetRawText(), StringComparison.Ordinal);

        // Append a correlated tool exchange without replacing the refreshed request prefix.
        var continuation = WithCapacity(changed with
        {
            Messages =
            [
                .. changed.Messages,
                Message(ModelMessageRole.Assistant, "call", "{\"path\":\"a.cs\"}") with { ToolCallId = "call-1", ToolName = "read" },
                Message(ModelMessageRole.Tool, "result", "synthetic result") with { ToolCallId = "call-1", ToolName = "read" },
            ],
        });
        _ = await provider.StreamAsync(continuation, TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);
        using var continued = JsonDocument.Parse(handler.RequestBody!);
        var continuedInput = continued.RootElement.GetProperty("input");
        Assert.Equal(nextInput.EnumerateArray().Select(item => item.GetRawText()), continuedInput.EnumerateArray().Take(nextInput.GetArrayLength()).Select(item => item.GetRawText()));
        Assert.Equal("function_call", continuedInput[nextInput.GetArrayLength()].GetProperty("type").GetString());
        Assert.Equal("function_call_output", continuedInput[nextInput.GetArrayLength() + 1].GetProperty("type").GetString());
    }

    /// <summary>Unavailable optional usage details do not replace provider failures or prevent retry accounting.</summary>
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "null")]
    [InlineData(true, "null")]
    [InlineData(true, "{}")]
    [InlineData(true, "[]")]
    [InlineData(true, "0")]
    [InlineData(true, "{\"cached_tokens\":null}")]
    [InlineData(true, "{\"cached_tokens\":\"unavailable\"}")]
    public async Task Provider_FailedTerminalUsageSurvivesRetries(bool retryable, string? inputDetails)
    {
        var details = inputDetails is null ? string.Empty : ",\"input_tokens_details\":" + inputDetails;
        var failure = "data: {\"type\":\"" + (retryable ? "response.failed" : "response.incomplete")
            + "\",\"response\":{\"usage\":{\"input_tokens\":10,\"output_tokens\":2" + details + "},\"error\":{\"code\":" + (retryable ? "429" : "400") + "}}}\n\n";
        const string success = "data: {\"type\":\"response.completed\",\"response\":{\"usage\":{\"input_tokens\":20,\"output_tokens\":3}}}\n\n";
        var calls = 0;
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(++calls < 3 ? failure : success, Encoding.UTF8, "text/event-stream"),
        });
        var provider = await CreateProviderAsync(handler, "token", configureProfile: profile => profile with
        {
            RetryPolicy = new ModelRetryPolicy { MaxAttempts = 3, Delay = TimeSpan.Zero },
        });
        var chunks = new List<ModelChunk>();
        async Task CollectAsync()
        {
            await foreach (var chunk in provider.StreamAsync(CreateStreamRequest(), TestContext.Current.CancellationToken))
            {
                chunks.Add(chunk);
            }
        }

        if (retryable)
        {
            await CollectAsync();
        }
        else
        {
            await Assert.ThrowsAsync<ModelProviderException>(CollectAsync);
        }

        var usage = chunks.Last(chunk => chunk.Usage is not null).Usage!;
        Assert.Equal(retryable ? 40 : 10, usage.InputTokens);
        Assert.Equal(retryable ? 7 : 2, usage.OutputTokens);
        Assert.Equal(retryable ? 3 : 1, calls);
        Assert.Equal(retryable ? 2 : 1, chunks.Count(chunk => chunk.IsInterruptedUsage));
        Assert.All(chunks.Where(chunk => chunk.Usage is not null), chunk => Assert.Null(chunk.Usage!.Cache?.CacheReadTokens));
    }

    /// <summary>Malformed failed-attempt counters cannot replace the provider error or prevent retries.</summary>
    [Theory]
    [MemberData(nameof(InvalidFailureUsageCases))]
    public async Task Provider_InvalidFailureUsage_PreservesClassificationAndExplanation(
        string usage,
        bool retryable,
        bool recover)
    {
        // Arrange
        var failure = "data: {\"type\":\"response.failed\",\"response\":{\"usage\":" + usage
            + ",\"error\":{\"code\":" + (retryable ? "429" : "400")
            + ",\"message\":\"Provider explanation for credential-canary\"}}}\n\n";
        const string success = "data: {\"type\":\"response.completed\",\"response\":{\"usage\":{\"input_tokens\":20,\"output_tokens\":3}}}\n\n";
        var calls = 0;
        using var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(++calls < 3 || !recover ? failure : success, Encoding.UTF8, "text/event-stream"),
        });
        var provider = await CreateProviderAsync(handler, "credential-canary", configureProfile: profile => profile with
        {
            RetryPolicy = new ModelRetryPolicy { MaxAttempts = 3, Delay = TimeSpan.Zero },
        });
        var chunks = new List<ModelChunk>();
        async Task CollectAsync()
        {
            await foreach (var chunk in provider.StreamAsync(CreateStreamRequest(), TestContext.Current.CancellationToken))
            {
                chunks.Add(chunk);
            }
        }

        // Act / Assert
        if (recover)
        {
            await CollectAsync();
            Assert.Contains(chunks, chunk => chunk.FinishReason == ModelFinishReason.Stop);
            var finalUsage = Assert.Single(chunks, chunk => chunk.Usage is not null).Usage!;
            Assert.Equal(20, finalUsage.InputTokens);
            Assert.Equal(3, finalUsage.OutputTokens);
        }
        else
        {
            Exception exception = retryable
                ? await Assert.ThrowsAsync<TransientModelException>(CollectAsync)
                : await Assert.ThrowsAsync<ModelProviderException>(CollectAsync);
            Assert.Equal(retryable, exception is TransientModelException { IsRateLimit: true });
            Assert.Equal(
                "Provider explanation for [REDACTED]" + Environment.NewLine + "Code: " + (retryable ? "429" : "400"),
                exception.Message);
            Assert.DoesNotContain(chunks, chunk => chunk.Usage is not null);
        }

        Assert.Equal(retryable ? (recover ? 3 : 7) : 1, handler.RequestCount);
        Assert.Equal(retryable ? 1 : 0, chunks.Count(chunk => chunk.ProviderBusy));
        Assert.DoesNotContain(chunks, chunk => chunk.IsInterruptedUsage);
    }

    /// <summary>Unavailable counters are exercised through recovery, exhausted retries, and terminal rejection.</summary>
    public static IEnumerable<TheoryDataRow<string, bool, bool>> InvalidFailureUsageCases()
    {
        string[] unavailableUsage =
        [
            "null",
            "[]",
            "{\"input_tokens\":null,\"output_tokens\":2}",
            "{\"input_tokens\":10,\"output_tokens\":null}",
            "{\"input_tokens\":null,\"output_tokens\":null}",
            "{\"input_tokens\":\"unavailable\",\"output_tokens\":2}",
            "{\"input_tokens\":10,\"output_tokens\":[]}",
            "{\"input_tokens\":10,\"output_tokens\":{}}",
            "{\"input_tokens\":10,\"output_tokens\":1.5}",
            "{\"input_tokens\":10,\"output_tokens\":9223372036854775808}",
            "{\"input_tokens\":-1,\"output_tokens\":2}",
            "{\"input_tokens\":10,\"output_tokens\":-1}",
            "{\"input_tokens\":10}",
            "{\"output_tokens\":2}",
            "{\"input_tokens\":10,\"output_tokens\":2,\"input_tokens_details\":{\"cached_tokens\":-1}}",
        ];
        foreach (var usage in unavailableUsage)
        {
            yield return new TheoryDataRow<string, bool, bool>(usage, true, true);
            yield return new TheoryDataRow<string, bool, bool>(usage, true, false);
            yield return new TheoryDataRow<string, bool, bool>(usage, false, false);
        }
    }

    /// <summary>Retryable status headers permit recovery when the bounded diagnostic body read cannot complete.</summary>
    [Theory]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task Provider_TransientHeaders_RetryAfterBoundedErrorRead(int status)
    {
        await using var body = new WaitingResponseStream();
        var calls = 0;
        var handler = new RecordingHandler(_ => ++calls == 1
            ? new HttpResponseMessage((HttpStatusCode)status) { Content = new StreamContent(body) { Headers = { ContentLength = 64 } } }
            : StreamingResponse());
        var provider = await CreateProviderAsync(handler, "token");

        var chunks = await provider.StreamAsync(CreateStreamRequest(), TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, calls);
        Assert.True(body.Started.Task.IsCompleted);
        Assert.Equal(status is 429 or 503 or 529 ? 1 : 0, chunks.Count(chunk => chunk.ProviderBusy));
        Assert.Contains(chunks, chunk => chunk.FinishReason == ModelFinishReason.Stop);
    }

    /// <summary>Header delay metadata survives exhausted retries without waiting for error details.</summary>
    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    public async Task Provider_TransientHeaders_PreserveRetryAfter(int status)
    {
        await using var body = new WaitingResponseStream();
        var handler = new RecordingHandler(_ =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StreamContent(body) { Headers = { ContentLength = 64 } } };
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
            return response;
        });
        var provider = await CreateProviderAsync(handler, "token", configureProfile: profile => profile with
        {
            RetryPolicy = new ModelRetryPolicy { MaxAttempts = 1, Delay = TimeSpan.Zero },
        });

        var error = await Assert.ThrowsAsync<TransientModelException>(async () =>
            await provider.StreamAsync(CreateStreamRequest(), TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken));

        Assert.Equal(TimeSpan.FromSeconds(3), error.RetryAfter);
        Assert.Equal(status == 429, error.IsRateLimit);
        Assert.True(body.Started.Task.IsCompleted);
        Assert.Equal(5, handler.RequestCount);
    }

    /// <summary>Busy retries follow the elapsed window even with a one-attempt transient limit.</summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 3)]
    [InlineData(15, 7)]
    public async Task Provider_RateLimit_UsesConfiguredBusyWindow(int seconds, int expectedAttempts)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        var provider = await CreateProviderAsync(handler, "token", configureProfile: profile => profile with
        {
            RetryPolicy = new ModelRetryPolicy { MaxAttempts = 1, Delay = TimeSpan.Zero, BusyTimeout = TimeSpan.FromSeconds(seconds) },
        });
        var chunks = new List<ModelChunk>();
        await Assert.ThrowsAsync<TransientModelException>(async () =>
        {
            await foreach (var chunk in provider.StreamAsync(CreateStreamRequest(), TestContext.Current.CancellationToken))
            {
                chunks.Add(chunk);
            }
        });
        Assert.Equal(expectedAttempts, handler.RequestCount);
        Assert.Equal(seconds > 0 ? 1 : 0, chunks.Count(chunk => chunk.ProviderBusy));
    }

    /// <summary>Transport failures before a response use the configured attempt limit.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Provider_ConnectionFailureBeforeHeaders_UsesBoundedRetry(bool exhaustRetries)
    {
        var attempts = 0;
        var handler = new RecordingHandler(_ =>
        {
            if (++attempts == 1 || exhaustRetries)
            {
                throw new HttpRequestException(HttpRequestError.ConnectionError, "connection lost");
            }

            return StreamingResponse();
        });
        var provider = await CreateProviderAsync(handler, "token");
        if (exhaustRetries)
        {
            var exception = await Assert.ThrowsAsync<TransientModelException>(async () =>
                await provider.StreamAsync(CreateStreamRequest(), TestContext.Current.CancellationToken)
                    .ToListAsync(TestContext.Current.CancellationToken));
            Assert.IsType<HttpRequestException>(exception.InnerException);
            Assert.Equal(RetryClassification.TransientProvider, ModelFailureClassifier.Classify(exception));
        }
        else
        {
            var chunks = await provider.StreamAsync(CreateStreamRequest(), TestContext.Current.CancellationToken)
                .ToListAsync(TestContext.Current.CancellationToken);
            Assert.Equal(ModelFinishReason.Stop, Assert.Single(chunks).FinishReason);
        }

        Assert.Equal(2, handler.RequestCount);
    }

    /// <summary>Unknown HTTP wrappers retain recoverable inner HTTP and socket causes.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Provider_WrappedTransportBeforeHeaders_Recovers(bool socketFailure)
    {
        var failure = new HttpRequestException("private outer detail", socketFailure
            ? new IOException("private stream detail", new SocketException((int)SocketError.ConnectionReset))
            : new HttpIOException(HttpRequestError.ResponseEnded, "private HTTP detail"));
        var attempts = 0;
        var handler = new RecordingHandler(_ => ++attempts == 1 ? throw failure : StreamingResponse());
        var provider = await CreateProviderAsync(handler, "token");
        var token = TestContext.Current.CancellationToken;

        var chunks = await provider.StreamAsync(CreateStreamRequest(), token).ToListAsync(token);

        Assert.Equal(ModelFinishReason.Stop, Assert.Single(chunks).FinishReason);
        Assert.Equal(2, handler.RequestCount);
    }

    /// <summary>Wrapped failures retain the attempt budget and never replay already delivered text.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Provider_WrappedBodyFailure_RespectsRetryAndOutputBoundaries(bool afterText)
    {
        var failure = new HttpRequestException(
            "private outer detail",
            new IOException("private stream detail", new SocketException((int)SocketError.ConnectionReset)));
        var prefix = afterText ? "data: {\"type\":\"response.output_text.delta\",\"delta\":\"partial\"}\n\n" : string.Empty;
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new InterruptedResponseStream(Encoding.UTF8.GetBytes(prefix)) { Failure = failure }),
        });
        var provider = await CreateProviderAsync(handler, "token");
        var token = TestContext.Current.CancellationToken;
        var observed = new List<ModelChunk>();

        var error = await Assert.ThrowsAsync<TransientModelException>(async () =>
        {
            await foreach (var chunk in provider.StreamAsync(CreateStreamRequest(), token))
            {
                observed.Add(chunk);
            }
        });

        Assert.Same(failure, error.InnerException);
        Assert.Contains("Socket ConnectionReset", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private", error.Message, StringComparison.Ordinal);
        Assert.Equal(afterText ? 1 : 2, handler.RequestCount);
        Assert.Equal(afterText ? ["partial"] : Array.Empty<string>(), observed.Select(chunk => chunk.Text));
    }

    /// <summary>Permanent and unknown causes take precedence over nested transient transport codes.</summary>
    [Theory]
    [InlineData("tls")]
    [InlineData("protocol-configuration")]
    [InlineData("http-status")]
    [InlineData("unknown")]
    [InlineData("cancellation")]
    public async Task Provider_WrappedNontransientFailure_DoesNotRetry(string kind)
    {
        var socket = new SocketException((int)SocketError.ConnectionReset);
        var failure = kind switch
        {
            "tls" => new HttpRequestException("outer", new AuthenticationException("certificate", socket)),
            "protocol-configuration" => new HttpRequestException(HttpRequestError.VersionNegotiationError, "configuration", socket),
            "http-status" => new HttpRequestException("authorization", socket, HttpStatusCode.Unauthorized),
            "cancellation" => new HttpRequestException("outer", new OperationCanceledException("cancelled", socket)),
            _ => new HttpRequestException("unknown failure"),
        };
        var handler = new RecordingHandler(_ => throw failure);
        var provider = await CreateProviderAsync(handler, "token");
        var token = TestContext.Current.CancellationToken;

        var error = await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await provider.StreamAsync(CreateStreamRequest(), token).ToListAsync(token));

        Assert.Same(failure, error);
        Assert.Equal(1, handler.RequestCount);
    }

    /// <summary>Headers and metadata do not disable safe recovery; all failure phases share one budget.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task Provider_InterruptedBeforeOutput_UsesBoundedRetry(bool exhaustRetries, bool cleanEof, bool reasoningOnly = false)
    {
        var attempts = 0;
        var submissions = 0;
        var handler = new RecordingHandler(_ =>
        {
            if (++attempts == 1)
            {
                throw new HttpRequestException(HttpRequestError.ConnectionError, "private detail");
            }

            // Follow the pre-header failure with an interrupted body under the same retry budget.
            if (attempts == 2 || exhaustRetries)
            {
                var prefix = reasoningOnly
                    ? "data: {\"type\":\"response.reasoning_text.delta\",\"delta\":\"partial reasoning\"}\n\n"
                    : "data: {\"type\":\"response.created\"}\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = cleanEof ? new StringContent(prefix)
                        : new StreamContent(new InterruptedResponseStream(Encoding.UTF8.GetBytes(prefix))),
                };
            }

            return StreamingResponse();
        });
        var provider = await CreateProviderAsync(handler, "token", configureProfile: profile => profile with
        {
            RetryPolicy = new ModelRetryPolicy { MaxAttempts = 3, Delay = TimeSpan.Zero },
        });
        var request = CreateStreamRequest() with { SubmissionObserver = () => submissions++ };
        if (exhaustRetries)
        {
            var error = await Assert.ThrowsAsync<TransientModelException>(async () =>
                await provider.StreamAsync(request, TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken));
            if (!cleanEof)
            {
                Assert.Contains("ResponseEnded", error.Message, StringComparison.Ordinal);
            }
        }
        else
        {
            var chunks = await provider.StreamAsync(request, TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);
            Assert.Equal(ModelFinishReason.Stop, Assert.Single(chunks, chunk => chunk.FinishReason is not null).FinishReason);
            Assert.Equal(reasoningOnly ? 1 : 0, chunks.Count(chunk => chunk.Reasoning == ModelStreamRetry.ReasoningBoundary().Reasoning));
        }

        Assert.Equal(3, attempts);
        Assert.Equal(attempts, submissions);
    }

    /// <summary>Tool fragments fence an attempt before the provider can release an invocation.</summary>
    [Theory]
    [InlineData("eof")]
    [InlineData("transport")]
    [InlineData("overloaded")]
    public async Task Provider_UnconfirmedToolStopsRetryBeforeVisibleOutput(string failure)
    {
        const string partial = "data: {\"type\":\"response.output_item.done\",\"item\":{\"type\":\"function_call\",\"name\":\"inspect_file\",\"arguments\":\"{}\"}}\n\n";
        const string overloaded = "data: {\"type\":\"error\",\"error\":{\"code\":\"overloaded_error\",\"message\":\"retry later\"}}\n\n";
        var attempts = 0;
        var handler = new RecordingHandler(_ => ++attempts == 1
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = failure switch
                {
                    "transport" => new StreamContent(new InterruptedResponseStream(Encoding.UTF8.GetBytes(partial))),
                    "overloaded" => new StringContent(partial + overloaded),
                    _ => new StringContent(partial),
                },
            }
            : StreamingResponse());
        var provider = await CreateProviderAsync(handler, "token", configureProfile: profile => profile with
        {
            RetryPolicy = new ModelRetryPolicy { MaxAttempts = 2, Delay = TimeSpan.Zero, BusyTimeout = TimeSpan.FromSeconds(2) },
        });
        var cancellationToken = TestContext.Current.CancellationToken;
        var request = CreateStreamRequest() with { StopOnUnconfirmedToolStream = true };
        var observed = new List<ModelChunk>();

        var error = await Assert.ThrowsAsync<ModelProviderException>(async () =>
        {
            await foreach (var chunk in provider.StreamAsync(request, cancellationToken))
            {
                observed.Add(chunk);
            }
        });
        Assert.Contains("unconfirmed tool batch", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, handler.RequestCount);
        Assert.DoesNotContain(observed, chunk => chunk.Output is not null);
    }

    /// <summary>A partial response cannot be accepted or replayed into the same consumer.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Provider_IncompleteResponse_IsTransientWithoutReplayingPartialOutput(bool transportThrows)
    {
        const string partial = "data: {\"type\":\"response.output_text.delta\",\"delta\":\"partial proposal\"}\n\n"
            + "data: {\"type\":\"response.output_item.done\",\"item\":{\"type\":\"function_call\",\"name\":\"inspect_file\",\"arguments\":\"{}\"}}\n\n";
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = transportThrows
                ? new StreamContent(new InterruptedResponseStream(Encoding.UTF8.GetBytes(partial)))
                : new StringContent(partial, Encoding.UTF8, "text/event-stream"),
        });
        var provider = await CreateProviderAsync(handler, "token");
        var observed = new List<ModelChunk>();
        var exception = await Assert.ThrowsAsync<TransientModelException>(async () =>
        {
            await foreach (var chunk in provider.StreamAsync(CreateStreamRequest(), TestContext.Current.CancellationToken))
            {
                observed.Add(chunk);
            }
        });

        Assert.Equal("partial proposal", Assert.Single(observed).Text);
        Assert.DoesNotContain(observed, chunk => chunk.Output is not null || chunk.FinishReason is not null);
        Assert.Equal(RetryClassification.TransientProvider, ModelFailureClassifier.Classify(exception));
        if (transportThrows)
        {
            Assert.IsType<HttpIOException>(exception.InnerException);
        }

        Assert.Equal(1, handler.RequestCount);
    }

    /// <summary>Native Codex input preserves image bytes in user messages and correlated function outputs.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImageInputPreservesPixelsAndToolCorrelation(bool tool)
    {
        var bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAEElEQVR4nGP4z8AARAwQCgAf7gP9i18U1AAAAABJRU5ErkJggg==");
        var image = new ImageArtifact { Id = Guid.NewGuid().ToString("N"), ContentHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), MediaType = "image/png", Width = 2, Height = 2, ByteLength = bytes.Length, Source = "fixture" };
        var handler = new RecordingHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[],\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}}\n\n", Encoding.UTF8, "text/event-stream"),
        });
        var provider = await CreateProviderAsync(handler, "token", configureProfile: profile => profile with { SupportedInputContentTypes = ModelContentTypes.Text | ModelContentTypes.Image });
        var message = new ModelMessage
        {
            Role = tool ? ModelMessageRole.Tool : ModelMessageRole.User,
            SectionId = "image",
            ToolCallId = tool ? "call-image" : null,
            ToolName = tool ? "read_file" : null,
            Content = ModelImages.Append([new ModelContentPart { Content = "pixels" }, new ModelContentPart { Kind = ModelContentPartKind.Json, Content = JsonSerializer.Serialize(new { attachments = new[] { new { artifactId = image.Id } } }) }], [image]),
        };
        var request = WithCapacity(CreateStreamRequest() with
        {
            Messages = tool ? [new ModelMessage { Role = ModelMessageRole.Assistant, SectionId = "call", ToolCallId = "call-image", ToolName = "read_file", Content = [new ModelContentPart { Content = "{}" }] }, message] : [message],
            ResolveImageAsync = (_, _) => Task.FromResult<ReadOnlyMemory<byte>>(bytes),
        });

        // Resolve the image through the provider's normal request serialization path.
        await foreach (var chunk in provider.StreamAsync(request, TestContext.Current.CancellationToken))
        {
            Assert.Null(chunk.Output);
        }

        Assert.Contains(Convert.ToBase64String(bytes), handler.RequestBody, StringComparison.Ordinal);
        using var wire = JsonDocument.Parse(handler.RequestBody!);
        var item = wire.RootElement.GetProperty("input")[tool ? 1 : 0];
        var content = item.GetProperty(tool ? "output" : "content");
        using var metadata = JsonDocument.Parse(content[1].GetProperty("text").GetString()!);
        Assert.Equal(image.Id, metadata.RootElement.GetProperty("attachments")[0].GetProperty("artifactId").GetString());
        Assert.Equal("input_image", content[2].GetProperty("type").GetString());
        if (tool)
        {
            Assert.Equal("call-image", item.GetProperty("call_id").GetString());
        }
    }

    private sealed class InterruptedResponseStream(byte[] content) : MemoryStream(content)
    {
        public Exception? Failure { get; init; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Position == Length)
            {
                throw Failure ?? new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely.");
            }

            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    private static HttpResponseMessage JsonResponse(string value)
    {
        return new(HttpStatusCode.OK)
        {
            Content = new StringContent(value, Encoding.UTF8, "application/json"),
        };
    }

    private static HttpResponseMessage StreamingResponse()
    {
        return new(HttpStatusCode.OK)
        {
            Content = new StringContent(
            "data: {\"type\":\"response.completed\",\"response\":{}}\n\ndata: [DONE]\n\n",
            Encoding.UTF8,
            "text/event-stream"),
        };
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("A cancelled request cannot return a response.");
        }
    }

    private sealed class WaitingResponseStream : MemoryStream
    {
        public bool SimulateTimeout { get; init; }

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            if (SimulateTimeout)
            {
                throw new OperationCanceledException("Synthetic response body timeout.");
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private static async Task<IModelProvider> CreateProviderAsync(
        HttpMessageHandler handler,
        string accessToken,
        Func<string, CancellationToken, Task<string?>>? refreshAccessTokenAsync = null,
        int contextWindow = 128_000,
        Func<ModelProfile, ModelProfile>? configureProfile = null,
        bool requestPriority = false,
        string advertisedTier = "default")
    {
        var catalogJson = JsonSerializer.Serialize(new
        {
            models = new[]
            {
                new
                {
                    slug = "dynamic",
                    display_name = "Dynamic",
                    context_window = contextWindow,
                    service_tiers = new[] { new { id = advertisedTier } },
                },
            },
        });
        var configuration = await new OpenAiCodexCatalogClient(
            new HttpClient(new RecordingHandler(_ => JsonResponse(catalogJson))) { Timeout = Timeout.InfiniteTimeSpan },
            timeProvider: new FakeTimeProvider(DateTimeOffset.UtcNow))
            .DiscoverAsync("token", cancellationToken: TestContext.Current.CancellationToken);
        var registration = new OpenAiCodexProviderRegistration { RequestPriorityTier = requestPriority };
        var profile = Assert.Single(registration.CreateProfiles(configuration)) with
        {
            Timeout = TimeSpan.Zero,
            RetryPolicy = new ModelRetryPolicy { MaxAttempts = 2, Delay = TimeSpan.Zero },
        };
        profile = configureProfile?.Invoke(profile) ?? profile;

        // Activate the discovered profile with the test transport and controllable retry clock.
        return registration.CreateProvider(new ModelProviderActivationContext
        {
            TimeProvider = new AdvancingTimeProvider(),
            HttpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
            Profile = profile,
            ProviderConfiguration = configuration,
            ModelConfiguration = Assert.Single(configuration.Models),
            ResolvedSecret = accessToken,
            RefreshResolvedSecretAsync = refreshAccessTokenAsync,
        });
    }

    private static ModelStreamRequest CreateStreamRequest()
    {
        return WithCapacity(new ModelStreamRequest
        {
            RunId = RunId.New(),
            Input = "hello",
            ReasoningLevel = ReasoningLevel.Medium,
        });
    }

    private static ModelStreamRequest WithCapacity(
        ModelStreamRequest request,
        string providerInstructionContent = ProviderInstructions)
    {
        var providerInstructions = new ModelProviderInstructions
        {
            SectionId = "provider-openai-codex-instructions",
            Content = providerInstructionContent,
        };
        var messages = request.Messages.Count == 0
            ?
            [
                new ModelMessage
                {
                    Role = ModelMessageRole.User,
                    SectionId = "legacy-input",
                    Content = [new ModelContentPart { Content = request.Input }],
                },
            ]
            : request.Messages;

        // Estimate capacity with the same provider instructions attached to the outgoing request.
        var wireEstimate = ModelWireEstimator.Estimate(
            messages,
            request.Tools,
            request.ToolTransportMode,
            request.Layout?.StablePrefixMessageCount ?? 0,
            request.MaximumOutputTokens ?? 32_000,
            providerInstructions);
        return request with
        {
            ProviderInstructions = providerInstructions,
            WireEstimate = wireEstimate,
        };
    }

    private static ModelToolDefinition CreateReadTool(string name)
    {
        return new ModelToolDefinition
        {
            Name = name,
            Description = "Read one file.",
            ArgumentsJsonSchema = "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\",\"description\":\"Repository-relative file path.\"}},\"required\":[\"path\"],\"additionalProperties\":false}",
        };
    }

    private static string CreateJwt(string accountId)
    {
        var header = Base64Url("{\"alg\":\"none\"}");
        var payload = Base64Url(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["https://api.openai.com/auth"] = new Dictionary<string, string>
            {
                ["chatgpt_account_id"] = accountId,
            },
        }));
        return $"{header}.{payload}.signature";
    }

    private static string Base64Url(string value)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(value))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string?> AuthorizationParameters { get; } = [];

        public List<string> ClientRequestIds { get; } = [];

        public HttpRequestMessage? Request { get; private set; }

        public int RequestCount { get; private set; }

        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            Request = request;
            AuthorizationParameters.Add(request.Headers.Authorization?.Parameter);
            if (request.Headers.TryGetValues("x-client-request-id", out var clientRequestIds))
            {
                ClientRequestIds.Add(clientRequestIds.Single());
            }

            RequestBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return respond(request);
        }
    }
}
