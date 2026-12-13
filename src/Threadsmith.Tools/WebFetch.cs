namespace Threadsmith.Tools;

using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Threadsmith.Core;

/// <summary>Source route authorized for a governed web fetch.</summary>
public enum WebFetchSourceKind
{
    /// <summary>A current search result reference or a page on a search-authorized hostname in the same run.</summary>
    SearchResult,

    /// <summary>A legacy exact one-shot URL grant created by a user action.</summary>
    DirectUrl,

    /// <summary>An exact URL authored in the current top-level user message.</summary>
    CurrentUserMessage,

    /// <summary>An exact direct group created through an explicit host authorization surface.</summary>
    ExplicitDirectGroup,

    /// <summary>An exact model-proposed URL approved for one pending invocation.</summary>
    ModelProposedApproved,

    /// <summary>A hostname explicitly approved for the current live session.</summary>
    SessionApprovedHost,

    /// <summary>A hostname in the ordinary user configuration's allowed network list.</summary>
    UserAllowedHost,
}

/// <summary>Closed fetch failure classifications safe for projection.</summary>
public enum WebFetchFailureKind
{
    /// <summary>The request or authorization was malformed or stale.</summary>
    InvalidRequest,

    /// <summary>An exact direct URL requires an explicit interactive or pre-existing host grant.</summary>
    DirectAuthorizationRequired,

    /// <summary>An interactive direct-URL approval was denied or cancelled.</summary>
    DirectAuthorizationDenied,

    /// <summary>The destination was not a public HTTPS endpoint.</summary>
    UnsafeDestination,

    /// <summary>A redirect was not authorized.</summary>
    RedirectDenied,

    /// <summary>The response media type is unsupported.</summary>
    UnsupportedContent,

    /// <summary>A transport, decoded, parser, or output bound was exceeded.</summary>
    LimitExceeded,

    /// <summary>The operation exceeded its deadline.</summary>
    Timeout,

    /// <summary>The remote endpoint failed.</summary>
    TransportFailure,
}

/// <summary>Stage at which fetched content was truncated.</summary>
public enum WebFetchTruncationStage
{
    /// <summary>No truncation occurred.</summary>
    None,

    /// <summary>Decoded source reached its configured bound.</summary>
    DecodedSource,

    /// <summary>Extracted readable text reached its configured bound.</summary>
    ExtractedText,
}

/// <summary>Bounded fetch request whose host-classified reference selects one authorized route.</summary>
public sealed record WebFetchRequest
{
    /// <summary>Opaque search/user URL reference or exact authorized public URL.</summary>
    public required string Reference { get; init; }

    /// <summary>Standard HTTP method; GET retains the existing read authorization route.</summary>
    public string Method { get; init; } = "GET";

    /// <summary>Optional bounded UTF-8 request body.</summary>
    public string? Body { get; init; }

    /// <summary>Optional body media type, defaulting to text/plain.</summary>
    public string? ContentType { get; init; }
}

/// <summary>Shared, side-effect-free validation for bounded HTTP requests.</summary>
public static class WebFetchRequestPolicy
{
    private static readonly UTF8Encoding _utf8 = new(false, true);

    /// <summary>Returns a normalized request without issuing or consuming authorization.</summary>
    public static WebFetchRequest Validate(WebFetchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var method = request.Method?.ToUpperInvariant();
        if (method is not ("GET" or "HEAD" or "POST" or "PUT" or "PATCH" or "DELETE" or "OPTIONS"))
        {
            throw new WebFetchException(WebFetchFailureKind.InvalidRequest, "The HTTP method is unsupported.");
        }

        // Bound exact UTF-8 bytes before allocating request content.
        if (request.Body is not null)
        {
            if (method is "GET" or "HEAD")
            {
                throw new WebFetchException(WebFetchFailureKind.InvalidRequest, "GET and HEAD cannot contain a body.");
            }

            try
            {
                if (request.Body.Length > 128 * 1024 || _utf8.GetByteCount(request.Body) > 128 * 1024)
                {
                    throw new WebFetchException(WebFetchFailureKind.InvalidRequest, "The request body exceeds 128 KiB of UTF-8.");
                }
            }
            catch (EncoderFallbackException)
            {
                throw new WebFetchException(WebFetchFailureKind.InvalidRequest, "The request body is not valid UTF-8 text.");
            }
        }
        else if (request.ContentType is not null)
        {
            throw new WebFetchException(WebFetchFailureKind.InvalidRequest, "Content type requires a request body.");
        }

        // Parse headers rather than forwarding unvalidated header text.
        string? contentType = null;
        if (request.Body is not null)
        {
            if (!MediaTypeHeaderValue.TryParse(request.ContentType ?? "text/plain", out var parsed)
                || parsed.MediaType?.Contains('*', StringComparison.Ordinal) != false
                || parsed.Parameters.Any(parameter => string.Equals(parameter.Name, "charset", StringComparison.OrdinalIgnoreCase)
                    && parameter.Value?.Trim('"').ToLowerInvariant() is not ("utf-8" or "utf8")))
            {
                throw new WebFetchException(WebFetchFailureKind.InvalidRequest, "The request content type must be valid and use UTF-8.");
            }

            parsed.CharSet = "utf-8";
            contentType = parsed.ToString();
        }

        return request with { Method = method, ContentType = contentType };
    }
}

/// <summary>One sanitized redirect hop containing no query data.</summary>
public sealed record WebFetchRedirect(string From, string To, bool SameOrigin);

/// <summary>Sanitized, query-free fetch provenance.</summary>
public sealed record WebFetchProvenance
{
    /// <summary>Activation route used.</summary>
    public WebFetchSourceKind SourceKind { get; init; }

    /// <summary>Sanitized requested public URL.</summary>
    public required string RequestedUrl { get; init; }

    /// <summary>Sanitized final public URL.</summary>
    public required string FinalUrl { get; init; }

    /// <summary>Digest of the exact requested transport URL.</summary>
    public required string RequestedUrlDigest { get; init; }

    /// <summary>Digest of the exact final transport URL.</summary>
    public required string FinalUrlDigest { get; init; }

    /// <summary>Bounded sanitized redirect chain.</summary>
    public IReadOnlyList<WebFetchRedirect> Redirects { get; init; } = [];

    /// <summary>UTC retrieval time.</summary>
    public DateTimeOffset RetrievedAt { get; init; }
}

/// <summary>Explicit truncation provenance.</summary>
public sealed record WebFetchTruncation(
    WebFetchTruncationStage Stage,
    string? Reason);

/// <summary>Bounded readable response framed as untrusted external evidence.</summary>
public sealed record WebFetchResponse
{
    /// <summary>Normalized HTTP request method.</summary>
    public string Method { get; init; } = "GET";

    /// <summary>Successful endpoint status code.</summary>
    public int StatusCode { get; init; } = 200;

    /// <summary>Full final URL for the live tool display only; excluded from persisted and model-visible output.</summary>
    [JsonIgnore]
    public string? ActivityUrl { get; init; }

    /// <summary>Sanitized retrieval provenance.</summary>
    public required WebFetchProvenance Provenance { get; init; }

    /// <summary>Declared/effective allowlisted media type.</summary>
    public required string MediaType { get; init; }

    /// <summary>Validated character encoding.</summary>
    public required string CharacterEncoding { get; init; }

    /// <summary>Optional bounded extracted title.</summary>
    public string? Title { get; init; }

    /// <summary>Bounded readable content.</summary>
    public required string Text { get; init; }

    /// <summary>SHA-256 digest of exact bounded decoded source.</summary>
    public required string SourceDigest { get; init; }

    /// <summary>SHA-256 digest of extracted text.</summary>
    public required string TextDigest { get; init; }

    /// <summary>Compressed bytes received.</summary>
    public long CompressedBytes { get; init; }

    /// <summary>Decoded source byte count.</summary>
    public long DecodedBytes { get; init; }

    /// <summary>Extracted character count.</summary>
    public int ExtractedCharacters { get; init; }

    /// <summary>Stable extractor implementation identity.</summary>
    public string ExtractionMethod { get; init; } = WebReadableTextExtractor.Version;

    /// <summary>Truncation details.</summary>
    public WebFetchTruncation Truncation { get; init; } = new(WebFetchTruncationStage.None, null);

    /// <summary>Mandatory immutable trust boundary.</summary>
    public required string TrustBoundary { get; init; }
}

/// <summary>Sanitized fetch exception with a closed failure kind.</summary>
public sealed class WebFetchException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="WebFetchException"/> class.</summary>
    public WebFetchException()
        : this(WebFetchFailureKind.TransportFailure, "The web fetch failed.")
    {
    }

    /// <summary>Initializes a new instance of the <see cref="WebFetchException"/> class.</summary>
    public WebFetchException(string message)
        : this(WebFetchFailureKind.TransportFailure, message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="WebFetchException"/> class.</summary>
    public WebFetchException(string message, Exception innerException)
        : this(WebFetchFailureKind.TransportFailure, message, innerException)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="WebFetchException"/> class with a closed failure kind.</summary>
    public WebFetchException(WebFetchFailureKind kind, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
    }

    /// <summary>Failure classification.</summary>
    public WebFetchFailureKind Kind { get; }
}

/// <summary>Validated security and resource bounds for web fetch.</summary>
public sealed record WebFetchOptions
{
    /// <summary>Maximum URL characters.</summary>
    public int MaximumUrlCharacters { get; init; } = 2048;

    /// <summary>Maximum manual redirect hops.</summary>
    public int MaximumRedirects { get; init; } = 3;

    /// <summary>Whole-operation deadline.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Maximum compressed bytes read.</summary>
    public int MaximumCompressedBytes { get; init; } = 1024 * 1024;

    /// <summary>Maximum decompressed bytes retained.</summary>
    public int MaximumDecodedBytes { get; init; } = 2 * 1024 * 1024;

    /// <summary>Maximum extracted characters.</summary>
    public int MaximumExtractedCharacters { get; init; } = 128 * 1024;

    /// <summary>Maximum HTML tokens processed.</summary>
    public int MaximumHtmlTokens { get; init; } = 100_000;

    /// <summary>Maximum HTML nesting depth.</summary>
    public int MaximumHtmlDepth { get; init; } = 128;

    /// <summary>Maximum JSON tokens processed.</summary>
    public int MaximumJsonTokens { get; init; } = 100_000;

    /// <summary>Maximum JSON nesting depth.</summary>
    public int MaximumJsonDepth { get; init; } = 64;

    /// <summary>Maximum individual decoded string length.</summary>
    public int MaximumStringCharacters { get; init; } = 128 * 1024;

    /// <summary>Maximum fresh user-message characters scanned for candidate URLs.</summary>
    public int MaximumScannedUserCharacters { get; init; } = 32768;

    /// <summary>Maximum candidate URLs recognized per fresh user message.</summary>
    public int MaximumUserUrlCandidates { get; init; } = 8;

    /// <summary>Maximum retained transient URL references and grants.</summary>
    public int MaximumReferences { get; init; } = 100;

    /// <summary>Search reference lifetime.</summary>
    public TimeSpan ReferenceLifetime { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Builds effective options while allowing repository-inclusive configuration only to narrow trusted ceilings.</summary>
    public static WebFetchOptions FromConfiguration(
        IConfiguration configuration,
        IConfiguration trustedConfiguration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(trustedConfiguration);
        var defaults = new WebFetchOptions();
        var options = new WebFetchOptions
        {
            MaximumUrlCharacters = NarrowInt("webFetch:maximumUrlCharacters", defaults.MaximumUrlCharacters),
            MaximumRedirects = NarrowInt("webFetch:maximumRedirects", defaults.MaximumRedirects),
            Timeout = TimeSpan.FromSeconds(NarrowInt("webFetch:timeoutSeconds", (int)defaults.Timeout.TotalSeconds)),
            MaximumCompressedBytes = NarrowInt("webFetch:maximumCompressedBytes", defaults.MaximumCompressedBytes),
            MaximumDecodedBytes = NarrowInt("webFetch:maximumDecodedBytes", defaults.MaximumDecodedBytes),
            MaximumExtractedCharacters = NarrowInt("webFetch:maximumExtractedCharacters", defaults.MaximumExtractedCharacters),
            MaximumHtmlTokens = NarrowInt("webFetch:maximumHtmlTokens", defaults.MaximumHtmlTokens),
            MaximumHtmlDepth = NarrowInt("webFetch:maximumHtmlDepth", defaults.MaximumHtmlDepth),
            MaximumJsonTokens = NarrowInt("webFetch:maximumJsonTokens", defaults.MaximumJsonTokens),
            MaximumJsonDepth = NarrowInt("webFetch:maximumJsonDepth", defaults.MaximumJsonDepth),
            MaximumStringCharacters = NarrowInt("webFetch:maximumStringCharacters", defaults.MaximumStringCharacters),
            MaximumScannedUserCharacters = NarrowInt("webFetch:maximumScannedUserCharacters", defaults.MaximumScannedUserCharacters),
            MaximumUserUrlCandidates = NarrowInt("webFetch:maximumUserUrlCandidates", defaults.MaximumUserUrlCandidates),
            MaximumReferences = NarrowInt("webFetch:maximumReferences", defaults.MaximumReferences),
            ReferenceLifetime = TimeSpan.FromSeconds(NarrowInt("webFetch:referenceLifetimeSeconds", (int)defaults.ReferenceLifetime.TotalSeconds)),
        };
        options.Validate();
        return options;

        int NarrowInt(string key, int defaultValue)
        {
            var trustedCeiling = trustedConfiguration.GetValue(key, defaultValue);
            var requestedValue = configuration.GetValue(key, trustedCeiling);
            return Math.Min(requestedValue, trustedCeiling);
        }
    }

    /// <summary>Validates compiled/narrowed limits.</summary>
    public static WebFetchOptions FromPolicy(EffectiveSessionPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var options = new WebFetchOptions
        {
            MaximumUrlCharacters = policy.ResourceLimits["webFetch:maximumUrlCharacters"],
            MaximumRedirects = policy.ResourceLimits["webFetch:maximumRedirects"],
            Timeout = TimeSpan.FromSeconds(policy.ResourceLimits["webFetch:timeoutSeconds"]),
            MaximumCompressedBytes = policy.ResourceLimits["webFetch:maximumCompressedBytes"],
            MaximumDecodedBytes = policy.ResourceLimits["webFetch:maximumDecodedBytes"],
            MaximumExtractedCharacters = policy.ResourceLimits["webFetch:maximumExtractedCharacters"],
            MaximumHtmlTokens = policy.ResourceLimits["webFetch:maximumHtmlTokens"],
            MaximumHtmlDepth = policy.ResourceLimits["webFetch:maximumHtmlDepth"],
            MaximumJsonTokens = policy.ResourceLimits["webFetch:maximumJsonTokens"],
            MaximumJsonDepth = policy.ResourceLimits["webFetch:maximumJsonDepth"],
            MaximumStringCharacters = policy.ResourceLimits["webFetch:maximumStringCharacters"],
            MaximumScannedUserCharacters = policy.ResourceLimits["webFetch:maximumScannedUserCharacters"],
            MaximumUserUrlCandidates = policy.ResourceLimits["webFetch:maximumUserUrlCandidates"],
            MaximumReferences = policy.ResourceLimits["webFetch:maximumReferences"],
            ReferenceLifetime = TimeSpan.FromSeconds(policy.ResourceLimits["webFetch:referenceLifetimeSeconds"]),
        };
        options.Validate();
        return options;
    }

    /// <summary>Validates compiled/narrowed limits.</summary>
    public void Validate()
    {
        var maximumSerializedBytes = (MaximumExtractedCharacters * 6m)
            + (MaximumUrlCharacters * ((MaximumRedirects * 2m) + 4))
            + (128 * 1024);
        if (maximumSerializedBytes > int.MaxValue)
        {
            throw new InvalidOperationException("Web-fetch limits exceed the supported 32-bit serialized tool-output bound.");
        }

        if (MaximumScannedUserCharacters <= 0 || MaximumUserUrlCandidates <= 0 || MaximumReferences <= 0
            || MaximumUrlCharacters <= 0
            || MaximumRedirects < 0
            || Timeout <= TimeSpan.Zero || Timeout > TimeSpan.FromMilliseconds(uint.MaxValue - 1L)
            || MaximumCompressedBytes <= 0
            || MaximumDecodedBytes <= 0
            || MaximumExtractedCharacters <= 0
            || MaximumHtmlTokens <= 0
            || MaximumHtmlDepth <= 0
            || MaximumJsonTokens <= 0
            || MaximumJsonDepth <= 0
            || MaximumStringCharacters <= 0
            || ReferenceLifetime <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("Web-fetch limits are invalid.");
        }
    }

    /// <summary>Captured host authority for transport admission and every redirect.</summary>
    internal ToolInvocationContext? Invocation { get; init; }

    /// <summary>Transient per-call request, never part of configured options state.</summary>
    internal WebFetchRequest? Request { get; init; }

    /// <summary>Transient admission marker called only at the non-GET send boundary.</summary>
    internal Action? MarkDispatched { get; init; }
}

/// <summary>Thread-safe effective fetch limits that can follow the active repository.</summary>
public sealed class WebFetchOptionsState
{
    private readonly IConfiguration? _trustedConfiguration;
    private readonly SessionPolicyBinding? _policyBinding;
    private WebFetchOptions _current;

    /// <summary>Initializes a new instance of the <see cref="WebFetchOptionsState"/> class with fixed effective limits.</summary>
    public WebFetchOptionsState(WebFetchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        TrustedCeiling = options;
        _current = options;
    }

    /// <summary>Initializes a new instance of the <see cref="WebFetchOptionsState"/> class from layered configuration.</summary>
    public WebFetchOptionsState(IConfiguration configuration, IConfiguration trustedConfiguration, SessionPolicyBinding? policyBinding = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(trustedConfiguration);
        _trustedConfiguration = trustedConfiguration;
        _policyBinding = policyBinding;
        TrustedCeiling = WebFetchOptions.FromConfiguration(trustedConfiguration, trustedConfiguration);
        _current = policyBinding is null ? WebFetchOptions.FromConfiguration(configuration, trustedConfiguration) : WebFetchOptions.FromPolicy(policyBinding.Current);
    }

    /// <summary>Gets the stable repository-excluding ceiling used for immutable enforcement metadata.</summary>
    public WebFetchOptions TrustedCeiling { get; }

    /// <summary>Gets one immutable effective snapshot for an authorization or retrieval operation.</summary>
    public WebFetchOptions Current => _policyBinding is null ? Volatile.Read(ref _current) : WebFetchOptions.FromPolicy(_policyBinding.Current);

    /// <summary>Rebinds effective narrowing values to the specified repository configuration.</summary>
    public Task BindRepositoryAsync(string repositoryRoot, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        cancellationToken.ThrowIfCancellationRequested();
        if (_policyBinding is not null)
        {
            return Task.CompletedTask;
        }

        if (_trustedConfiguration is null)
        {
            throw new InvalidOperationException("Fixed web-fetch options cannot be rebound to another repository.");
        }

        var configurationPath = Path.Combine(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryRoot)),
            ".threadsmith",
            "config.json");
        var repositoryConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(ConfigurationDocument.Flatten(ConfigurationDocument.Read(configurationPath)))
            .Build();
        var next = WebFetchOptions.FromConfiguration(
            repositoryConfiguration,
            _trustedConfiguration);
        Volatile.Write(ref _current, next);
        return Task.CompletedTask;
    }

    /// <summary>Gets the live session-only permission bypass for route activation.</summary>
    internal bool IsYoloEnabled => _policyBinding?.YoloMode.IsEnabled == true;
}

/// <summary>One transient protected transport response.</summary>
public sealed record WebFetchTransportResponse(
    Uri RequestedUri,
    Uri FinalUri,
    HttpStatusCode StatusCode,
    string MediaType,
    string? CharacterSet,
    string? ContentEncoding,
    byte[] Body,
    long CompressedBytes,
    IReadOnlyList<(Uri From, Uri To)> Redirects);

/// <summary>Credential-free bounded fetch transport boundary.</summary>
public interface IWebContentTransport
{
    /// <summary>Retrieves one authorized HTTPS document with per-hop endpoint enforcement.</summary>
    Task<WebFetchTransportResponse> GetAsync(
        Uri uri,
        WebFetchSourceKind sourceKind,
        IReadOnlySet<string> authorizedDirectUrlDigests,
        WebFetchOptions options,
        CancellationToken cancellationToken = default);
}

/// <summary>Provider-neutral readable web-content boundary.</summary>
public interface IWebContentFetcher
{
    /// <summary>Fetches and extracts one authorized document.</summary>
    Task<WebFetchResponse> FetchAsync(
        Uri uri,
        WebFetchSourceKind sourceKind,
        IReadOnlySet<string> authorizedDirectUrlDigests,
        ToolInvocationContext? invocation = null,
        TimeSpan? executionTimeout = null,
        WebFetchRequest? request = null,
        Action? markDispatched = null,
        CancellationToken cancellationToken = default);
}

/// <summary>Strict public-HTTPS URL normalization and safe provenance projection.</summary>
public static class WebFetchUrlPolicy
{
    /// <summary>Parses and canonicalizes one exact transport URL.</summary>
    public static Uri Normalize(string value, int maximumCharacters)
    {
        return Normalize(value, maximumCharacters, allowUnrestrictedDestinations: false);
    }

    /// <summary>Returns a query-free URL suitable for logs, evidence, and model projection.</summary>
    public static string Sanitize(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return new UriBuilder(uri) { Query = string.Empty, Fragment = string.Empty, UserName = string.Empty, Password = string.Empty }
            .Uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
    }

    /// <summary>Computes a non-reversible exact URL identity.</summary>
    public static string Digest(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri))).ToLowerInvariant();
    }

    /// <summary>Returns whether two URLs share an exact HTTPS origin.</summary>
    public static bool SameOrigin(Uri left, Uri right)
    {
        return string.Equals(left.Scheme, right.Scheme, StringComparison.OrdinalIgnoreCase)
                && string.Equals(left.IdnHost, right.IdnHost, StringComparison.OrdinalIgnoreCase)
                && left.Port == right.Port;
    }

    /// <summary>Validates HTTP syntax while optionally bypassing destination restrictions for a live YOLO invocation.</summary>
    internal static Uri Normalize(string value, int maximumCharacters, bool allowUnrestrictedDestinations)
    {
        // Bound the input before parsing a transport URL.
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Length > maximumCharacters || value.Any(char.IsControl))
        {
            throw new WebFetchException(WebFetchFailureKind.InvalidRequest, "The fetch URL violates host bounds.");
        }

        // Keep supported protocol syntax distinct from normal-mode destination permissions.
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && (!allowUnrestrictedDestinations || uri.Scheme != Uri.UriSchemeHttp))
            || !string.IsNullOrEmpty(uri.UserInfo)
            || (!allowUnrestrictedDestinations && uri.Port != 443)
            || string.IsNullOrWhiteSpace(uri.IdnHost)
            || uri.IdnHost.Length > 253)
        {
            var message = allowUnrestrictedDestinations
                ? "Only absolute HTTP(S) URLs without embedded credentials are supported."
                : "Only absolute public HTTPS URLs without credentials or non-default ports are supported.";
            throw new WebFetchException(WebFetchFailureKind.InvalidRequest, message);
        }

        // Normalize international hostnames and remove non-transport fragments.
        try
        {
            _ = new IdnMapping().GetAscii(uri.IdnHost);
        }
        catch (ArgumentException exception)
        {
            throw new WebFetchException(WebFetchFailureKind.InvalidRequest, "The fetch hostname is invalid.", exception);
        }

        var builder = new UriBuilder(uri) { Fragment = string.Empty };
        return builder.Uri;
    }
}

/// <summary>Fail-closed classifier for public Internet addresses.</summary>
public static class PublicIpAddressPolicy
{
    /// <summary>Rejects non-public, reserved, metadata, mapped-unsafe, and ambiguous addresses.</summary>
    public static bool IsPublic(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var value = ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
            return !Ipv4Denied.Any(range => (value & range.Mask) == range.Network);
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6
            || IPAddress.IsLoopback(address)
            || address.Equals(IPAddress.IPv6Any)
            || address.Equals(IPAddress.IPv6None)
            || address.IsIPv6LinkLocal
            || address.IsIPv6Multicast
            || address.IsIPv6SiteLocal)
        {
            return false;
        }

        return HasPrefix(bytes, [0x20], 3)
            && !HasPrefix(bytes, [0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00], 96)
            && !HasPrefix(bytes, [0xfc], 7)
            && !HasPrefix(bytes, [0x00, 0x64, 0xff, 0x9b, 0x00, 0x01], 48)
            && !HasPrefix(bytes, [0x00, 0x64, 0xff, 0x9b, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00], 96)
            && !HasPrefix(bytes, [0x20, 0x02], 16)
            && !HasPrefix(bytes, [0x20, 0x01, 0x0d, 0xb8], 32)
            && !HasPrefix(bytes, [0x20, 0x01, 0x00], 23)
            && !HasPrefix(bytes, [0x20, 0x01, 0x00, 0x02], 48)
            && !HasPrefix(bytes, [0x20, 0x01, 0x00, 0x10], 28)
            && !HasPrefix(bytes, [0x3f, 0xfe], 16)
            && !HasPrefix(bytes, [0x01, 0x00], 8);
    }

    /// <summary>Requires a non-empty homogeneous set of public addresses.</summary>
    public static void EnsureAllPublic(IReadOnlyList<IPAddress> addresses)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        if (addresses.Count == 0 || addresses.Any(address => !IsPublic(address)))
        {
            throw new WebFetchException(WebFetchFailureKind.UnsafeDestination, "The destination did not resolve exclusively to public addresses.");
        }
    }

    /// <summary>Connects to a validated public address without a second DNS lookup.</summary>
    public static ValueTask<Stream> ConnectAsync(IPAddress address, int port, CancellationToken cancellationToken)
    {
        return ConnectAsync(address, port, allowUnrestrictedDestinations: false, cancellationToken);
    }

    /// <summary>Connects to the pinned address under the captured session destination permissions.</summary>
    internal static async ValueTask<Stream> ConnectAsync(IPAddress address, int port, bool allowUnrestrictedDestinations, CancellationToken cancellationToken)
    {
        // Normal execution rejects private endpoints, while YOLO bypasses destination permissions.
        if (!allowUnrestrictedDestinations)
        {
            EnsureAllPublic([address]);
        }

        // Transfer socket ownership only after a successful cancellable connection.
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static readonly (uint Network, uint Mask)[] Ipv4Denied =
    [
        Cidr(0, 0, 0, 0, 8), Cidr(10, 0, 0, 0, 8), Cidr(100, 64, 0, 0, 10),
        Cidr(127, 0, 0, 0, 8), Cidr(169, 254, 0, 0, 16), Cidr(172, 16, 0, 0, 12),
        Cidr(192, 0, 0, 0, 24), Cidr(192, 0, 2, 0, 24), Cidr(192, 88, 99, 0, 24),
        Cidr(192, 168, 0, 0, 16), Cidr(198, 18, 0, 0, 15), Cidr(198, 51, 100, 0, 24),
        Cidr(203, 0, 113, 0, 24), Cidr(224, 0, 0, 0, 4), Cidr(240, 0, 0, 0, 4),
        Cidr(255, 255, 255, 255, 32), Cidr(169, 254, 169, 254, 32),
    ];

    private static (uint Network, uint Mask) Cidr(byte a, byte b, byte c, byte d, int prefix)
    {
        var value = ((uint)a << 24) | ((uint)b << 16) | ((uint)c << 8) | d;
        var mask = prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);
        return (value & mask, mask);
    }

    private static bool HasPrefix(byte[] address, byte[] prefix, int bits)
    {
        for (var bit = 0; bit < bits; bit++)
        {
            if (((address[bit / 8] >> (7 - (bit % 8))) & 1) != ((prefix[bit / 8] >> (7 - (bit % 8))) & 1))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>Credential-free HTTPS transport with manual redirects and connection-time IP pinning.</summary>
public sealed class PublicHttpsWebContentTransport : IWebContentTransport
{
    private readonly Func<Uri, bool, CancellationToken, Task<HttpClient>> _clientFactory;

    /// <summary>Initializes a new instance of the <see cref="PublicHttpsWebContentTransport"/> class with public-endpoint pinning.</summary>
    public PublicHttpsWebContentTransport()
    {
        _clientFactory = CreatePinnedClientAsync;
    }

    /// <summary>Initializes a new instance of the <see cref="PublicHttpsWebContentTransport"/> class with owned per-hop clients for tests.</summary>
    internal PublicHttpsWebContentTransport(Func<Uri, CancellationToken, Task<HttpClient>> clientFactory)
    {
        ArgumentNullException.ThrowIfNull(clientFactory);
        _clientFactory = (uri, _, token) => clientFactory(uri, token);
    }

    /// <inheritdoc />
    public async Task<WebFetchTransportResponse> GetAsync(
        Uri uri,
        WebFetchSourceKind sourceKind,
        IReadOnlySet<string> authorizedDirectUrlDigests,
        WebFetchOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(authorizedDirectUrlDigests);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        var fetchRequest = WebFetchRequestPolicy.Validate(options.Request ?? new WebFetchRequest { Reference = uri.AbsoluteUri });
        var yolo = options.Invocation?.PolicyBinding?.YoloMode.IsEnabled == true;
        var current = WebFetchUrlPolicy.Normalize(uri.AbsoluteUri, options.MaximumUrlCharacters, yolo);
        var redirects = new List<(Uri From, Uri To)>();
        for (var hop = 0; ; hop++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (options.Invocation?.SecurityPolicy is { } policy)
            {
                options.Invocation.PolicyBinding?.Validate(policy);
                if (options.Invocation.PolicyBinding?.YoloMode.IsEnabled != true
                    && !policy.NetworkHostRestriction.IsDefault
                    && !policy.NetworkHostRestriction.Contains(current.IdnHost, StringComparer.OrdinalIgnoreCase))
                {
                    throw new WebFetchException(WebFetchFailureKind.RedirectDenied, "The mandatory outbound policy denies this host.");
                }
            }

            if (options.Invocation?.PolicyBinding?.YoloMode.IsEnabled != true
                && sourceKind is WebFetchSourceKind.DirectUrl
                    or WebFetchSourceKind.CurrentUserMessage
                    or WebFetchSourceKind.ExplicitDirectGroup
                    or WebFetchSourceKind.ModelProposedApproved
                && !authorizedDirectUrlDigests.Contains(WebFetchUrlPolicy.Digest(current)))
            {
                throw new WebFetchException(WebFetchFailureKind.RedirectDenied, "The direct fetch target was not explicitly authorized.");
            }

            // Resolve and pin each admitted hop; only YOLO may target private endpoints.
            using var client = await _clientFactory(current, yolo, cancellationToken);
            using var request = new HttpRequestMessage(new HttpMethod(fetchRequest.Method), current);
            if (fetchRequest.Body is not null)
            {
                request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(fetchRequest.Body));
                request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(fetchRequest.ContentType ?? "text/plain; charset=utf-8");
            }

            request.Headers.UserAgent.ParseAdd("Threadsmith.NET/1.0");
            request.Headers.Accept.ParseAdd("text/html, text/plain, text/markdown, application/xhtml+xml, application/json");
            cancellationToken.ThrowIfCancellationRequested();
            if (fetchRequest.Method != "GET")
            {
                options.MarkDispatched?.Invoke();
            }

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                if (!yolo && fetchRequest.Method != "GET")
                {
                    throw new WebFetchException(WebFetchFailureKind.RedirectDenied, "Redirects are denied for non-GET requests.");
                }

                if (hop >= options.MaximumRedirects || response.Headers.Location is null)
                {
                    throw new WebFetchException(WebFetchFailureKind.RedirectDenied, "The redirect chain was missing, malformed, or exceeded its bound.");
                }

                var target = WebFetchUrlPolicy.Normalize(new Uri(current, response.Headers.Location).AbsoluteUri, options.MaximumUrlCharacters, yolo);
                if (options.Invocation?.PolicyBinding?.YoloMode.IsEnabled != true
                    && sourceKind is WebFetchSourceKind.SearchResult or WebFetchSourceKind.SessionApprovedHost or WebFetchSourceKind.UserAllowedHost
                    && !WebFetchUrlPolicy.SameOrigin(current, target))
                {
                    throw new WebFetchException(WebFetchFailureKind.RedirectDenied, "Cross-origin hostname-authorized redirects are denied.");
                }

                if (redirects.Any(item => item.From == target || item.To == target))
                {
                    throw new WebFetchException(WebFetchFailureKind.RedirectDenied, "A redirect loop was detected.");
                }

                // Apply retrieval redirects only after admission; discarded content cannot return on later hops.
                if (response.StatusCode == HttpStatusCode.SeeOther)
                {
                    fetchRequest = fetchRequest with { Method = fetchRequest.Method == "HEAD" ? "HEAD" : "GET", Body = null, ContentType = null };
                }
                else if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found && fetchRequest.Method == "POST")
                {
                    fetchRequest = fetchRequest with { Method = "GET", Body = null, ContentType = null };
                }

                redirects.Add((current, target));
                current = target;
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new WebFetchException(WebFetchFailureKind.TransportFailure, $"The public endpoint returned HTTP {(int)response.StatusCode}.");
            }

            // HEAD and explicit no-content successes never read or decode an entity body.
            if (fetchRequest.Method == "HEAD" || response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.ResetContent)
            {
                return new WebFetchTransportResponse(uri, current, response.StatusCode, "text/plain", "utf-8", null, [], 0, redirects);
            }

            // Admit textual media before reading compressed bytes and applying the independent decoded-byte bound.
            var mediaType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant()
                ?? throw new WebFetchException(WebFetchFailureKind.UnsupportedContent, "A declared textual media type is required.");
            ValidateMediaType(mediaType);
            var compressed = await ReadBoundedAsync(response.Content, options.MaximumCompressedBytes, cancellationToken);
            var encoding = response.Content.Headers.ContentEncoding.FirstOrDefault()?.ToLowerInvariant();
            var decoded = await DecodeContentAsync(compressed, encoding, options.MaximumDecodedBytes, cancellationToken);
            return new WebFetchTransportResponse(
                uri,
                current,
                response.StatusCode,
                mediaType,
                response.Content.Headers.ContentType?.CharSet,
                encoding,
                decoded,
                compressed.LongLength,
                redirects);
        }
    }

    private static async Task<HttpClient> CreatePinnedClientAsync(Uri uri, bool allowUnrestrictedDestinations, CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(uri.IdnHost, cancellationToken);
        if (!allowUnrestrictedDestinations)
        {
            PublicIpAddressPolicy.EnsureAllPublic(addresses);
        }

        var selected = addresses.OrderBy(address => address.AddressFamily).ThenBy(address => address.ToString(), StringComparer.Ordinal).First();
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            UseProxy = false,
            Credentials = null,
            PreAuthenticate = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = (context, token) => PublicIpAddressPolicy.ConnectAsync(selected, context.DnsEndPoint.Port, allowUnrestrictedDestinations, token),
        };
        return new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int maximumBytes, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > maximumBytes)
        {
            throw new WebFetchException(WebFetchFailureKind.LimitExceeded, "The compressed response exceeded its bound.");
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        return await ReadStreamBoundedAsync(stream, maximumBytes, cancellationToken);
    }

    private static async Task<byte[]> DecodeContentAsync(byte[] input, string? encoding, int maximumBytes, CancellationToken cancellationToken)
    {
        await using var source = new MemoryStream(input, writable: false);
        await using Stream decoded = encoding switch
        {
            null or "identity" => source,
            "gzip" => new GZipStream(source, CompressionMode.Decompress, leaveOpen: false),
            "deflate" => new DeflateStream(source, CompressionMode.Decompress, leaveOpen: false),
            "br" => new BrotliStream(source, CompressionMode.Decompress, leaveOpen: false),
            _ => throw new WebFetchException(WebFetchFailureKind.UnsupportedContent, "The content encoding is unsupported."),
        };
        return await ReadStreamBoundedAsync(decoded, maximumBytes, cancellationToken);
    }

    private static async Task<byte[]> ReadStreamBoundedAsync(Stream stream, int maximumBytes, CancellationToken cancellationToken)
    {
        await using var output = new MemoryStream(Math.Min(maximumBytes, 64 * 1024));
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                return output.ToArray();
            }

            if (output.Length + read > maximumBytes)
            {
                throw new WebFetchException(WebFetchFailureKind.LimitExceeded, "The decoded response exceeded its bound.");
            }

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    private static void ValidateMediaType(string mediaType)
    {
        if (mediaType is not "text/html" and not "text/plain" and not "text/markdown"
            and not "application/xhtml+xml" and not "application/json"
            && !(mediaType.StartsWith("application/", StringComparison.Ordinal)
                && mediaType.EndsWith("+json", StringComparison.Ordinal)))
        {
            throw new WebFetchException(WebFetchFailureKind.UnsupportedContent, "The response media type is not in the textual allowlist.");
        }
    }
}

/// <summary>Deterministic bounded readable-text extraction.</summary>
public static class WebReadableTextExtractor
{
    /// <summary>Stable extractor version included in provenance.</summary>
    public const string Version = "threadsmith-readable-text-v1";

    private static readonly HashSet<string> _activeHtmlElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "template", "noscript", "svg", "form", "iframe", "object", "embed",
    };

    private static readonly HashSet<string> _blockHtmlElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "title", "h1", "h2", "h3", "h4", "h5", "h6", "p", "div", "li", "pre", "code", "tr", "td", "th", "br", "blockquote",
    };

    /// <summary>Extracts allowlisted textual input within parser-specific limits.</summary>
    public static (string Text, string? Title, bool Truncated) Extract(
        string source,
        string mediaType,
        WebFetchOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaType);
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        string text;
        string? title = null;
        if (mediaType is "text/html" or "application/xhtml+xml")
        {
            (text, title) = ExtractHtml(source, options, cancellationToken);
        }
        else if (mediaType == "application/json" || mediaType.EndsWith("+json", StringComparison.Ordinal))
        {
            text = ExtractJson(source, options, cancellationToken);
        }
        else
        {
            text = source;
        }

        text = Normalize(text, cancellationToken);
        var truncated = text.Length > options.MaximumExtractedCharacters;
        return (truncated ? text[..options.MaximumExtractedCharacters] : text, title, truncated);
    }

    private static readonly HashSet<string> _htmlVoidElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr",
    };

    private static string ExtractJson(string source, WebFetchOptions options, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions
        {
            MaxDepth = options.MaximumJsonDepth,
            CommentHandling = JsonCommentHandling.Disallow,
        });
        var output = new StringBuilder(Math.Min(source.Length, options.MaximumExtractedCharacters));
        var tokens = 0;
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++tokens > options.MaximumJsonTokens)
            {
                throw new WebFetchException(WebFetchFailureKind.LimitExceeded, "JSON token count exceeded the parser bound.");
            }

            if (reader.TokenType is JsonTokenType.PropertyName or JsonTokenType.String)
            {
                var value = reader.GetString() ?? string.Empty;
                if (value.Length > options.MaximumStringCharacters)
                {
                    throw new WebFetchException(WebFetchFailureKind.LimitExceeded, "A JSON string exceeded the parser bound.");
                }

                output.Append(value).Append(reader.TokenType == JsonTokenType.PropertyName ? ": " : "\n");
            }
            else if (reader.TokenType is JsonTokenType.Number or JsonTokenType.True or JsonTokenType.False or JsonTokenType.Null)
            {
                output.Append(Encoding.UTF8.GetString(reader.ValueSpan)).Append('\n');
            }
        }

        return output.ToString();
    }

    private static (string Text, string? Title) ExtractHtml(
        string source,
        WebFetchOptions options,
        CancellationToken cancellationToken)
    {
        var output = new StringBuilder(Math.Min(source.Length, options.MaximumExtractedCharacters));
        var title = new StringBuilder(300);
        var elements = new Stack<HtmlElementState>();
        var tokens = 0;
        var index = 0;
        while (index < source.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tagStart = source.IndexOf('<', index);
            var textEnd = tagStart < 0 ? source.Length : tagStart;
            if (!IsSuppressed(elements) && textEnd > index)
            {
                AppendDecodedHtmlText(
                    source,
                    index,
                    textEnd,
                    output,
                    elements.Any(element => element.Name.Equals("title", StringComparison.OrdinalIgnoreCase)) ? title : null,
                    cancellationToken);
            }

            if (tagStart < 0)
            {
                break;
            }

            if (++tokens > options.MaximumHtmlTokens)
            {
                throw new WebFetchException(WebFetchFailureKind.LimitExceeded, "HTML token count exceeded the parser bound.");
            }

            if (source.AsSpan(tagStart).StartsWith("<!--", StringComparison.Ordinal))
            {
                var commentEnd = source.IndexOf("-->", tagStart + 4, StringComparison.Ordinal);
                index = commentEnd < 0 ? source.Length : commentEnd + 3;
                continue;
            }

            var tagEnd = source.IndexOf('>', tagStart + 1);
            if (tagEnd < 0 || tagEnd - tagStart > 8192)
            {
                throw new WebFetchException(WebFetchFailureKind.LimitExceeded, "An HTML token exceeded the parser bound.");
            }

            var token = source.AsSpan(tagStart + 1, tagEnd - tagStart - 1);
            var closing = token.TrimStart().StartsWith("/", StringComparison.Ordinal);
            var declaration = token.TrimStart().StartsWith("!", StringComparison.Ordinal)
                || token.TrimStart().StartsWith("?", StringComparison.Ordinal);
            var name = ReadHtmlElementName(token, closing);
            if (_blockHtmlElements.Contains(name) && !IsSuppressed(elements))
            {
                output.Append('\n');
            }

            if (closing)
            {
                PopThrough(elements, name);
            }
            else if (!declaration && name.Length > 0 && !_htmlVoidElements.Contains(name) && !token.TrimEnd().EndsWith("/", StringComparison.Ordinal))
            {
                var suppressed = IsSuppressed(elements) || _activeHtmlElements.Contains(name) || HasHiddenAttribute(token);
                elements.Push(new HtmlElementState(name, suppressed));
                if (elements.Count > options.MaximumHtmlDepth)
                {
                    throw new WebFetchException(WebFetchFailureKind.LimitExceeded, "HTML nesting exceeded the parser bound.");
                }
            }

            index = tagEnd + 1;
        }

        var normalizedTitle = Normalize(title.ToString(), cancellationToken);
        return (output.ToString(), normalizedTitle.Length == 0 ? null : normalizedTitle);
    }

    private static void AppendDecodedHtmlText(
        string source,
        int start,
        int end,
        StringBuilder output,
        StringBuilder? title,
        CancellationToken cancellationToken)
    {
        const int chunkCharacters = 4096;
        var index = start;
        while (index < end)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Extend a chunk across a nearby entity terminator before decoding its text.
            var chunkEnd = Math.Min(index + chunkCharacters, end);
            if (chunkEnd < end)
            {
                var lastAmpersand = source.LastIndexOf('&', chunkEnd - 1, chunkEnd - index);
                var lastSemicolon = source.LastIndexOf(';', chunkEnd - 1, chunkEnd - index);
                if (lastAmpersand > lastSemicolon)
                {
                    var nextSemicolon = source.IndexOf(';', chunkEnd, Math.Min(64, end - chunkEnd));
                    if (nextSemicolon >= 0)
                    {
                        chunkEnd = nextSemicolon + 1;
                    }
                }
            }

            var decoded = WebUtility.HtmlDecode(source[index..chunkEnd]);
            output.Append(decoded);
            title?.Append(decoded);
            index = chunkEnd;
        }
    }

    private static string ReadHtmlElementName(ReadOnlySpan<char> token, bool closing)
    {
        token = token.TrimStart();
        if (closing)
        {
            token = token[1..].TrimStart();
        }

        var length = 0;
        while (length < token.Length && (char.IsAsciiLetterOrDigit(token[length]) || token[length] is '-' or ':'))
        {
            length++;
        }

        return token[..length].ToString();
    }

    private static bool HasHiddenAttribute(ReadOnlySpan<char> token)
    {
        var attributes = token.ToString();
        return ContainsHtmlAttribute(attributes, "hidden")
            || ContainsHtmlAttributeValue(attributes, "aria-hidden", "true")
            || ContainsCssHiddenValue(attributes, "display", "none")
            || ContainsCssHiddenValue(attributes, "visibility", "hidden");
    }

    private static bool ContainsHtmlAttribute(string token, string attribute)
    {
        return token.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Skip(1)
                .Any(part => part.Equals(attribute, StringComparison.OrdinalIgnoreCase)
                    || part.StartsWith(attribute + "=", StringComparison.OrdinalIgnoreCase));
    }

    private static bool ContainsHtmlAttributeValue(string token, string attribute, string value)
    {
        var index = token.IndexOf(attribute, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return false;
        }

        var remainder = token[(index + attribute.Length)..].TrimStart();
        return remainder.StartsWith('=')
            && remainder[1..].TrimStart([' ', '\t', '\r', '\n', '\'', '"'])
                .StartsWith(value, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsCssHiddenValue(string token, string property, string value)
    {
        var style = token.IndexOf("style", StringComparison.OrdinalIgnoreCase);
        if (style < 0)
        {
            return false;
        }

        var compact = token[style..].Replace(" ", string.Empty, StringComparison.Ordinal);
        return compact.Contains(property + ":" + value, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSuppressed(IEnumerable<HtmlElementState> elements)
    {
        return elements.Any(element => element.Suppressed);
    }

    private static void PopThrough(Stack<HtmlElementState> elements, string name)
    {
        if (!elements.Any(element => element.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        while (elements.Count > 0)
        {
            var element = elements.Pop();
            if (element.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }
    }

    private static string Normalize(string value, CancellationToken cancellationToken)
    {
        var clean = new StringBuilder(value.Length);
        var pendingSpace = false;
        var pendingNewline = false;
        for (var index = 0; index < value.Length; index++)
        {
            if ((index & 4095) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var character = value[index];
            if (character is '\r' or '\n')
            {
                pendingNewline = clean.Length > 0;
                pendingSpace = false;
            }
            else if (char.IsWhiteSpace(character))
            {
                pendingSpace = clean.Length > 0 && !pendingNewline;
            }
            else if (!char.IsControl(character))
            {
                if (pendingNewline)
                {
                    clean.Append('\n');
                }
                else if (pendingSpace)
                {
                    clean.Append(' ');
                }

                clean.Append(character);
                pendingNewline = false;
                pendingSpace = false;
            }
        }

        return clean.ToString();
    }

    private sealed record HtmlElementState(string Name, bool Suppressed);
}

/// <summary>Fetches, decodes, extracts, digests, and sanitizes one authorized document.</summary>
public sealed class WebContentFetcher : IWebContentFetcher
{
    private readonly TimeProvider _timeProvider;
    private readonly WebFetchOptionsState _options;
    private readonly IPromptLoader _prompts;
    private readonly IWebContentTransport _transport;

    /// <summary>Initializes a new instance of the <see cref="WebContentFetcher"/> class with fixed effective limits.</summary>
    public WebContentFetcher(IWebContentTransport transport, WebFetchOptions options, IPromptLoader prompts, TimeProvider? timeProvider = null)
        : this(transport, new WebFetchOptionsState(options), prompts, timeProvider)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="WebContentFetcher"/> class with rebindable effective limits.</summary>
    public WebContentFetcher(IWebContentTransport transport, WebFetchOptionsState options, IPromptLoader prompts, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(prompts);
        _transport = transport;
        _options = options;
        _prompts = prompts;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<WebFetchResponse> FetchAsync(
        Uri uri,
        WebFetchSourceKind sourceKind,
        IReadOnlySet<string> authorizedDirectUrlDigests,
        ToolInvocationContext? invocation = null,
        TimeSpan? executionTimeout = null,
        WebFetchRequest? request = null,
        Action? markDispatched = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var validatedRequest = WebFetchRequestPolicy.Validate(request ?? new WebFetchRequest { Reference = uri.AbsoluteUri });
        var options = (invocation?.SecurityPolicy is { } policy ? WebFetchOptions.FromPolicy(policy) : _options.Current) with
        {
            Invocation = invocation,
            Request = validatedRequest,
            MarkDispatched = validatedRequest.Method == "GET" ? null : markDispatched,
        };
        using var executionDeadline = new CancellationTokenSource(executionTimeout ?? options.Timeout, _timeProvider);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, executionDeadline.Token);
        WebFetchTransportResponse transport;
        try
        {
            transport = await _transport.GetAsync(uri, sourceKind, authorizedDirectUrlDigests, options, deadline.Token);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new WebFetchException(WebFetchFailureKind.Timeout, "The web fetch exceeded its deadline.", exception);
        }

        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            var noContent = validatedRequest.Method == "HEAD"
                || transport.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.ResetContent;
            var body = noContent ? [] : transport.Body;
            ValidateContentSignature(body, noContent ? "utf-8" : transport.CharacterSet);
            var encoding = ResolveEncoding(noContent ? "utf-8" : transport.CharacterSet);
            string source;
            try
            {
                source = encoding.GetString(body);
            }
            catch (DecoderFallbackException exception)
            {
                throw new WebFetchException(WebFetchFailureKind.UnsupportedContent, "The textual response contained invalid encoded bytes.", exception);
            }

            // Validate decoded content against its declared media type before bounded readable-text extraction.
            deadline.Token.ThrowIfCancellationRequested();
            var text = string.Empty;
            string? title = null;
            var truncated = false;
            if (!noContent)
            {
                ValidateDecodedContent(source, transport.MediaType);
                (text, title, truncated) = WebReadableTextExtractor.Extract(
                    source,
                    transport.MediaType,
                    options,
                    deadline.Token);
            }

            deadline.Token.ThrowIfCancellationRequested();
            return new WebFetchResponse
            {
                Method = validatedRequest.Method,
                StatusCode = (int)transport.StatusCode,
                ActivityUrl = transport.FinalUri.AbsoluteUri,
                Provenance = new WebFetchProvenance
                {
                    SourceKind = sourceKind,
                    RequestedUrl = WebFetchUrlPolicy.Sanitize(transport.RequestedUri),
                    FinalUrl = WebFetchUrlPolicy.Sanitize(transport.FinalUri),
                    RequestedUrlDigest = WebFetchUrlPolicy.Digest(transport.RequestedUri),
                    FinalUrlDigest = WebFetchUrlPolicy.Digest(transport.FinalUri),
                    RetrievedAt = DateTimeOffset.UtcNow,
                    Redirects = [.. transport.Redirects.Select(hop => new WebFetchRedirect(
                        WebFetchUrlPolicy.Sanitize(hop.From),
                        WebFetchUrlPolicy.Sanitize(hop.To),
                        WebFetchUrlPolicy.SameOrigin(hop.From, hop.To)))],
                },
                MediaType = transport.MediaType,
                CharacterEncoding = encoding.WebName,
                Title = title is { Length: > 300 } ? title[..300] : title,
                Text = text,
                SourceDigest = Digest(body),
                TextDigest = Digest(Encoding.UTF8.GetBytes(text)),
                CompressedBytes = transport.CompressedBytes,
                DecodedBytes = body.LongLength,
                ExtractedCharacters = text.Length,
                TrustBoundary = _prompts.Get(PromptFileNames.ToolWebFetchTrustBoundary),
                Truncation = truncated
                    ? new WebFetchTruncation(WebFetchTruncationStage.ExtractedText, "configured readable-text limit")
                    : new WebFetchTruncation(WebFetchTruncationStage.None, null),
            };
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new WebFetchException(WebFetchFailureKind.Timeout, "The web fetch exceeded its deadline.", exception);
        }
    }

    private static string Digest(byte[] value)
    {
        return Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();
    }

    private static void ValidateContentSignature(byte[] body, string? charset)
    {
        var normalizedCharset = charset?.Trim(' ', '"').ToLowerInvariant() ?? "utf-8";
        var isUtf16 = normalizedCharset is "utf-16" or "utf-16le" or "utf-16be";
        ReadOnlySpan<byte> bytes = body;
        if (!isUtf16)
        {
            if (bytes.StartsWith((ReadOnlySpan<byte>)[0xef, 0xbb, 0xbf]))
            {
                bytes = bytes[3..];
            }

            while (!bytes.IsEmpty && bytes[0] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                bytes = bytes[1..];
            }
        }

        var hasBinarySignature = bytes.StartsWith("%PDF-"u8)
            || bytes.StartsWith("PK\u0003\u0004"u8)
            || bytes.StartsWith("PK\u0005\u0006"u8)
            || bytes.StartsWith("PK\u0007\u0008"u8)
            || bytes.StartsWith("GIF87a"u8)
            || bytes.StartsWith("GIF89a"u8)
            || bytes.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a])
            || bytes.StartsWith((ReadOnlySpan<byte>)[0xff, 0xd8, 0xff])
            || bytes.StartsWith((ReadOnlySpan<byte>)[0x7f, 0x45, 0x4c, 0x46])
            || bytes.StartsWith((ReadOnlySpan<byte>)[0x4d, 0x5a])
            || bytes.StartsWith((ReadOnlySpan<byte>)[0x1f, 0x8b])
            || bytes.StartsWith("BZh"u8)
            || bytes.StartsWith((ReadOnlySpan<byte>)[0xfd, 0x37, 0x7a, 0x58, 0x5a, 0x00])
            || bytes.StartsWith((ReadOnlySpan<byte>)[0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c])
            || bytes.StartsWith("Rar!"u8)
            || bytes.StartsWith("SQLite format 3\0"u8);
        if (hasBinarySignature)
        {
            throw new WebFetchException(WebFetchFailureKind.UnsupportedContent, "The response body conflicts with its declared textual media type.");
        }

        if (!isUtf16 && body.AsSpan().Contains((byte)0))
        {
            throw new WebFetchException(WebFetchFailureKind.UnsupportedContent, "The response body contains binary content.");
        }
    }

    private static void ValidateDecodedContent(string source, string mediaType)
    {
        if (source.Any(character => char.IsControl(character)
                && character is not '\t' and not '\r' and not '\n'))
        {
            throw new WebFetchException(WebFetchFailureKind.UnsupportedContent, "The response body contains binary-like control data.");
        }

        var content = source.TrimStart('\ufeff', ' ', '\t', '\r', '\n');
        if (mediaType == "application/json" || mediaType.EndsWith("+json", StringComparison.Ordinal))
        {
            const string jsonInitialCharacters = "{[\"-0123456789tfn";
            if (content.Length == 0 || !jsonInitialCharacters.Contains(content[0], StringComparison.Ordinal))
            {
                throw new WebFetchException(WebFetchFailureKind.UnsupportedContent, "The response body conflicts with its declared JSON media type.");
            }
        }
        else if (mediaType is "text/html" or "application/xhtml+xml"
            && content.Length > 0
            && content[0] != '<')
        {
            throw new WebFetchException(WebFetchFailureKind.UnsupportedContent, "The response body conflicts with its declared HTML media type.");
        }
    }

    private static Encoding ResolveEncoding(string? charset)
    {
        var normalized = charset?.Trim(' ', '\"').ToLowerInvariant() ?? "utf-8";
        return normalized switch
        {
            "utf-8" or "utf8" => new UTF8Encoding(false, true),
            "utf-16" or "utf-16le" => new UnicodeEncoding(false, true, true),
            "utf-16be" => new UnicodeEncoding(true, true, true),
            "us-ascii" => Encoding.GetEncoding("us-ascii", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
            _ => throw new WebFetchException(WebFetchFailureKind.UnsupportedContent, "The response character encoding is unsupported."),
        };
    }
}
