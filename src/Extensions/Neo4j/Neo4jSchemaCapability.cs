namespace Threadsmith.Extensions.Neo4j;

using System.Globalization;
using System.Text.Json.Nodes;
using Threadsmith.Extensions.Abstractions;

/// <summary>Returns bounded, structured schema information with explicit completeness limits.</summary>
/// <remarks>
/// Declared sections come from built-in server metadata commands. Observed sections come from
/// built-in sampling procedures and are never presented as database rules. No plugin is required and
/// a denied metadata command never falls back to an unrestricted graph scan.
/// </remarks>
internal sealed class Neo4jSchemaCapability : IToolCapability
{
    private const string _inputSchemaJson =
        """
        {"type":"object","additionalProperties":false,"properties":{"sections":{"type":"array","items":{"enum":["constraints","indexes","fullTextIndexes","nodes","relationships","relationshipEndpoints","nodeSamples"]},"description":"Defaults to nodes, relationships, relationshipEndpoints, fullTextIndexes and indexes. nodes and relationships use apoc.meta.schema and preserve property metadata maps. relationshipEndpoints returns distinct directed label triples. Discovery can scan graph data; limits bound output, not server work. nodeSamples is an optional bounded sample."},"forceRefresh":{"type":"boolean","default":false,"description":"Refresh cached schema information — by user request only."},"sampleLimit":{"type":"integer","minimum":1,"description":"Lowers the configured output-row upper bound, not the discovery cost. It cannot raise it."}}}
        """;

    private const string _outputSchemaJson =
        """
        {"type":"object","properties":{"schemaVersion":{"type":"integer"},"destination":{"type":"string"},"database":{"type":"string"},"sampleLimit":{"type":"integer"},"note":{"type":"string"},"sections":{"type":"object","additionalProperties":{"type":"object","properties":{"kind":{"enum":["declared","observed"]},"status":{"enum":["complete","truncated","permissionDenied","unsupported","unavailable"]},"sourceMethod":{"type":"string"},"limit":{"type":"integer"},"returned":{"type":"integer"},"entries":{"type":"array"},"detail":{"type":["string","null"]}}}}},"required":["schemaVersion","sections"]}
        """;

    // Limit both the work per token and the total number of entities inspected per sample section.
    private const int _perName = 8;
    private const int _entityBudget = 256;

    // Sample once before expanding the catalog; rare labels must not trigger a graph search.
    private const string _nodeSamples =
        """
        CALL db.labels() YIELD label AS name
        WITH name LIMIT $limit
        WITH collect(name) AS names
        WITH names, COLLECT {
            MATCH (entity) WITH entity LIMIT $entityBudget
            RETURN {entity: entity, tokens: labels(entity)} AS entry
        } AS sample
        UNWIND names AS name
        WITH name, [s IN sample WHERE name IN s.tokens | s.entity][..$perName] AS entities
        RETURN name AS label, size(entities) > 0 AS inspected, size(entities) AS sampled,
            COLLECT {
                UNWIND entities AS e UNWIND keys(e) AS k
                WITH k, collect(DISTINCT valueType(e[k])) AS types
                RETURN {name: k, types: types} AS property
            } AS properties
        """;

    private readonly SemaphoreSlim _cacheGate = new(1, 1);
    private readonly Dictionary<string, GraphSchemaSection> _cache = new(StringComparer.Ordinal);
    private readonly Neo4jSettings _settings;
    private readonly IGraphSessionFactory _sessions;

    /// <summary>Initializes a new instance of the <see cref="Neo4jSchemaCapability"/> class.</summary>
    /// <param name="settings">The generation-owned settings.</param>
    /// <param name="sessions">The invocation-scoped session factory.</param>
    internal Neo4jSchemaCapability(Neo4jSettings settings, IGraphSessionFactory sessions)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(sessions);
        _settings = settings;
        _sessions = sessions;

        // Declare the schema capability's identity and host-admitted network/secret requirements.
        Descriptor = new CapabilityDescriptor
        {
            Id = "neo4j_schema",
            Kind = CapabilityKind.Tool,
            DisplayName = "Neo4j Schema",
            RequiredPermissions = ["network-access", "secret-access"],
        };

        // Advertise output-bounded read-only discovery independently of execution-tool write policy.
        Definition = new ExtensionToolDefinition
        {
            Id = "neo4j_schema",
            Version = "1.0",
            Description = string.Create(
                CultureInfo.InvariantCulture,
                $"Returns cached APOC property metadata maps, directed label triples, and full index details including full-text analyzers and options for {settings.Destination} database '{settings.Database}'. Discovery may scan graph data; output limits do not bound server work. Observations are not rules. Set forceRefresh by user request only."),
            Category = ExtensionToolCategory.ExternalService,
            InputSchema = new("Neo4jSchemaInput", 1, _inputSchemaJson),
            OutputSchema = new("Neo4jSchemaOutput", 1, _outputSchemaJson),
            RequiredTrust = ExtensionTrustRequirement.FullyTrustedAutomation,
            RequiredApproval = ExtensionApprovalRequirement.None,
            SideEffect = ExtensionToolSideEffect.ReadOnly,
            Idempotency = ExtensionToolIdempotency.Idempotent,
            SupportsCancellation = true,
            Timeout = TimeSpan.FromMinutes(5),
            MaximumOutputBytes = Neo4jResults.MaximumOutputBytes(settings),
        };
    }

    /// <inheritdoc />
    public CapabilityDescriptor Descriptor { get; }

    /// <inheritdoc />
    public ExtensionToolDefinition Definition { get; }

    /// <inheritdoc />
    public IReadOnlyList<string> GetSecretReferences(string argumentsJson)
    {
        return [_settings.PasswordReference];
    }

    /// <inheritdoc />
    public string? GetExecutable(string argumentsJson)
    {
        return null;
    }

    /// <inheritdoc />
    public Task<ExtensionToolResult> ExecuteAsync(
        string argumentsJson,
        ExtensionToolInvocationContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        // Validate the requested sections, sample bound, and refresh flag before credential admission.
        IReadOnlyList<string> requested;
        int sampleLimit;
        bool forceRefresh;
        try
        {
            (requested, sampleLimit, forceRefresh) = Neo4jArguments.ReadSchemaRequest(argumentsJson, _settings);
        }
        catch (Neo4jArgumentException exception)
        {
            return Task.FromResult(
                Neo4jResults.NotStarted(_settings, GraphFailureKind.InvalidArguments, exception.Message));
        }

        // Reuse the invocation-owned secret/session path even when discovery can satisfy cache hits.
        return Neo4jExecution.RunAsync(
            _settings,
            _sessions,
            context,
            session => DiscoverAsync(session, requested, sampleLimit, forceRefresh, cancellationToken),
            (kind, reason) => Neo4jResults.NotStarted(_settings, kind, reason),
            cancellationToken);
    }

    private static (GraphSchemaKind Kind, string Query, string SourceMethod) Describe(string section)
    {
        return section switch
        {
            "constraints" => (
                GraphSchemaKind.Declared,
                "SHOW CONSTRAINTS YIELD name, type, entityType, labelsOrTypes, properties "
                    + "RETURN name, type, entityType, labelsOrTypes, properties LIMIT $limit",
                "SHOW CONSTRAINTS"),
            "indexes" => (
                GraphSchemaKind.Declared,
                "SHOW INDEXES YIELD * RETURN * ORDER BY name LIMIT $limit",
                "SHOW INDEXES"),
            "fullTextIndexes" => (
                GraphSchemaKind.Declared,
                "SHOW FULLTEXT INDEXES YIELD * RETURN * ORDER BY name LIMIT $limit",
                "SHOW FULLTEXT INDEXES"),
            "nodeSamples" => (GraphSchemaKind.Observed, _nodeSamples, "db.labels + node sample"),
            "relationshipEndpoints" => (
                GraphSchemaKind.Observed,
                """
                MATCH (a)-[r]->(b)
                UNWIND labels(a) AS fromLabel
                UNWIND labels(b) AS toLabel
                RETURN DISTINCT fromLabel AS from, type(r) AS relationship, toLabel AS to LIMIT $limit
                """,
                "MATCH directed label triples"),
            _ => throw new ArgumentOutOfRangeException(nameof(section)),
        };
    }

    private static GraphSchemaSection Build(
        string section,
        GraphSchemaKind kind,
        string sourceMethod,
        int sampleLimit,
        GraphExecutionResult execution)
    {
        // Report denied or unavailable metadata explicitly rather than presenting an empty schema.
        if (execution.Failure is { } failure)
        {
            return new GraphSchemaSection
            {
                Name = section,
                Kind = kind,
                Status = failure.Kind is GraphFailureKind.Authorization or GraphFailureKind.Authentication
                    ? GraphSchemaStatus.PermissionDenied
                    : GraphSchemaStatus.Unavailable,
                SourceMethod = sourceMethod,
                Limit = sampleLimit,
                Detail = failure.Code is null
                    ? $"The section failed with a {failure.Kind} error."
                    : $"The section failed with a {failure.Kind} error (code={failure.Code}).",
            };
        }

        // Clip the sentinel row and preserve any lower-level consumption truncation.
        var truncated = execution.Truncated || execution.Records.Count > sampleLimit;
        var entries = execution.Records;
        if (entries.Count > sampleLimit)
        {
            entries = [.. entries.Take(sampleLimit)];
        }

        // Explain completeness separately from the limitations of observed metadata.
        var detail = truncated
            ? "The section reached its limit. Entries are missing, so this is not the complete set."
            : null;
        if (kind == GraphSchemaKind.Observed)
        {
            var note = section switch
            {
                "nodeSamples" => "Properties are observations only. inspected=false means this label was listed but not sampled.",
                "relationshipEndpoints" => "Directed label triples describe existing data, not enforced rules. The row limit does not bound graph scanning or DISTINCT work.",
                _ => "dataType preserves the APOC property metadata map. APOC observations are not enforced rules. The row limit does not bound server discovery work.",
            };
            detail = detail is null ? note : detail + " " + note;
        }

        return new GraphSchemaSection
        {
            Name = section,
            Kind = kind,
            Status = truncated ? GraphSchemaStatus.Truncated : GraphSchemaStatus.Complete,
            SourceMethod = sourceMethod,
            Limit = sampleLimit,
            Entries = entries,
            Detail = detail,
        };
    }

    private async Task<IReadOnlyDictionary<string, GraphSchemaSection>> DiscoverPropertiesAsync(
        IGraphSession session,
        string[] names,
        int sampleLimit,
        CancellationToken cancellationToken)
    {
        // Run APOC once, projecting at most one sentinel beyond each requested section's row bound.
        var statement = new GraphStatement
        {
            Cypher = """
                CALL apoc.meta.schema() YIELD value AS schema
                UNWIND $propertySections AS schemaSection
                CALL (schema, schemaSection) {
                    UNWIND keys(schema) AS label
                    WITH schemaSection, label, schema[label] AS labelInfo
                    WHERE labelInfo.type = CASE schemaSection WHEN 'nodes' THEN 'node' ELSE 'relationship' END
                    UNWIND keys(labelInfo.properties) AS propertyName
                    RETURN label AS label, propertyName AS propertyName,
                        labelInfo.properties[propertyName] AS dataType LIMIT $limit
                }
                RETURN schemaSection, label, propertyName, dataType
                """,
            Parameters = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["propertySections"] = names,
                ["limit"] = (long)sampleLimit + 1,
            },
            MaximumRows = names.Length * (sampleLimit + 1),
            MaximumRecordBytes = _settings.MaximumResultBytes,
        };
        var execution = await session.RunAsync(statement, readOnly: true, cancellationToken);

        // Strip the routing column without mutating retained driver results or sharing JSON parents.
        Dictionary<string, GraphSchemaSection> sections = [];
        foreach (var name in names)
        {
            var records = execution.Records
                .Where(record => record["schemaSection"] is JsonValue value
                    && value.TryGetValue<string>(out var section) && section == name)
                .Select(record => new JsonObject
                {
                    ["label"] = record["label"]?.DeepClone(),
                    ["propertyName"] = record["propertyName"]?.DeepClone(),
                    ["dataType"] = record["dataType"]?.DeepClone(),
                })
                .ToArray();

            // A shared stream limit makes both sections uncertain, even if one has no retained rows.
            sections[name] = Build(name, GraphSchemaKind.Observed, "apoc.meta.schema", sampleLimit, execution with { Records = records });
        }

        return sections;
    }

    private async Task<ExtensionToolResult> DiscoverAsync(
        IGraphSession session,
        IReadOnlyList<string> requested,
        int sampleLimit,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        // Serialize misses so two first-time callers do not both run discovery. Hits still go
        // through the normal credential admission path, but execute no database statements.
        await _cacheGate.WaitAsync(cancellationToken);
        try
        {
            List<GraphSchemaSection> sections = [];
            IReadOnlyDictionary<string, GraphSchemaSection>? properties = null;
            foreach (var name in requested)
            {
                // Reuse only a matching-limit cached section when no explicit refresh was requested.
                cancellationToken.ThrowIfCancellationRequested();
                if (!forceRefresh && _cache.TryGetValue(name, out var cached) && cached.Limit == sampleLimit)
                {
                    sections.Add(cached);
                    continue;
                }

                // Share one APOC pass across property cache misses, preserving per-section row bounds.
                if (name is "nodes" or "relationships")
                {
                    if (properties is null)
                    {
                        var missing = requested
                            .Where(section => section is "nodes" or "relationships"
                                && (forceRefresh || !_cache.TryGetValue(section, out var entry) || entry.Limit != sampleLimit))
                            .ToArray();
                        properties = await DiscoverPropertiesAsync(session, missing, sampleLimit, cancellationToken);
                    }

                    sections.Add(properties[name]);
                    continue;
                }

                // Build the fixed metadata query with a sentinel row and bounded sampling parameters.
                var descriptor = Describe(name);
                var perName = Math.Min(_perName, sampleLimit);
                var statement = new GraphStatement
                {
                    Cypher = descriptor.Query,
                    Parameters = new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["limit"] = (long)sampleLimit + 1,
                        ["perName"] = perName,
                        ["entityBudget"] = Math.Min(_entityBudget, sampleLimit),
                    },
                    MaximumRows = sampleLimit + 1,
                    MaximumRecordBytes = _settings.MaximumResultBytes,
                };

                // Translate each bounded read into an explicit section result before continuing discovery.
                var execution = await session.RunAsync(statement, readOnly: true, cancellationToken);
                sections.Add(Build(name, descriptor.Kind, descriptor.SourceMethod, sampleLimit, execution));
            }

            // Render the complete requested report only after discovery has passed its cancellation boundary.
            cancellationToken.ThrowIfCancellationRequested();
            var result = Neo4jResults.FromSchema(_settings, sampleLimit, sections);

            // Cache usable observations, but allow later calls to retry denied or unavailable sections.
            foreach (var section in sections)
            {
                if (section.Status is GraphSchemaStatus.Complete or GraphSchemaStatus.Truncated)
                {
                    _cache[section.Name] = section;
                }
            }

            return result;
        }
        finally
        {
            _cacheGate.Release();
        }
    }
}
