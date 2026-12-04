namespace Threadsmith.Telemetry;

using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Threadsmith.Core;

/// <summary>Shared tracing source for host operations.</summary>
public static class ThreadsmithActivity
{
    /// <summary>Activity source name.</summary>
    public const string SourceName = "Threadsmith.NET";

    /// <summary>Activity source.</summary>
    public static ActivitySource Source { get; } = new(SourceName);
}

/// <summary>Redacts common credentials from text.</summary>
public static partial class SecretRedactor
{
    private static readonly string[] SourceCredentialArgumentNames =
    [
        "apiKey",
        "api_key",
        "api-key",
        "authorization",
        "token",
        "accessToken",
        "access_token",
        "access-token",
        "refreshToken",
        "refresh_token",
        "refresh-token",
        "clientSecret",
        "client_secret",
        "client-secret",
        "password",
        "passwd",
        "pwd",
    ];

    /// <summary>Redacts complete token, authorization, and API-key values.</summary>
    public static string Redact(string value)
    {
        // Remove private-key blocks and qualified credential assignments first.
        ArgumentNullException.ThrowIfNull(value);
        var withoutPrivateKeys = PrivateKeyBlockPattern().Replace(value, match => RedactLines(match.ValueSpan, "[REDACTED PRIVATE KEY]"));
        var redacted = QualifiedEnvironmentCredentialPattern().Replace(withoutPrivateKeys, match => match.Groups[1].Value + RedactLines(match.ValueSpan[match.Groups[1].Length..], "[REDACTED]"));
        var credentialInput = QualifiedQuotedCredentialPattern().Replace(redacted, match => match.Groups[1].Value + RedactLines(match.ValueSpan[match.Groups[1].Length..], "[REDACTED]"));

        // Preserve source argument references while redacting actual credential values.
        var preserveSourceArguments = ContainsSourceCredentialArgumentCandidate(credentialInput);
        redacted = preserveSourceArguments
            || credentialInput.Contains("```cs", StringComparison.OrdinalIgnoreCase)
            || ContainsMultilineCredential(credentialInput)
            ? RedactSourceCredentialMatches(credentialInput, preserveSourceArguments)
            : CredentialPattern().Replace(credentialInput, "${lead}${prefix}[REDACTED]");

        // Finish with connection-string, URI, and standalone credential patterns.
        redacted = ConnectionStringPasswordPattern().Replace(redacted, match => match.Groups[1].Value + RedactLines(match.ValueSpan[match.Groups[1].Length..], "[REDACTED]"));
        redacted = UriUserInfoPattern().Replace(redacted, "$1[REDACTED]@");
        return StandaloneCredentialPattern().Replace(redacted, "[REDACTED]");
    }

    [GeneratedRegex(
        "(?i)(?<lead>[(,]\\s*)?(?<prefix>(?<![A-Za-z0-9_])[\\\"']?(?<key>api[_-]?key|authorization|token|access[_-]?token|refresh[_-]?token|client[_-]?secret|password|passwd|pwd)[\\\"']?\\s*(?::|=(?!>))\\s*)(?<value>\\[REDACTED(?: PRIVATE KEY)?\\]|\\\"[^\\\"]*(?:\\\"|$)|'[^']*(?:'|$)|(?:(?:Bearer|Basic)\\s+)?[^\\s,;})\\]&]+)",
        RegexOptions.CultureInvariant)]
    private static partial Regex CredentialPattern();

    [GeneratedRegex(
        "(?i)((?<![A-Za-z0-9])(?:[A-Za-z0-9]+[_-]+)+(?:api[_-]?key|authorization|token|access[_-]?token|refresh[_-]?token|client[_-]?secret|password|passwd|pwd)\\s*=(?!>)\\s*)(?:\\[REDACTED(?: PRIVATE KEY)?\\]|\\\"[^\\\"]*(?:\\\"|$)|'[^']*(?:'|$)|(?:(?:Bearer|Basic)\\s+)?[^\\s,;})\\]&]+)",
        RegexOptions.CultureInvariant)]
    private static partial Regex QualifiedEnvironmentCredentialPattern();

    [GeneratedRegex(
        "(?i)((?<![A-Za-z0-9_])[\\\"'](?:[A-Za-z0-9]+[_-]+)+(?:api[_-]?key|authorization|token|access[_-]?token|refresh[_-]?token|client[_-]?secret|password|passwd|pwd)[\\\"']\\s*:\\s*)(?:\\[REDACTED(?: PRIVATE KEY)?\\]|\\\"[^\\\"]*(?:\\\"|$)|'[^']*(?:'|$)|(?:(?:Bearer|Basic)\\s+)?[^\\s,;})\\]&]+)",
        RegexOptions.CultureInvariant)]
    private static partial Regex QualifiedQuotedCredentialPattern();

    [GeneratedRegex("-----BEGIN [A-Z ]*PRIVATE KEY-----.*?(?:-----END [A-Z ]*PRIVATE KEY-----|$)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex PrivateKeyBlockPattern();

    private static bool ContainsMultilineCredential(string value)
    {
        // Avoid pattern scanning when the input cannot contain a multiline credential.
        if (value.AsSpan().IndexOfAny('\r', '\n') < 0)
        {
            return false;
        }

        // Detect line breaks inside matched credential values rather than elsewhere in the input.
        foreach (var match in CredentialPattern().EnumerateMatches(value))
        {
            if (value.AsSpan(match.Index, match.Length).IndexOfAny('\r', '\n') >= 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsSourceCredentialArgumentCandidate(string value)
    {
        foreach (var name in SourceCredentialArgumentNames)
        {
            if (ContainsSourceCredentialArgumentCandidate(value, name))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsSourceCredentialArgumentCandidate(string value, string key)
    {
        // Scan each occurrence of the credential key for source named-argument syntax.
        var startIndex = 0;
        while (startIndex < value.Length)
        {
            // Locate the next key and reject matches embedded in identifiers.
            var index = value.IndexOf(key, startIndex, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                return false;
            }

            startIndex = index + key.Length;
            if (index > 0 && IsIdentifierCharacter(value[index - 1]))
            {
                continue;
            }

            // Require an argument prefix and a colon after any intervening whitespace.
            if (!HasSourceNamedArgumentPrefix(value, index))
            {
                continue;
            }

            var cursor = startIndex;
            while (cursor < value.Length && char.IsWhiteSpace(value[cursor]))
            {
                cursor++;
            }

            if (cursor >= value.Length || value[cursor] != ':')
            {
                continue;
            }

            // Locate the argument value, allowing whitespace and an escaped identifier prefix.
            cursor++;
            while (cursor < value.Length && char.IsWhiteSpace(value[cursor]))
            {
                cursor++;
            }

            if (cursor < value.Length && value[cursor] == '@')
            {
                cursor++;
            }

            // Accept only an identifier followed by a supported argument terminator.
            var identifierLength = ReadIdentifierLength(value.AsSpan(cursor));
            if (identifierLength == 0)
            {
                continue;
            }

            var endIndex = cursor + identifierLength;
            if (endIndex >= value.Length || value[endIndex] is ',' or ')' or ']' or ';' or '\r' or '\n')
            {
                return true;
            }
        }

        return false;
    }

    private static string RedactLines(ReadOnlySpan<char> value, string replacement)
    {
        // Count the line-break characters that must survive redaction.
        var lineBreaks = 0;
        foreach (var character in value)
        {
            if (character is '\r' or '\n')
            {
                lineBreaks++;
            }
        }

        // Use the replacement directly when there is no line structure to preserve.
        if (lineBreaks == 0)
        {
            return replacement;
        }

        // Append the original line-break sequence after the replacement text.
        var characters = new char[replacement.Length + lineBreaks];
        replacement.AsSpan().CopyTo(characters);
        var offset = replacement.Length;
        foreach (var character in value)
        {
            if (character is '\r' or '\n')
            {
                characters[offset++] = character;
            }
        }

        return new string(characters);
    }

    private static string RedactSourceCredentialMatches(string input, bool preserveSourceArguments)
    {
        return CredentialPattern().Replace(input, match => RedactCredentialMatch(match, input, preserveSourceArguments));
    }

    private static string RedactCredentialMatch(Match match, string input, bool preserveSourceArguments)
    {
        return (preserveSourceArguments && IsIdentifierEcho(match)) || IsSourceFenceHeader(match, input)
            ? match.Value
            : match.Groups["lead"].Value + match.Groups["prefix"].Value + RedactLines(match.Groups["value"].ValueSpan, "[REDACTED]");
    }

    private static bool IsSourceFenceHeader(Match match, string input)
    {
        // Recognize only the supported C# fence language labels.
        var value = match.Groups["value"].ValueSpan;
        if (!value.Equals("```csharp", StringComparison.OrdinalIgnoreCase)
            && !value.Equals("```cs", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Require a bare key and colon spanning a line break before the fence.
        var prefix = match.Groups["prefix"];
        if (prefix.Index != match.Groups["key"].Index
            || !prefix.ValueSpan.Contains(':')
            || prefix.ValueSpan.IndexOfAny('\r', '\n') < 0)
        {
            return false;
        }

        // Ensure the fence header is followed only by horizontal whitespace or a line break.
        foreach (var character in input.AsSpan(match.Index + match.Length))
        {
            if (character is '\r' or '\n')
            {
                return true;
            }

            if (character is not (' ' or '\t'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsIdentifierEcho(Match match)
    {
        // Limit identifier preservation to source named arguments with unquoted values.
        if (!IsSourceNamedArgumentMatch(match))
        {
            return false;
        }

        var value = match.Groups["value"].Value;
        if (IsQuotedCredentialLiteral(value))
        {
            return false;
        }

        // Remove any escaped-identifier prefix before checking the identifier characters.
        var identifier = TrimCredentialLiteral(value);
        if (!identifier.IsEmpty && identifier[0] == '@')
        {
            identifier = identifier[1..];
        }

        return IsIdentifierLike(identifier);
    }

    private static bool HasSourceNamedArgumentPrefix(string value, int keyIndex)
    {
        var cursor = keyIndex - 1;
        while (cursor >= 0 && char.IsWhiteSpace(value[cursor]))
        {
            cursor--;
        }

        return cursor >= 0 && value[cursor] is '(' or ',';
    }

    private static bool IsSourceNamedArgumentMatch(Match match)
    {
        return !string.IsNullOrEmpty(match.Groups["lead"].Value)
            && match.Groups["prefix"].Value.Contains(':', StringComparison.Ordinal);
    }

    private static bool IsQuotedCredentialLiteral(string value)
    {
        var trimmed = value.AsSpan().Trim();
        return trimmed.Length >= 2
            && ((trimmed[0] == '"' && trimmed[^1] == '"') || (trimmed[0] == '\'' && trimmed[^1] == '\''));
    }

    private static ReadOnlySpan<char> TrimCredentialLiteral(string value)
    {
        var trimmed = value.AsSpan().Trim();
        return trimmed.Length >= 2
            && ((trimmed[0] == '"' && trimmed[^1] == '"') || (trimmed[0] == '\'' && trimmed[^1] == '\''))
                ? trimmed[1..^1]
                : trimmed;
    }

    private static bool IsIdentifierLike(ReadOnlySpan<char> value)
    {
        // Require a valid first character before scanning the rest of the identifier.
        if (value.Length == 0 || (!char.IsLetter(value[0]) && value[0] != '_'))
        {
            return false;
        }

        // Reject the candidate as soon as any character is not identifier-compatible.
        foreach (var character in value)
        {
            if (!IsIdentifierCharacter(character))
            {
                return false;
            }
        }

        return true;
    }

    private static int ReadIdentifierLength(ReadOnlySpan<char> value)
    {
        // A missing or invalid leading character means there is no identifier to read.
        if (value.Length == 0 || (!char.IsLetter(value[0]) && value[0] != '_'))
        {
            return 0;
        }

        // Consume the remaining identifier characters and return the matched length.
        var index = 1;
        while (index < value.Length && IsIdentifierCharacter(value[index]))
        {
            index++;
        }

        return index;
    }

    private static bool IsIdentifierCharacter(char character)
    {
        return char.IsLetterOrDigit(character) || character == '_';
    }

    [GeneratedRegex(
        "(?i)((?:^|;)\\s*(?:Password|Pwd)\\s*=(?!>)\\s*)[^;]*",
        RegexOptions.CultureInvariant)]
    private static partial Regex ConnectionStringPasswordPattern();

    [GeneratedRegex("(://)[^/@\\s]+@", RegexOptions.CultureInvariant)]
    private static partial Regex UriUserInfoPattern();

    [GeneratedRegex(
        "(?<![A-Za-z0-9])(?:-----BEGIN(?: [A-Z]+)* PRIVATE KEY-----|sk-[A-Za-z0-9_-]{12,}|gh[pousr]_[A-Za-z0-9]{12,}|AIza[A-Za-z0-9_-]{20,}|eyJ[A-Za-z0-9_-]{8,}\\.eyJ[A-Za-z0-9_-]{8,}\\.[A-Za-z0-9_-]{8,})",
        RegexOptions.CultureInvariant)]
    private static partial Regex StandaloneCredentialPattern();
}

/// <summary>Sanitizes untrusted output before persistence, logging, or rendering.</summary>
public sealed partial class SecretOutputSanitizer : IStreamingOutputSanitizer
{
    /// <inheritdoc />
    public string Sanitize(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var redacted = SecretRedactor.Redact(value);
        return UnsafeControlPattern().Replace(redacted, string.Empty);
    }

    /// <inheritdoc />
    public bool CanFlushStandalone(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return !value.Contains(':') && !value.Contains('=')
            && !SensitiveFragmentPattern().IsMatch(value);
    }

    [GeneratedRegex("api|authorization|token|secret|password|passwd|pwd|private key", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex SensitiveFragmentPattern();

    [GeneratedRegex("[\\x00-\\x08\\x0B\\x0C\\x0E-\\x1F\\x7F]", RegexOptions.CultureInvariant)]
    private static partial Regex UnsafeControlPattern();
}

/// <summary>Records structured logs and traces for every domain event.</summary>
public sealed class DomainEventTelemetry
{
    private readonly ILogger<DomainEventTelemetry> _logger;

    /// <summary>Initializes a new instance of the <see cref="DomainEventTelemetry"/> class.</summary>
    public DomainEventTelemetry(ILogger<DomainEventTelemetry> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <summary>Observes a domain event without logging its potentially sensitive payload.</summary>
    public Task ObserveAsync(IDomainEvent domainEvent, CancellationToken cancellationToken = default)
    {
        // Validate the event and honor cancellation before emitting telemetry.
        ArgumentNullException.ThrowIfNull(domainEvent);
        cancellationToken.ThrowIfCancellationRequested();

        // Trace only the discriminator, schema version, and session identity.
        var eventName = DomainEventJson.GetDiscriminator(domainEvent);
        using var activity = ThreadsmithActivity.Source.StartActivity("domain-event");
        activity?.SetTag("threadsmith.event.name", eventName);
        activity?.SetTag("threadsmith.event.schema_version", domainEvent.SchemaVersion);
        activity?.SetTag("threadsmith.session.id", domainEvent.SessionId.Value.ToString("D"));

        // Emit the same metadata without retaining the event payload.
        _logger.LogInformation(
            "Observed domain event {EventName} schema {SchemaVersion} for session {SessionId}",
            eventName,
            domainEvent.SchemaVersion,
            domainEvent.SessionId.Value);
        return Task.CompletedTask;
    }
}
