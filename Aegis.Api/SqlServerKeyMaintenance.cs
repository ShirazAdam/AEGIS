using System.Data;
using System.Security.Cryptography;
using System.Text;
using Aegis.Audit;
using Aegis.Observability;
using Aegis.Orchestration;
using Aegis.Orleans;
using Aegis.Persistence;
using Microsoft.Data.SqlClient;
using Orleans.Storage;

namespace Aegis.Api;

public sealed record KeyMaintenanceResult(long After, int Rows, long References, long Legacy, long Rewritten, bool More);

internal sealed class KeyRuntimeFence(string connectionString, IConfiguration configuration) : IHostedService, IAsyncDisposable
{
    private SqlConnection? _connection;

    public async Task StartAsync(CancellationToken cancellationToken) =>
        _connection = await SqlServerKeyMaintenance.OpenRuntimeFenceAsync(connectionString, configuration, cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _connection, null) is { } connection)
        {
            await connection.DisposeAsync();
        }
    }
}

public sealed class SqlServerKeyMaintenance(
    string connectionString, IConfiguration configuration, IGrainStorageSerializer serializer)
{
    private static readonly Guid AuditTenant = new("dd7eb155-9608-4a2d-b825-2d12e79516ea");
    private static readonly Guid AuditExecution = new("5e402b12-a486-41cc-b4be-d3b1077a4366");
    private const int ReportBatchSize = 8;

    public async Task<KeyMaintenanceResult> RunAsync(string command, string store, string? keyId, long after,
        int batchSize, CancellationToken token = default)
    {
        var (section, grainType) = store switch
        {
            "responses" => ("Aegis:GoalResponses", (string?)null),
            "sessions" => ("Aegis:AgentSessions", "conversation"),
            "history" => (ConversationHistoryProtector.ConfigurationSectionPath, "conversationHistory"),
            _ => throw new ArgumentException("Choose responses, sessions or history.")
        };
        var migrate = command == "migrate";
        var retire = command == "retire";
        if ((!migrate && !retire && command != "usage") || after < 0 || batchSize is < 1 or > 20 ||
            (!migrate && (after != 0 || !IsKeyId(keyId))) || (migrate && keyId is not null))
        {
            throw new ArgumentException("Invalid maintenance operation, cursor, batch size or key identifier.");
        }
        using var telemetry = OperationalTelemetry.Start(migrate ? "keys.migrate" : retire ? "keys.retire" : "keys.usage");
        var active = configuration[$"{section}:KeyId"];
        if (!IsKeyId(active) || (retire && string.Equals(active, keyId, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("Configure a valid active key different from the key being retired.");
        }
        IGoalResponseProtector? responses = store == "responses" ? new GoalResponseProtector(configuration) : null;
        var sessions = store == "sessions" ? new AgentSessionStateProtector(configuration) : null;
        var history = store == "history" ? new ConversationHistoryProtector(configuration) : null;

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using (var authorise = new SqlCommand("""
            SELECT CAST(CASE WHEN IS_ROLEMEMBER('AegisKeyMaintainer') = 1 OR IS_MEMBER('db_owner') = 1
                THEN 1 ELSE 0 END AS bit);
            """, connection))
        {
            if (await authorise.ExecuteScalarAsync(token) is not true)
            {
                throw new InvalidOperationException("The authenticated SQL identity cannot perform key maintenance.");
            }
        }
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, token);
        await AcquireLockAsync(connection, transaction, token);
        await RequireUsableKeyAsync(connection, transaction, store, active!, token);
        var last = after;
        long references = 0, legacy = 0, rewritten = 0;
        var count = 0;
        bool more;
        do
        {
            var limit = migrate ? batchSize : ReportBatchSize;
            var ids = await ReadIdsAsync(connection, transaction, grainType, last, limit + 1, token);
            more = ids.Count > limit;
            foreach (var id in ids.Take(limit))
            {
                var result = responses is not null
                    ? await ProcessResponseAsync(connection, transaction, responses, id, keyId, active!, migrate, token)
                    : await ProcessGrainAsync(connection, transaction, grainType!, sessions, history, id,
                        keyId, active!, migrate, token);
                references += result.References;
                legacy += result.Legacy;
                rewritten += result.Rewritten;
                last = id;
                count++;
            }
        }
        while (!migrate && more);

        var recordRetirement = false;
        if (retire)
        {
            if (references > 0 || legacy > 0)
            {
                telemetry.Complete("in_use");
                throw new InvalidOperationException("Retirement refused: stored references or legacy state remain.");
            }
            await using var retireKey = new SqlCommand("""
                IF NOT EXISTS (SELECT 1 FROM dbo.AegisRetiredEncryptionKeys WHERE StoreName = @Store AND KeyId = @Key)
                BEGIN
                    INSERT dbo.AegisRetiredEncryptionKeys (StoreName, KeyId, RetiredAt)
                    VALUES (@Store, @Key, SYSUTCDATETIME());
                    SELECT 1;
                END
                ELSE SELECT 0;
                """, connection, transaction);
            BindKey(retireKey, store, keyId!);
            recordRetirement = await retireKey.ExecuteScalarAsync(token) is 1;
        }
        if (recordRetirement || (migrate && rewritten > 0))
        {
            await using var login = new SqlCommand("SELECT ORIGINAL_LOGIN();", connection, transaction);
            var actor = (string)(await login.ExecuteScalarAsync(token) ?? throw new InvalidOperationException("No SQL actor."));
            await SqlServerGoalWorkStore.AppendAuditEventAsync(connection, transaction, AuditEvent.CreateObserved(
                Guid.NewGuid(), AuditTenant, AuditExecution, AuditEventKind.Governance,
                retire ? "EncryptionKeyRetired" : "EncryptedStateMigrated", actor, DateTimeOffset.UtcNow,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["store"] = store,
                    ["keyId"] = retire ? keyId! : active!,
                    ["rewritten"] = rewritten.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["after"] = last.ToString(System.Globalization.CultureInfo.InvariantCulture)
                }), token);
        }
        await transaction.CommitAsync(token);
        telemetry.Complete(migrate && more ? "more" : "completed", migrate ? rewritten : count);
        return new(last, count, references, legacy, rewritten, more);
    }

    internal static async Task<SqlConnection> OpenRuntimeFenceAsync(
        string connectionString, IConfiguration configuration, CancellationToken token = default)
    {
        var connection = new SqlConnection(new SqlConnectionStringBuilder(connectionString)
        {
            Pooling = false,
            ConnectRetryCount = 0
        }.ConnectionString);
        try
        {
            await connection.OpenAsync(token);
            await AcquireLockAsync(connection, null, token);
            foreach (var (store, section) in new[]
            {
                ("responses", "Aegis:GoalResponses"), ("sessions", "Aegis:AgentSessions"),
                ("history", ConversationHistoryProtector.ConfigurationSectionPath)
            })
            {
                if (configuration[$"{section}:KeyId"] is { } active)
                {
                    await RequireUsableKeyAsync(connection, null, store, active, token);
                }
            }
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task AcquireLockAsync(SqlConnection connection, SqlTransaction? transaction, CancellationToken token)
    {
        await using var command = new SqlCommand("""
            DECLARE @Result int;
            EXEC @Result = sys.sp_getapplock @Resource = 'Aegis.KeyMaintenance', @LockMode = @Mode,
                @LockOwner = @Owner, @LockTimeout = 0, @DbPrincipal = 'public';
            SELECT @Result;
            """, connection, transaction);
        command.Parameters.AddWithValue("@Mode", transaction is null ? "Shared" : "Exclusive");
        command.Parameters.AddWithValue("@Owner", transaction is null ? "Session" : "Transaction");
        if (await command.ExecuteScalarAsync(token) is not int result || result < 0)
        {
            throw new InvalidOperationException("The encryption maintenance lock is unavailable. Stop all API hosts and silos.");
        }
    }

    private static async Task RequireUsableKeyAsync(SqlConnection connection, SqlTransaction? transaction,
        string store, string key, CancellationToken token)
    {
        await using var command = new SqlCommand("""
            SELECT CAST(1 AS bit) FROM dbo.AegisRetiredEncryptionKeys WHERE StoreName = @Store AND KeyId = @Key;
            """, connection, transaction);
        BindKey(command, store, key);
        if (await command.ExecuteScalarAsync(token) is true)
        {
            throw new InvalidOperationException("An active encryption key has already been retired.");
        }
    }

    private static bool IsKeyId(string? key) => key is { Length: > 0 and <= 64 } &&
        key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static void BindKey(SqlCommand command, string store, string key)
    {
        command.Parameters.Add("@Store", SqlDbType.VarChar, 24).Value = store;
        command.Parameters.Add("@Key", SqlDbType.VarChar, 64).Value = key;
    }

    private static async Task<List<long>> ReadIdsAsync(SqlConnection connection, SqlTransaction transaction,
        string? grainType, long after, int limit, CancellationToken token)
    {
        await using var command = new SqlCommand(grainType is null
            ? """
              SELECT TOP (@Limit) AegisKeyScanId FROM dbo.ExecutionGoalResponses
              WHERE AegisKeyScanId > @After ORDER BY AegisKeyScanId;
              """
            : """
              SELECT TOP (@Limit) AegisKeyScanId FROM dbo.OrleansStorage
              WHERE GrainTypeString = @GrainType AND AegisKeyScanId > @After AND PayloadBinary IS NOT NULL
              ORDER BY AegisKeyScanId;
              """, connection, transaction);
        command.Parameters.Add("@Limit", SqlDbType.Int).Value = limit;
        command.Parameters.Add("@After", SqlDbType.BigInt).Value = after;
        if (grainType is not null)
        {
            command.Parameters.Add("@GrainType", SqlDbType.NVarChar, 512).Value = grainType;
        }
        using var reader = await command.ExecuteReaderAsync(token);
        var ids = new List<long>();
        while (await reader.ReadAsync(token))
        {
            ids.Add(reader.GetInt64(0));
        }
        return ids;
    }

    private static async Task<(int References, int Legacy, int Rewritten)> ProcessResponseAsync(
        SqlConnection connection, SqlTransaction transaction, IGoalResponseProtector protector, long id,
        string? key, string active, bool migrate, CancellationToken token)
    {
        await using var read = ForId(connection, transaction, id, """
            SELECT TenantId, ExecutionId, WorkId, ResponseSha256, KeyId, Nonce, Ciphertext, AuthenticationTag
            FROM dbo.ExecutionGoalResponses WITH (UPDLOCK) WHERE AegisKeyScanId = @Id;
            """);
        await using var reader = await read.ExecuteReaderAsync(token);
        Require(await reader.ReadAsync(token));
        var tenant = reader.GetGuid(0);
        var execution = reader.GetGuid(1);
        var work = reader.GetGuid(2);
        var envelope = new ProtectedGoalResponse(reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7));
        var plaintext = protector.Unprotect(tenant, execution, work, envelope);
        var bytes = Encoding.UTF8.GetBytes(plaintext);
        try
        {
            Require(Convert.ToHexString(SHA256.HashData(bytes)).Equals(reader.GetString(3), StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
        await reader.DisposeAsync();
        if (!migrate || envelope.KeyId == active)
        {
            return (envelope.KeyId == key ? 1 : 0, 0, 0);
        }
        var changed = protector.Protect(tenant, execution, work, plaintext);
        await using var update = ForId(connection, transaction, id, """
            UPDATE dbo.ExecutionGoalResponses SET KeyId = @Active, Nonce = @Nonce, Ciphertext = @Ciphertext,
                AuthenticationTag = @Tag
            WHERE AegisKeyScanId = @Id AND KeyId = @Previous COLLATE Latin1_General_100_BIN2;
            """);
        update.Parameters.Add("@Active", SqlDbType.VarChar, 64).Value = changed.KeyId;
        update.Parameters.Add("@Nonce", SqlDbType.VarChar, 16).Value = changed.Nonce;
        update.Parameters.Add("@Ciphertext", SqlDbType.VarChar, -1).Value = changed.Ciphertext;
        update.Parameters.Add("@Tag", SqlDbType.VarChar, 24).Value = changed.Tag;
        update.Parameters.Add("@Previous", SqlDbType.VarChar, 64).Value = envelope.KeyId;
        Require(await update.ExecuteNonQueryAsync(token) == 1);
        return (0, 0, 1);
    }

    private async Task<(int References, int Legacy, int Rewritten)> ProcessGrainAsync(
        SqlConnection connection, SqlTransaction transaction, string grainType, AgentSessionStateProtector? sessions,
        ConversationHistoryProtector? history, long id, string? key, string active, bool migrate, CancellationToken token)
    {
        await using var read = ForId(connection, transaction, id, """
            SELECT GrainIdExtensionString, Version, PayloadBinary
            FROM dbo.OrleansStorage WITH (UPDLOCK)
            WHERE GrainTypeString = @GrainType AND AegisKeyScanId = @Id;
            """);
        read.Parameters.Add("@GrainType", SqlDbType.NVarChar, 512).Value = grainType;
        await using var reader = await read.ExecuteReaderAsync(token);
        Require(await reader.ReadAsync(token));
        var grainKey = reader.GetString(0);
        var version = reader.GetInt32(1);
        var payload = new BinaryData((byte[])reader.GetValue(2));
        await reader.DisposeAsync();
        var (tenant, conversation) = RuntimeGrainKey.Parse(grainKey);
        var references = 0;
        var legacy = 0;
        var rewritten = 0;
        BinaryData? replacement = null;
        if (sessions is not null)
        {
            var state = serializer.Deserialize<ConversationState>(payload)
                ?? throw new InvalidOperationException("Stored conversation state is missing.");
            Require(state.TenantId == tenant && state.ConversationId == conversation && state.ExecutionId != Guid.Empty);
            foreach (var (agent, snapshot) in state.AgentSessions?.ToArray() ?? [])
            {
                Require(snapshot.TenantId == tenant && snapshot.ConversationId == conversation &&
                    snapshot.ExecutionId == state.ExecutionId && snapshot.AgentId == agent);
                var plaintext = sessions.Unprotect(snapshot, out var storedKey);
                references += storedKey is not null && storedKey == key ? 1 : 0;
                legacy += storedKey is null ? 1 : 0;
                if (migrate && storedKey != active)
                {
                    state.AgentSessions![agent] = snapshot with
                    {
                        SerialisedState = sessions.Protect(tenant, conversation, state.ExecutionId,
                            agent, snapshot.Version, plaintext)
                    };
                    rewritten++;
                }
            }
            if (rewritten > 0)
            {
                replacement = serializer.Serialize(state);
            }
        }
        else
        {
            var state = serializer.Deserialize<ConversationHistoryState>(payload)
                ?? throw new InvalidOperationException("Stored conversation history is missing.");
            Require(state.TenantId == tenant && state.ConversationId == conversation && state.ExecutionId != Guid.Empty);
            for (var index = 0; index < state.Turns.Count; index++)
            {
                var turn = state.Turns[index];
                var binding = new ConversationHistoryTurnBinding(tenant, conversation, state.ExecutionId,
                    turn.TurnId, turn.Sequence, turn.Role, turn.Classification, turn.ProviderId, turn.ModelId,
                    turn.OperationId, turn.AttemptOperationId, turn.RecordedAt);
                var plaintext = history!.Unprotect(binding, turn.ProtectedText, out var storedKey);
                Require(plaintext.Length == turn.TextLength);
                references += storedKey == key ? 1 : 0;
                if (migrate && storedKey != active)
                {
                    state.Turns[index] = turn with { ProtectedText = history.Protect(binding, plaintext) };
                    rewritten++;
                }
            }
            if (rewritten > 0)
            {
                replacement = serializer.Serialize(state);
            }
        }
        if (replacement is not null)
        {
            await using var update = ForId(connection, transaction, id, """
                UPDATE dbo.OrleansStorage SET PayloadBinary = @Payload, Version = Version + 1, ModifiedOn = SYSUTCDATETIME()
                WHERE AegisKeyScanId = @Id AND GrainTypeString = @GrainType AND Version = @Version;
                """);
            update.Parameters.Add("@Payload", SqlDbType.VarBinary, -1).Value = replacement.ToArray();
            update.Parameters.Add("@GrainType", SqlDbType.NVarChar, 512).Value = grainType;
            update.Parameters.Add("@Version", SqlDbType.Int).Value = version;
            Require(await update.ExecuteNonQueryAsync(token) == 1);
        }
        return (references, legacy, rewritten);
    }

    private static SqlCommand ForId(SqlConnection connection, SqlTransaction transaction, long id, string sql)
    {
        var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.Add("@Id", SqlDbType.BigInt).Value = id;
        return command;
    }

    private static void Require(bool condition)
    {
        if (!condition)
        {
            throw new InvalidOperationException("Stored encryption evidence is inconsistent or changed during maintenance.");
        }
    }
}
