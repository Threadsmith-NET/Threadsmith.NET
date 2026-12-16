namespace Threadsmith.NativeTools.Tests.Neo4j;

using System.Text.Json.Nodes;
using Threadsmith.Extensions.Neo4j;
using Xunit;

public sealed class Neo4jSchemaTests
{
    [Fact]
    public async Task Properties_PreserveApocMetadataForNodesAndRelationshipsAsync()
    {
        // Arrange realistic APOC maps, not just type-name strings.
        var node = JsonNode.Parse("""{"label":"Person","propertyName":"names","dataType":{"type":"LIST","array":true,"indexed":false,"existence":false,"count":3}}""")!.AsObject();
        var relationship = JsonNode.Parse("""{"label":"WORKS_AT","propertyName":"since","dataType":{"type":"DATE","array":false,"indexed":false}}""")!.AsObject();
        var nodeRow = (JsonObject)node.DeepClone();
        nodeRow["schemaSection"] = "nodes";
        var relationshipRow = (JsonObject)relationship.DeepClone();
        relationshipRow["schemaSection"] = "relationships";
        var session = new FakeGraphSession(Rows(nodeRow, relationshipRow));
        var capability = new Neo4jSchemaCapability(TestGraph.Settings(), new FakeGraphSessionFactory(session));

        // Act through the normal argument, secret, execution, and result pipeline.
        var result = await capability.ExecuteAsync(
            """{"sections":["nodes","relationships"]}""",
            TestGraph.Context(new TestSecrets(TestGraph.Password)),
            TestContext.Current.CancellationToken);
        var sections = JsonNode.Parse(result.ResultJson!)!["sections"]!;

        // Assert nested metadata survives the public JSON projection unchanged.
        Assert.True(result.Succeeded);
        Assert.True(JsonNode.DeepEquals(node, sections["nodes"]!["entries"]![0]));
        Assert.True(JsonNode.DeepEquals(relationship, sections["relationships"]!["entries"]![0]));
        var statement = Assert.Single(session.Statements);
        Assert.Contains("CALL apoc.meta.schema()", statement.Cypher, StringComparison.Ordinal);
        Assert.Contains("labelInfo.properties[propertyName] AS dataType", statement.Cypher, StringComparison.Ordinal);
        Assert.Contains("CASE schemaSection WHEN 'nodes' THEN 'node' ELSE 'relationship' END", statement.Cypher, StringComparison.Ordinal);
        Assert.Equal(["nodes", "relationships"], Assert.IsType<string[]>(statement.Parameters["propertySections"]));
        Assert.Equal(2002, statement.MaximumRows);
        Assert.All(session.ReadOnlyRequests, Assert.True);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Properties_DistinguishPerSectionOverflowFromSharedStreamLossAsync(bool sharedStreamTruncated)
    {
        // Arrange either a node-only sentinel overflow or a stream cut off before relationship rows.
        var node = new JsonObject { ["schemaSection"] = "nodes", ["label"] = "Person", ["propertyName"] = "name" };
        var execution = sharedStreamTruncated
            ? Rows(node) with { Truncated = true }
            : Rows(
                node,
                new JsonObject { ["schemaSection"] = "nodes", ["propertyName"] = "age" },
                new JsonObject { ["schemaSection"] = "relationships", ["propertyName"] = "since" });
        var session = new FakeGraphSession(execution);
        var capability = new Neo4jSchemaCapability(TestGraph.Settings(), new FakeGraphSessionFactory(session));

        // Act with separate per-section row bounds inside one APOC discovery.
        var result = await capability.ExecuteAsync(
            """{"sections":["nodes","relationships"],"sampleLimit":1}""",
            TestGraph.Context(new TestSecrets(TestGraph.Password)),
            TestContext.Current.CancellationToken);
        var sections = JsonNode.Parse(result.ResultJson!)!["sections"]!;

        // Assert no empty section is falsely complete after a shared-stream cutoff.
        Assert.True(result.IsTruncated);
        Assert.Equal("truncated", (string?)sections["nodes"]!["status"]);
        Assert.Equal(1, (int?)sections["nodes"]!["returned"]);
        Assert.Equal(sharedStreamTruncated ? "truncated" : "complete", (string?)sections["relationships"]!["status"]);
        Assert.Equal(sharedStreamTruncated ? 0 : 1, (int?)sections["relationships"]!["returned"]);
        var statement = Assert.Single(session.Statements);
        Assert.Equal(4, statement.MaximumRows);
        Assert.Equal(2L, statement.Parameters["limit"]);
        Assert.Contains("AS dataType LIMIT $limit", statement.Cypher, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FullTextIndexes_PreserveDetailsAndReportSentinelTruncationAsync()
    {
        // Arrange more full-text indexes than fit, independently of ordinary indexes.
        var index = JsonNode.Parse("""{"name":"content_search","type":"FULLTEXT","entityType":"NODE","labelsOrTypes":["Page","Chunk"],"properties":["title","text"],"state":"ONLINE","populationPercent":100.0,"indexProvider":"fulltext-1.0","options":{"indexConfig":{"fulltext.analyzer":"english","fulltext.eventually_consistent":true},"indexProvider":"fulltext-1.0"},"createStatement":"CREATE FULLTEXT INDEX content_search FOR (n:Page|Chunk) ON EACH [n.title, n.text]"}""")!.AsObject();
        var session = new FakeGraphSession(Rows(index, new JsonObject { ["name"] = "second_search" }));
        var capability = new Neo4jSchemaCapability(TestGraph.Settings(), new FakeGraphSessionFactory(session));

        // Act with a lower output limit without losing metadata fields in the retained row.
        var result = await capability.ExecuteAsync(
            """{"sections":["fullTextIndexes"],"sampleLimit":1}""",
            TestGraph.Context(new TestSecrets(TestGraph.Password)),
            TestContext.Current.CancellationToken);
        var section = JsonNode.Parse(result.ResultJson!)!["sections"]!["fullTextIndexes"]!;

        // Assert full-text discovery cannot be crowded out by other index types.
        Assert.True(result.Succeeded);
        Assert.True(result.IsTruncated);
        Assert.Equal("declared", (string?)section["kind"]);
        Assert.Equal("truncated", (string?)section["status"]);
        Assert.Equal(1, (int?)section["returned"]);
        Assert.True(JsonNode.DeepEquals(index, section["entries"]![0]));
        var statement = Assert.Single(session.Statements);
        Assert.Equal("SHOW FULLTEXT INDEXES YIELD * RETURN * ORDER BY name LIMIT $limit", statement.Cypher);
        Assert.Equal(2L, statement.Parameters["limit"]);
        Assert.Equal(2, statement.MaximumRows);
    }

    [Fact]
    public async Task Default_WhenApocIsMissing_StillReportsEndpointsAndIndexesAsync()
    {
        // Arrange a missing procedure without hiding successful independent sections.
        var session = new FakeGraphSession(
            GraphExecutionResult.Failed(GraphOutcome.NotStarted, GraphPhase.Execution, new GraphFailure(GraphFailureKind.InvalidStatement, "Neo.ClientError.Procedure.ProcedureNotFound")),
            Rows(new JsonObject { ["from"] = "Page", ["relationship"] = "HAS_CHUNK", ["to"] = "Chunk" }),
            Rows(new JsonObject { ["name"] = "search" }),
            Rows());
        var capability = new Neo4jSchemaCapability(TestGraph.Settings(), new FakeGraphSessionFactory(session));

        // Act with default schema discovery.
        var result = await capability.ExecuteAsync(
            "{}",
            TestGraph.Context(new TestSecrets(TestGraph.Password)),
            TestContext.Current.CancellationToken);
        var sections = JsonNode.Parse(result.ResultJson!)!["sections"]!;

        // Assert missing APOC is explicit, not an empty or complete property schema.
        Assert.Equal("unavailable", (string?)sections["nodes"]!["status"]);
        Assert.Equal("unavailable", (string?)sections["relationships"]!["status"]);
        Assert.Contains("ProcedureNotFound", (string?)sections["nodes"]!["detail"], StringComparison.Ordinal);
        Assert.Equal("complete", (string?)sections["relationshipEndpoints"]!["status"]);
        Assert.Equal("complete", (string?)sections["fullTextIndexes"]!["status"]);
        Assert.Equal("complete", (string?)sections["indexes"]!["status"]);
        Assert.Equal(4, session.Statements.Count);
    }

    [Fact]
    public async Task NodeSamples_RemainAnExplicitBoundedAlternativeAsync()
    {
        var session = new FakeGraphSession(Rows());
        var capability = new Neo4jSchemaCapability(TestGraph.Settings(), new FakeGraphSessionFactory(session));

        await capability.ExecuteAsync(
            """{"sections":["nodeSamples"]}""",
            TestGraph.Context(new TestSecrets(TestGraph.Password)),
            TestContext.Current.CancellationToken);

        var statement = Assert.Single(session.Statements);
        var sample = statement.Cypher.IndexOf("WITH entity LIMIT $entityBudget", StringComparison.Ordinal);
        var expand = statement.Cypher.IndexOf("UNWIND names AS name", StringComparison.Ordinal);
        Assert.True(sample >= 0 && sample < expand);
        Assert.DoesNotContain("MATCH", statement.Cypher[expand..], StringComparison.Ordinal);
        Assert.Contains("valueType(e[k])", statement.Cypher, StringComparison.Ordinal);
        Assert.Equal(256, statement.Parameters["entityBudget"]);
        Assert.Equal(8, statement.Parameters["perName"]);
    }

    private static GraphExecutionResult Rows(params JsonObject[] records) => new()
    {
        Outcome = GraphOutcome.Committed,
        Phase = GraphPhase.Completed,
        Records = records,
    };
}
