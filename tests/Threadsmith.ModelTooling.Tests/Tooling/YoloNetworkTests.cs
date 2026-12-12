namespace Threadsmith.ModelTooling.Tests.Tooling;

using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Threadsmith.Core;
using Threadsmith.Execution;
using Threadsmith.Telemetry;
using Threadsmith.Tools;
using Xunit;

public sealed class YoloNetworkTests
{
    [Fact]
    public static void ConsentFollowsSharedModeWithoutEnablingDisabledTools()
    {
        // Isolate configuration and consent from ambient machine state.
        var repository = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var binding = CreateBinding(repository);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["tools:enabled:0"] = "web_request",
        }).Build();
        var authority = new WebFetchAuthorizationAuthority(new WebFetchOptionsState(configuration, configuration, binding), new FakeTimeProvider());
        var session = SessionId.New();
        var run = RunId.New();
        using var handler = new ReplyHandler();
        var definition = CreateTool(authority, handler).Definition;
        var states = new ToolStateManager(
            [definition, definition with { Id = "web_search" }],
            configuration,
            Path.Combine(repository, ".threadsmith", "config.json"),
            userConsentPath: Path.Combine(repository, "consent.json"),
            mcpApprovalPath: Path.Combine(repository, "mcp.json"),
            fetchAuthorization: authority,
            policyBinding: binding);

        // Consent bypass must not override the independent enable preference.
        Assert.False(states.IsEnabled("web_request"));
        Assert.False(authority.IsActive("web_request", session, run));
        Assert.True(binding.YoloMode.TrySetEnabled(true));
        Assert.True(authority.IsActive("web_request", session, run));
        Assert.True(states.IsEnabled("web_request"));
        Assert.False(states.IsEnabled("web_search"));
        Assert.False(states.CanSupplyRequiredTool("web_search"));
        Assert.True(authority.HasCurrentMessageRouteConsent(repository));
        Assert.All(states.GetAllStates(), state => Assert.False(state.ConsentRequired));

        // Turning off restores ordinary consent requirements without a saved grant.
        Assert.True(binding.YoloMode.TrySetEnabled(false));
        Assert.False(states.IsEnabled("web_request"));
        Assert.False(authority.HasCurrentMessageRouteConsent(repository));
        Assert.False(authority.IsActive("web_request", session, run));
        Assert.False(File.Exists(Path.Combine(repository, "consent.json")));
    }

    [Fact]
    public async Task LiteralPostUsesExistingToolAndTransportWithoutApprovalAsync()
    {
        // No search reference, direct grant, or approval prompt is installed.
        var repository = Path.Combine(Path.GetTempPath(), "yolo-network-synthetic");
        var binding = CreateBinding(repository);
        Assert.True(binding.YoloMode.TrySetEnabled(true));
        var invocation = new ToolInvocationContext
        {
            RepositoryPath = repository,
            RequestedBy = "test",
            PolicyBinding = binding,
            SecurityPolicy = binding.Current,
        };
        var context = new ToolExecutionContext(ToolInvocationId.New(), SessionId.New(), RunId.New(), invocation);
        var authority = new WebFetchAuthorizationAuthority(new WebFetchOptionsState(new WebFetchOptions()), new FakeTimeProvider());
        using var handler = new ReplyHandler();
        var tool = CreateTool(authority, handler);
        var request = new WebFetchRequest { Reference = "http://127.0.0.1:8080/api", Method = "POST", Body = "é", ContentType = "application/json" };

        // Observe initial live destination detail through the ordinary pipeline, not just direct execution.
        var ct = TestContext.Current.CancellationToken;
        await using var events = new DomainEventStream();
        var started = new TaskCompletionSource<ToolInvocationStarted>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var subscription = events.Subscribe((item, _) =>
        {
            if (item is ToolInvocationStarted notification)
            {
                started.TrySetResult(notification);
            }

            return Task.CompletedTask;
        });
        var pipeline = new ToolInvocationPipeline(
            new ToolRegistry([tool]),
            new DefaultPolicyEngine(),
            new DenyApprovalPolicy(),
            events,
            new SecretOutputSanitizer(),
            NullLogger<ToolInvocationPipeline>.Instance,
            timeProvider: new FakeTimeProvider());

        // Use the real fetcher and a fake transport; no live network or approval adapter is needed.
        var result = await pipeline.InvokeAsync(
            new ToolInvocationRequest
            {
                SessionId = context.SessionId,
                RunId = context.RunId,
                ToolId = tool.Definition.Id,
                ArgumentsJson = JsonSerializer.Serialize(request),
                Context = invocation,
            },
            ct);
        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(request.Reference, (await started.Task.WaitAsync(ct)).TransientActivityDetail);
        Assert.Equal(1, handler.Count);
        Assert.Equal("POST", handler.Method);
        Assert.Equal(Encoding.UTF8.GetBytes("é"), handler.Body);
        Assert.Equal("application/json; charset=utf-8", handler.ContentType);
        Assert.Equal("http://127.0.0.1:8080/api", authority.Resolve(context, request).Url.AbsoluteUri);
        Assert.Throws<WebFetchException>(() => authority.Resolve(context, request with { Reference = "file:///private.txt" }));

        // A separate binding and a toggled-off binding cannot reuse bypass authority.
        var other = invocation with { PolicyBinding = CreateBinding(repository) };
        var otherContext = new ToolExecutionContext(ToolInvocationId.New(), context.SessionId, context.RunId, other);
        Assert.Throws<WebFetchException>(() => authority.Resolve(otherContext, request));
        Assert.True(binding.YoloMode.TrySetEnabled(false));
        Assert.Throws<WebFetchException>(() => authority.Resolve(context, request));
    }

    [Fact]
    public async Task NonGetRedirectBypassesPerHopConsentButKeepsRedirectBoundAsync()
    {
        // Restrictive hostname policy and empty exact-URL grants deny this outside YOLO.
        var binding = CreateBinding(Path.Combine(Path.GetTempPath(), "yolo-network-synthetic"));
        var invocation = new ToolInvocationContext
        {
            RepositoryPath = binding.Current.RepositoryPath,
            RequestedBy = "test",
            PolicyBinding = binding,
            SecurityPolicy = binding.Current,
        };
        using var handler = new ReplyHandler { Redirect = true };
        var transport = CreateTransport(handler);
        var uri = new Uri("https://example.com/start");
        var options = new WebFetchOptions
        {
            Invocation = invocation,
            Request = new WebFetchRequest { Reference = uri.AbsoluteUri, Method = "PUT", Body = "payload" },
        };
        await Assert.ThrowsAsync<WebFetchException>(() => transport.GetAsync(uri, WebFetchSourceKind.DirectUrl, new HashSet<string>(), options, TestContext.Current.CancellationToken));
        Assert.Equal(0, handler.Count);

        // Every hop follows the same transport, with a cross-origin second endpoint.
        Assert.True(binding.YoloMode.TrySetEnabled(true));
        var response = await transport.GetAsync(uri, WebFetchSourceKind.DirectUrl, new HashSet<string>(), options, TestContext.Current.CancellationToken);
        Assert.Equal("other.example", response.FinalUri.IdnHost);
        Assert.Equal(2, handler.Count);
        Assert.Single(response.Redirects);
        Assert.Equal("PUT", handler.Method);
        Assert.Equal(Encoding.UTF8.GetBytes("payload"), handler.Body);

        // Redirect bounds remain enforced even though consent checks are bypassed.
        await Assert.ThrowsAsync<WebFetchException>(() => transport.GetAsync(uri, WebFetchSourceKind.DirectUrl, new HashSet<string>(), options with { MaximumRedirects = 0 }, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(HttpStatusCode.SeeOther, "POST", "GET", false)]
    [InlineData(HttpStatusCode.SeeOther, "PUT", "GET", false)]
    [InlineData(HttpStatusCode.SeeOther, "HEAD", "HEAD", false)]
    [InlineData(HttpStatusCode.MovedPermanently, "POST", "GET", false)]
    [InlineData(HttpStatusCode.Found, "POST", "GET", false)]
    [InlineData(HttpStatusCode.MovedPermanently, "PUT", "PUT", false)]
    [InlineData(HttpStatusCode.Found, "PUT", "PUT", false)]
    [InlineData(HttpStatusCode.TemporaryRedirect, "PUT", "PUT", false)]
    [InlineData(HttpStatusCode.PermanentRedirect, "PUT", "PUT", false)]
    [InlineData(HttpStatusCode.SeeOther, "POST", "GET", true)]
    public static async Task RedirectUsesEffectiveMethodAndContentAsync(HttpStatusCode status, string method, string expectedMethod, bool redirectAgain)
    {
        // Use the real transport with isolated session authority and no DNS, sockets, or deadlines.
        var binding = CreateBinding(Path.Combine(Path.GetTempPath(), "yolo-network-synthetic"));
        Assert.True(binding.YoloMode.TrySetEnabled(true));
        var uri = new Uri("https://example.com/start");
        var original = new WebFetchRequest
        {
            Reference = uri.AbsoluteUri,
            Method = method,
            Body = method == "HEAD" ? null : "é payload",
            ContentType = method == "HEAD" ? null : "application/json",
        };
        var dispatched = 0;
        var options = new WebFetchOptions
        {
            Invocation = new ToolInvocationContext
            {
                RepositoryPath = binding.Current.RepositoryPath,
                RequestedBy = "test",
                PolicyBinding = binding,
                SecurityPolicy = binding.Current,
            },
            Request = original,
            MarkDispatched = () => dispatched++,
        };
        using var handler = new ReplyHandler { Redirect = true, RedirectStatus = status, RedirectAgain = redirectAgain };

        // A second preserving redirect must not restore a body discarded by the first hop.
        var response = await CreateTransport(handler).GetAsync(uri, WebFetchSourceKind.DirectUrl, new HashSet<string>(), options, TestContext.Current.CancellationToken);

        // Snapshot values rather than retaining disposed request messages.
        Assert.Equal(redirectAgain ? 3 : 2, handler.Requests.Count);
        Assert.Equal(method, handler.Requests[0].Method);
        Assert.Equal(uri, handler.Requests[0].Uri);
        Assert.Equal(original.Body is null ? [] : Encoding.UTF8.GetBytes(original.Body), handler.Requests[0].Body);
        Assert.Equal(original.Body is null ? null : "application/json; charset=utf-8", handler.Requests[0].ContentType);
        var preservesContent = expectedMethod == method && method != "HEAD";
        foreach (var hop in handler.Requests.Skip(1))
        {
            Assert.Equal(expectedMethod, hop.Method);
            Assert.Equal(preservesContent ? Encoding.UTF8.GetBytes("é payload") : [], hop.Body);
            Assert.Equal(preservesContent ? "application/json; charset=utf-8" : null, hop.ContentType);
            Assert.Equal(preservesContent, hop.HasContent);
        }

        // Keep dispatch accounting and caller-owned request state independent of redirect rewriting.
        Assert.Equal(expectedMethod == "GET" ? 1 : handler.Count, dispatched);
        Assert.Equal(redirectAgain ? 2 : 1, response.Redirects.Count);
        Assert.Equal(redirectAgain ? "https://other.example/complete" : "https://other.example/final", response.FinalUri.AbsoluteUri);
        Assert.Same(original, options.Request);
        Assert.Equal(method, original.Method);
        Assert.Equal(method == "HEAD" ? null : "é payload", original.Body);
        Assert.Equal(method == "HEAD" ? null : "application/json", original.ContentType);
    }

    private static SessionPolicyBinding CreateBinding(string repository)
    {
        // Use production defaults rather than ambient configuration or real-time deadlines.
        var defaults = new WebFetchOptions();
        var limits = new Dictionary<string, int>
        {
            ["webFetch:maximumUrlCharacters"] = defaults.MaximumUrlCharacters,
            ["webFetch:maximumRedirects"] = defaults.MaximumRedirects,
            ["webFetch:timeoutSeconds"] = (int)defaults.Timeout.TotalSeconds,
            ["webFetch:maximumCompressedBytes"] = defaults.MaximumCompressedBytes,
            ["webFetch:maximumDecodedBytes"] = defaults.MaximumDecodedBytes,
            ["webFetch:maximumExtractedCharacters"] = defaults.MaximumExtractedCharacters,
            ["webFetch:maximumHtmlTokens"] = defaults.MaximumHtmlTokens,
            ["webFetch:maximumHtmlDepth"] = defaults.MaximumHtmlDepth,
            ["webFetch:maximumJsonTokens"] = defaults.MaximumJsonTokens,
            ["webFetch:maximumJsonDepth"] = defaults.MaximumJsonDepth,
            ["webFetch:maximumStringCharacters"] = defaults.MaximumStringCharacters,
            ["webFetch:maximumScannedUserCharacters"] = defaults.MaximumScannedUserCharacters,
            ["webFetch:maximumUserUrlCandidates"] = defaults.MaximumUserUrlCandidates,
            ["webFetch:maximumReferences"] = defaults.MaximumReferences,
            ["webFetch:referenceLifetimeSeconds"] = (int)defaults.ReferenceLifetime.TotalSeconds,
        };

        var binding = new SessionPolicyBinding();
        binding.Publish(new EffectiveSessionPolicy
        {
            BindingId = Guid.NewGuid(),
            Generation = 1,
            RepositoryPath = repository,
            Fingerprint = "test",
            NetworkHostRestriction = ["denied.example"],
            ResourceLimits = limits.ToImmutableDictionary(),
        });
        return binding;
    }

    private static WebFetchTool CreateTool(WebFetchAuthorizationAuthority authority, ReplyHandler handler)
    {
        var options = new WebFetchOptions();
        var fetcher = new WebContentFetcher(CreateTransport(handler), options, TestPromptLoader.Instance, new FakeTimeProvider());
        return new WebFetchTool(fetcher, authority, options, TestPromptLoader.Instance);
    }

    private static PublicHttpsWebContentTransport CreateTransport(ReplyHandler handler)
    {
        return new PublicHttpsWebContentTransport((_, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan });
        });
    }

    private sealed class ReplyHandler : HttpMessageHandler
    {
        public bool Redirect { get; init; }

        public HttpStatusCode RedirectStatus { get; init; } = HttpStatusCode.TemporaryRedirect;

        public bool RedirectAgain { get; init; }

        public List<(string Method, Uri? Uri, byte[] Body, string? ContentType, bool HasContent)> Requests { get; } = [];

        public int Count { get; private set; }

        public string? Method { get; private set; }

        public byte[] Body { get; private set; } = [];

        public string? ContentType { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Capture transport output without live DNS or HTTP.
            cancellationToken.ThrowIfCancellationRequested();
            Count++;
            Method = request.Method.Method;
            Body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            ContentType = request.Content?.Headers.ContentType?.ToString();
            Requests.Add((Method, request.RequestUri, Body, ContentType, request.Content is not null));

            // Redirect initial endpoints only, also exercising the independent redirect bound.
            if (Redirect && request.RequestUri?.AbsolutePath == "/start")
            {
                var redirect = new HttpResponseMessage(RedirectStatus);
                redirect.Headers.Location = new Uri("https://other.example/final");
                return redirect;
            }

            if (RedirectAgain && request.RequestUri?.AbsolutePath == "/final")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
                redirect.Headers.Location = new Uri("https://other.example/complete");
                return redirect;
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("content", Encoding.UTF8, "text/plain") };
        }
    }
}
