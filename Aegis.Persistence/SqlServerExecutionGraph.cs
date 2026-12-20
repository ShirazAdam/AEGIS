using System.Data;
using System.Text.Json;
using Aegis.ExecutionGraph;
using Microsoft.Data.SqlClient;

namespace Aegis.Persistence;

public sealed class SqlServerExecutionGraph : IExecutionGraph
{
    private readonly string _connectionString;

    public SqlServerExecutionGraph(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("A SQL Server connection string is required.", nameof(connectionString));
        }

        _connectionString = new SqlConnectionStringBuilder(connectionString).ConnectionString;
    }

    public Task MigrateAsync(CancellationToken cancellationToken = default) =>
        new SqlServerExecutionGraphMigrator(_connectionString).MigrateAsync(cancellationToken);

    public async Task AddNodeAsync(ExecutionNode node, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(node);
        ExecutionGraphValidator.ValidateTenantId(node.TenantId);

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);

        await using (var command = new SqlCommand(
            """
            INSERT INTO dbo.ExecutionGraphNodes
                (TenantId, NodeId, NodeType, Name, CreatedAt, AttributesJson)
            VALUES
                (@TenantId, @NodeId, @NodeType, @Name, @CreatedAt, @AttributesJson);
            """,
            connection,
            transaction))
        {
            command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = node.TenantId;
            command.Parameters.Add("@NodeId", SqlDbType.UniqueIdentifier).Value = node.Id;
            command.Parameters.Add("@NodeType", SqlDbType.Int).Value = (int)node.Type;
            AddTextParameter(command, "@Name", node.Name);
            command.Parameters.Add("@CreatedAt", SqlDbType.DateTimeOffset).Value = node.CreatedAt;
            AddTextParameter(command, "@AttributesJson", JsonSerializer.Serialize(node.Attributes));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await InsertAuditAndOutboxAsync(
            connection,
            transaction,
            node.TenantId,
            "Node",
            node.Id,
            "NodeAdded",
            node,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task AddRelationshipAsync(
        ExecutionRelationship relationship,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relationship);
        ExecutionGraphValidator.ValidateTenantId(relationship.TenantId);

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);

        await AcquireTenantWriteLockAsync(connection, transaction, relationship.TenantId, cancellationToken);
        var (source, target) = await GetRelationshipEndpointsAsync(
            connection,
            transaction,
            relationship,
            cancellationToken);
        ExecutionGraphValidator.ValidateRelationship(source, target, relationship);

        if (relationship.Type == ExecutionRelationshipType.DependsOn &&
            await DependencyCycleExistsAsync(connection, transaction, relationship, cancellationToken))
        {
            throw new InvalidOperationException("A DependsOn relationship cannot create a dependency cycle.");
        }

        await using (var command = new SqlCommand(
            """
            INSERT INTO dbo.ExecutionGraphRelationships
                (TenantId, RelationshipId, SourceNodeId, TargetNodeId, RelationshipType, CreatedAt, AttributesJson)
            VALUES
                (@TenantId, @RelationshipId, @SourceNodeId, @TargetNodeId, @RelationshipType, @CreatedAt, @AttributesJson);
            """,
            connection,
            transaction))
        {
            AddRelationshipParameters(command, relationship);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        if (relationship.Type == ExecutionRelationshipType.DependsOn)
        {
            await InsertDependencyClosureAsync(connection, transaction, relationship, cancellationToken);
        }

        await InsertAuditAndOutboxAsync(
            connection,
            transaction,
            relationship.TenantId,
            "Relationship",
            relationship.Id,
            "RelationshipAdded",
            relationship,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<ExecutionNode?> GetNodeAsync(
        Guid tenantId,
        Guid nodeId,
        CancellationToken cancellationToken = default)
    {
        ExecutionGraphValidator.ValidateTenantId(tenantId);
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT TenantId, NodeId, NodeType, Name, CreatedAt, AttributesJson
            FROM dbo.ExecutionGraphNodes
            WHERE TenantId = @TenantId AND NodeId = @NodeId;
            """,
            connection);
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = tenantId;
        command.Parameters.Add("@NodeId", SqlDbType.UniqueIdentifier).Value = nodeId;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadNode(reader) : null;
    }

    public async Task<IReadOnlyList<ExecutionNode>> GetNodesAsync(
        Guid tenantId,
        ExecutionNodeType? nodeType = null,
        CancellationToken cancellationToken = default)
    {
        ExecutionGraphValidator.ValidateTenantId(tenantId);
        if (nodeType is not null && !Enum.IsDefined(nodeType.Value))
        {
            throw new ArgumentOutOfRangeException(nameof(nodeType), nodeType, "Unknown node type.");
        }

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT TenantId, NodeId, NodeType, Name, CreatedAt, AttributesJson
            FROM dbo.ExecutionGraphNodes
            WHERE TenantId = @TenantId AND (@NodeType IS NULL OR NodeType = @NodeType)
            ORDER BY NodeId;
            """,
            connection);
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = tenantId;
        command.Parameters.Add("@NodeType", SqlDbType.Int).Value =
            nodeType is null ? DBNull.Value : (int)nodeType.Value;

        var nodes = new List<ExecutionNode>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            nodes.Add(ReadNode(reader));
        }

        return Array.AsReadOnly(nodes.ToArray());
    }

    public async Task<IReadOnlyList<ExecutionRelationship>> GetRelationshipsAsync(
        Guid tenantId,
        Guid nodeId,
        ExecutionGraphDirection direction = ExecutionGraphDirection.Outgoing,
        ExecutionRelationshipType? relationshipType = null,
        CancellationToken cancellationToken = default)
    {
        ExecutionGraphValidator.ValidateTenantId(tenantId);
        if (!Enum.IsDefined(direction))
        {
            throw new ArgumentOutOfRangeException(nameof(direction), direction, "Unknown traversal direction.");
        }

        if (relationshipType is not null && !Enum.IsDefined(relationshipType.Value))
        {
            throw new ArgumentOutOfRangeException(
                nameof(relationshipType),
                relationshipType,
                "Unknown relationship type.");
        }

        var endpointPredicate = direction switch
        {
            ExecutionGraphDirection.Outgoing => "SourceNodeId = @NodeId",
            ExecutionGraphDirection.Incoming => "TargetNodeId = @NodeId",
            ExecutionGraphDirection.Both => "(SourceNodeId = @NodeId OR TargetNodeId = @NodeId)",
            _ => throw new ArgumentOutOfRangeException(nameof(direction))
        };

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await EnsureNodeExistsAsync(connection, tenantId, nodeId, cancellationToken);
        await using var command = new SqlCommand($"""
            SELECT TenantId, RelationshipId, SourceNodeId, TargetNodeId, RelationshipType, CreatedAt, AttributesJson
            FROM dbo.ExecutionGraphRelationships
            WHERE TenantId = @TenantId AND {endpointPredicate}
                AND (@RelationshipType IS NULL OR RelationshipType = @RelationshipType)
            ORDER BY RelationshipId;
            """,
            connection);
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = tenantId;
        command.Parameters.Add("@NodeId", SqlDbType.UniqueIdentifier).Value = nodeId;
        command.Parameters.Add("@RelationshipType", SqlDbType.Int).Value =
            relationshipType is null ? DBNull.Value : (int)relationshipType.Value;

        var relationships = new List<ExecutionRelationship>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            relationships.Add(ReadRelationship(reader));
        }

        return Array.AsReadOnly(relationships.ToArray());
    }

    internal static async Task AcquireTenantWriteLockAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid tenantId,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            DECLARE @LockResult int;
            EXEC @LockResult = sys.sp_getapplock
                @Resource = @Resource,
                @LockMode = 'Exclusive',
                @LockOwner = 'Transaction',
                @LockTimeout = 60000,
                @DbPrincipal = 'public';
            SELECT @LockResult;
            """,
            connection,
            transaction);
        command.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value =
            $"Aegis.ExecutionGraph.Tenant.{tenantId:N}";
        var result = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
        if (result < 0)
        {
            throw new InvalidOperationException(
                $"Could not acquire the graph write lock for tenant '{tenantId}' (SQL application lock result {result}).");
        }
    }

    private static async Task<(ExecutionNode Source, ExecutionNode Target)> GetRelationshipEndpointsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        ExecutionRelationship relationship,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT TenantId, NodeId, NodeType, Name, CreatedAt, AttributesJson
            FROM dbo.ExecutionGraphNodes WITH (UPDLOCK, HOLDLOCK)
            WHERE TenantId = @TenantId AND NodeId IN (@SourceNodeId, @TargetNodeId);
            """,
            connection,
            transaction);
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = relationship.TenantId;
        command.Parameters.Add("@SourceNodeId", SqlDbType.UniqueIdentifier).Value = relationship.SourceId;
        command.Parameters.Add("@TargetNodeId", SqlDbType.UniqueIdentifier).Value = relationship.TargetId;

        var nodes = new Dictionary<Guid, ExecutionNode>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var node = ReadNode(reader);
            nodes.Add(node.Id, node);
        }

        if (!nodes.TryGetValue(relationship.SourceId, out var source))
        {
            throw new KeyNotFoundException($"Source node '{relationship.SourceId}' does not exist in this tenant.");
        }

        if (!nodes.TryGetValue(relationship.TargetId, out var target))
        {
            throw new KeyNotFoundException($"Target node '{relationship.TargetId}' does not exist in this tenant.");
        }

        return (source, target);
    }

    private static async Task<bool> DependencyCycleExistsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        ExecutionRelationship relationship,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT CASE WHEN EXISTS
            (
                SELECT 1
                FROM dbo.ExecutionGraphDependencyClosure WITH (UPDLOCK, HOLDLOCK)
                WHERE TenantId = @TenantId
                    AND AncestorNodeId = @TargetNodeId
                    AND DescendantNodeId = @SourceNodeId
            ) THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END;
            """,
            connection,
            transaction);
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = relationship.TenantId;
        command.Parameters.Add("@SourceNodeId", SqlDbType.UniqueIdentifier).Value = relationship.SourceId;
        command.Parameters.Add("@TargetNodeId", SqlDbType.UniqueIdentifier).Value = relationship.TargetId;
        return Convert.ToBoolean(await command.ExecuteScalarAsync(cancellationToken));
    }

    internal static async Task InsertDependencyClosureAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        ExecutionRelationship relationship,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            ;WITH CandidatePairs AS
            (
                SELECT @TenantId AS TenantId, @SourceNodeId AS AncestorNodeId, @TargetNodeId AS DescendantNodeId
                UNION
                SELECT @TenantId, AncestorNodeId, @TargetNodeId
                FROM dbo.ExecutionGraphDependencyClosure
                WHERE TenantId = @TenantId AND DescendantNodeId = @SourceNodeId
                UNION
                SELECT @TenantId, @SourceNodeId, DescendantNodeId
                FROM dbo.ExecutionGraphDependencyClosure
                WHERE TenantId = @TenantId AND AncestorNodeId = @TargetNodeId
                UNION
                SELECT parents.TenantId, parents.AncestorNodeId, children.DescendantNodeId
                FROM dbo.ExecutionGraphDependencyClosure AS parents
                INNER JOIN dbo.ExecutionGraphDependencyClosure AS children
                    ON children.TenantId = parents.TenantId
                    AND parents.DescendantNodeId = @SourceNodeId
                    AND children.AncestorNodeId = @TargetNodeId
                WHERE parents.TenantId = @TenantId
            )
            INSERT INTO dbo.ExecutionGraphDependencyClosure (TenantId, AncestorNodeId, DescendantNodeId)
            SELECT candidates.TenantId, candidates.AncestorNodeId, candidates.DescendantNodeId
            FROM CandidatePairs AS candidates
            WHERE NOT EXISTS
            (
                SELECT 1
                FROM dbo.ExecutionGraphDependencyClosure AS existing
                WHERE existing.TenantId = candidates.TenantId
                    AND existing.AncestorNodeId = candidates.AncestorNodeId
                    AND existing.DescendantNodeId = candidates.DescendantNodeId
            );
            """,
            connection,
            transaction);
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = relationship.TenantId;
        command.Parameters.Add("@SourceNodeId", SqlDbType.UniqueIdentifier).Value = relationship.SourceId;
        command.Parameters.Add("@TargetNodeId", SqlDbType.UniqueIdentifier).Value = relationship.TargetId;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task EnsureNodeExistsAsync(
        SqlConnection connection,
        Guid tenantId,
        Guid nodeId,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT CASE WHEN EXISTS
                (SELECT 1 FROM dbo.ExecutionGraphNodes WHERE TenantId = @TenantId AND NodeId = @NodeId)
                THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END;
            """,
            connection);
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = tenantId;
        command.Parameters.Add("@NodeId", SqlDbType.UniqueIdentifier).Value = nodeId;
        if (!Convert.ToBoolean(await command.ExecuteScalarAsync(cancellationToken)))
        {
            throw new KeyNotFoundException($"Node '{nodeId}' does not exist in tenant '{tenantId}'.");
        }
    }

    internal static async Task InsertAuditAndOutboxAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid tenantId,
        string entityKind,
        Guid entityId,
        string eventType,
        object payload,
        CancellationToken cancellationToken)
    {
        var occurredAt = DateTimeOffset.UtcNow;
        var payloadJson = JsonSerializer.Serialize(payload);
        var auditEventId = Guid.NewGuid();
        await using (var auditCommand = new SqlCommand(
            """
            INSERT INTO dbo.ExecutionGraphAuditEvents
                (EventId, TenantId, EntityKind, EntityId, EventType, OccurredAt, PayloadJson)
            VALUES
                (@EventId, @TenantId, @EntityKind, @EntityId, @EventType, @OccurredAt, @PayloadJson);
            """,
            connection,
            transaction))
        {
            auditCommand.Parameters.Add("@EventId", SqlDbType.UniqueIdentifier).Value = auditEventId;
            auditCommand.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = tenantId;
            auditCommand.Parameters.Add("@EntityKind", SqlDbType.NVarChar, 32).Value = entityKind;
            auditCommand.Parameters.Add("@EntityId", SqlDbType.UniqueIdentifier).Value = entityId;
            auditCommand.Parameters.Add("@EventType", SqlDbType.NVarChar, 64).Value = eventType;
            auditCommand.Parameters.Add("@OccurredAt", SqlDbType.DateTimeOffset).Value = occurredAt;
            AddTextParameter(auditCommand, "@PayloadJson", payloadJson);
            await auditCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var outboxCommand = new SqlCommand(
            """
            INSERT INTO dbo.ExecutionGraphOutbox
                (OutboxId, TenantId, EventType, OccurredAt, PayloadJson)
            VALUES
                (@OutboxId, @TenantId, @EventType, @OccurredAt, @PayloadJson);
            """,
            connection,
            transaction))
        {
            outboxCommand.Parameters.Add("@OutboxId", SqlDbType.UniqueIdentifier).Value = Guid.NewGuid();
            outboxCommand.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = tenantId;
            outboxCommand.Parameters.Add("@EventType", SqlDbType.NVarChar, 64).Value = eventType;
            outboxCommand.Parameters.Add("@OccurredAt", SqlDbType.DateTimeOffset).Value = occurredAt;
            AddTextParameter(outboxCommand, "@PayloadJson", payloadJson);
            await outboxCommand.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static void AddRelationshipParameters(SqlCommand command, ExecutionRelationship relationship)
    {
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = relationship.TenantId;
        command.Parameters.Add("@RelationshipId", SqlDbType.UniqueIdentifier).Value = relationship.Id;
        command.Parameters.Add("@SourceNodeId", SqlDbType.UniqueIdentifier).Value = relationship.SourceId;
        command.Parameters.Add("@TargetNodeId", SqlDbType.UniqueIdentifier).Value = relationship.TargetId;
        command.Parameters.Add("@RelationshipType", SqlDbType.Int).Value = (int)relationship.Type;
        command.Parameters.Add("@CreatedAt", SqlDbType.DateTimeOffset).Value = relationship.CreatedAt;
        AddTextParameter(command, "@AttributesJson", JsonSerializer.Serialize(relationship.Attributes));
    }

    private static void AddTextParameter(SqlCommand command, string name, string value) =>
        command.Parameters.Add(name, SqlDbType.NVarChar, -1).Value = value;

    private static ExecutionNode ReadNode(SqlDataReader reader)
    {
        var attributes = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(5)) ?? [];
        return new ExecutionNode(
            reader.GetGuid(0),
            reader.GetGuid(1),
            (ExecutionNodeType)reader.GetInt32(2),
            reader.GetString(3),
            reader.GetFieldValue<DateTimeOffset>(4),
            attributes);
    }

    private static ExecutionRelationship ReadRelationship(SqlDataReader reader)
    {
        var attributes = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(6)) ?? [];
        return new ExecutionRelationship(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetGuid(2),
            reader.GetGuid(3),
            (ExecutionRelationshipType)reader.GetInt32(4),
            reader.GetFieldValue<DateTimeOffset>(5),
            attributes);
    }
}
