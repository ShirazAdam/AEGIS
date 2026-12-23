using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Aegis.Agents;
using Aegis.Api;
using Aegis.Audit;
using Aegis.Orchestration;
using Aegis.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orleans.Runtime;

namespace Aegis.IntegrationTests;

// Multi-silo failure recovery: silo A runs in a separate `dotnet test` helper process and silo B in this test
// process, both joined to one SQL-clustered Orleans service. A's goal workers stop at file barriers; the test
// then terminates A's process (TerminateProcess/SIGKILL, no graceful shutdown) or keeps it stalled, waits for
// Orleans to declare A dead where it was killed, and lets B's real worker recover from the shared SQL state.
public sealed partial class SqlServerGoalEndToEndTests
{
    private const string AlteredAnswer = "An answer that the provider ledger never confirmed.";
    // The production worker leases for two minutes; the test hosts shorten only that duration through a store decorator.
    private static readonly TimeSpan SiloLease = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RecoveryDeadline = TimeSpan.FromMinutes(2);

    [GoalEndToEndSqlFact]
    public async Task AbruptSiloKillParksInFlightAndDurablyCompletedCallsWithoutReplay()
    {
        var inFlight = Guid.NewGuid();
        var durable = Guid.NewGuid();
        var fatal = new RecordingFatalErrorHandler();
        var transport = new ModelTransport();
        await using var survivor = CreateHost(transport, services: fatal.Register);
        using var owner = CreateClient(survivor, _tenant, Subject);
        Assert.Same(fatal, survivor.Services.GetRequiredService<IFatalErrorHandler>());
        await SubmitAsync(owner, inFlight);
        await SubmitAsync(owner, durable);

        await using var silo = await StartSiloAsync("http", [inFlight], [durable]);
        var (dispatching, dispatchingLedger) = await AssertInFlightAsync(inFlight);
        var (committing, committingLedger) = await AssertDurablyCompletedAsync(durable);
        await silo.KillAsync();
        await WaitForDeadSiloAsync(silo);

        Guid control;
        var worker = survivor.Services.GetRequiredService<GoalWorkDispatcher>();
        await worker.StartAsync(CancellationToken.None);
        try
        {
            control = await SubmitAsync(owner);
            await WaitForStatusAsync(control, GoalWorkStatus.Completed, RecoveryDeadline);
            foreach (var execution in new[] { inFlight, durable })
            {
                var parked = await WaitForStatusAsync(execution, GoalWorkStatus.Uncertain, RecoveryDeadline);
                Assert.Equal(1, parked.Attempt);
                Assert.Equal("LeaseExpiredAfterDispatchStart", parked.LastErrorCode);
                Assert.Null(parked.LeaseToken);
            }
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        Assert.Equal(IdempotencyKey(control), Assert.Single(transport.Keys));
        await AssertResponseAsync(owner, control);
        var uncertain = await ReadLedgerAsync(inFlight);
        Assert.Equal(("Uncertain", 1, (int?)1, (int?)null, (string?)null),
            (uncertain.Status, uncertain.Attempt, uncertain.GoalAttempt, uncertain.ConfirmedAttempt, uncertain.OutputHash));
        Assert.Null(uncertain.LeaseToken);
        var completed = await ReadLedgerAsync(durable);
        Assert.Equal(("Completed", 1, (int?)1, (int?)1, (string?)AnswerDigest()),
            (completed.Status, completed.Attempt, completed.GoalAttempt, completed.ConfirmedAttempt, completed.OutputHash));
        foreach (var execution in new[] { inFlight, durable })
        {
            Assert.Null(await Store.GetResponseAsync(_tenant, execution, Subject));
            await AssertResponseStatusAsync(owner, execution, HttpStatusCode.NotFound);
            Assert.Equal(execution, await SubmitAsync(owner, execution, GoalWorkStatus.Uncertain));
            var events = await ReadAuditAsync(execution);
            Assert.Single(events, item => HasGoalStatus(item, "DispatchStarted"));
            Assert.DoesNotContain(events, item => HasGoalStatus(item, "ReconciliationStarted") || HasGoalStatus(item, "Succeeded"));
        }

        var interrupted = await ProviderOperationAsync(inFlight);
        Assert.NotNull(interrupted.Started);
        Assert.Null(interrupted.Terminal);
        var confirmed = await ProviderOperationAsync(durable);
        Assert.Equal("Completed", confirmed.Terminal?.Attributes["outcome"]);

        await AssertOriginalLeaseFencedAsync(survivor, dispatching, dispatchingLedger);
        await AssertOriginalLeaseFencedAsync(survivor, committing, committingLedger);
        Assert.Equal(GoalWorkStatus.Uncertain, (await GetWorkAsync(inFlight)).Status);
        Assert.Equal(GoalWorkStatus.Uncertain, (await GetWorkAsync(durable)).Status);
        Assert.Equal(uncertain, await ReadLedgerAsync(inFlight));
        Assert.Equal(completed, await ReadLedgerAsync(durable));
        Assert.Equal(new[] { 1, 1, 1 }, await ReadDispatchStateVersionsAsync());
        Assert.Single(transport.Requests);
        Assert.Empty(fatal.Errors);
    }

    [GoalEndToEndSqlFact]
    public async Task AbruptSiloKillRecoversOnlyThroughLookupsThatMatchTheLedger()
    {
        var inFlight = Guid.NewGuid();
        var durable = Guid.NewGuid();
        var conflicting = Guid.NewGuid();
        var fatal = new RecordingFatalErrorHandler();
        var provider = new SiloRecoveryProvider(lookups: new Dictionary<Guid, string> { [conflicting] = AlteredAnswer });
        await using var survivor = CreateHost(new ModelTransport(), provider: provider, services: fatal.Register);
        using var owner = CreateClient(survivor, _tenant, Subject);
        foreach (var execution in new[] { inFlight, durable, conflicting })
        {
            await SubmitAsync(owner, execution);
        }

        await using var silo = await StartSiloAsync("reconciler", [inFlight], [durable, conflicting]);
        var (dispatching, dispatchingLedger) = await AssertInFlightAsync(inFlight);
        await AssertDurablyCompletedAsync(durable);
        await AssertDurablyCompletedAsync(conflicting);
        await silo.KillAsync();
        await WaitForDeadSiloAsync(silo);

        var worker = survivor.Services.GetRequiredService<GoalWorkDispatcher>();
        await worker.StartAsync(CancellationToken.None);
        try
        {
            foreach (var execution in new[] { inFlight, durable })
            {
                Assert.Equal(2, (await WaitForStatusAsync(execution, GoalWorkStatus.Completed, RecoveryDeadline)).Attempt);
            }

            var parked = await WaitForStatusAsync(conflicting, GoalWorkStatus.Uncertain, RecoveryDeadline);
            Assert.Equal(2, parked.Attempt);
            Assert.Equal("ProviderOutcomeUnknown", parked.LastErrorCode);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        Assert.Empty(provider.Requests);
        Assert.Equal(new[] { inFlight, durable, conflicting }.Order(), provider.Lookups.Select(key => key.OperationId).Order());
        Assert.All(provider.Lookups, key => Assert.Equal((_tenant, key.OperationId), (key.TenantId, key.ExecutionId)));
        foreach (var execution in new[] { inFlight, durable })
        {
            var ledger = await ReadLedgerAsync(execution);
            Assert.Equal(("Completed", 2, (int?)2, (int?)2, (string?)AnswerDigest()),
                (ledger.Status, ledger.Attempt, ledger.GoalAttempt, ledger.ConfirmedAttempt, ledger.OutputHash));
            await AssertResponseAsync(owner, execution);
            await AssertStoredResponseAsync(execution, "old-key");
            var events = await ReadAuditAsync(execution);
            Assert.Single(events, item => HasGoalStatus(item, "DispatchStarted"));
            Assert.Single(events, item => HasGoalStatus(item, "ReconciliationStarted"));
            var lookup = Assert.Single(events, item => item.Kind == AuditEventKind.Provider &&
                item.Phase == AuditEventPhase.Completed && item.Attributes.ContainsKey("reconciliationOnly"));
            Assert.NotEqual(execution, lookup.OperationId);
            Assert.Equal(execution.ToString("D"), lookup.Attributes["originalOperationId"]);
        }

        var pinned = await ReadLedgerAsync(conflicting);
        Assert.Equal(("Completed", 2, (int?)2, (int?)1, (string?)AnswerDigest()),
            (pinned.Status, pinned.Attempt, pinned.GoalAttempt, pinned.ConfirmedAttempt, pinned.OutputHash));
        Assert.Null(pinned.LeaseToken);
        Assert.Null(await Store.GetResponseAsync(_tenant, conflicting, Subject));
        await AssertResponseStatusAsync(owner, conflicting, HttpStatusCode.NotFound);
        Assert.Null((await ProviderOperationAsync(inFlight)).Terminal);

        await AssertOriginalLeaseFencedAsync(survivor, dispatching, dispatchingLedger);
        Assert.Equal(GoalWorkStatus.Completed, (await GetWorkAsync(inFlight)).Status);
        await AssertResponseAsync(owner, inFlight);
        Assert.Equal(new[] { 2, 2, 2 }, await ReadDispatchStateVersionsAsync());
        Assert.Empty(provider.Requests);
        Assert.Empty(fatal.Errors);
    }

    [GoalEndToEndSqlFact]
    public async Task StalledWorkerInAnotherSiloCannotCommitAfterItsLeaseIsRecovered()
    {
        var stalled = Guid.NewGuid();
        var fatal = new RecordingFatalErrorHandler();
        var transport = new ModelTransport();
        await using var survivor = CreateHost(transport, services: fatal.Register);
        using var owner = CreateClient(survivor, _tenant, Subject);
        await SubmitAsync(owner, stalled);

        await using var silo = await StartSiloAsync("http", [stalled], [], release: true);
        var (original, originalLedger) = await AssertInFlightAsync(stalled);
        var worker = survivor.Services.GetRequiredService<GoalWorkDispatcher>();
        await worker.StartAsync(CancellationToken.None);
        string lateOutcome;
        try
        {
            var parked = await WaitForStatusAsync(stalled, GoalWorkStatus.Uncertain, RecoveryDeadline);
            Assert.Equal(1, parked.Attempt);
            Assert.Equal("LeaseExpiredAfterDispatchStart", parked.LastErrorCode);
            Assert.Equal("Uncertain", (await ReadLedgerAsync(stalled)).Status);
            Assert.Null((await ProviderOperationAsync(stalled)).Terminal);
            Assert.Equal(2, await CountSilosAsync(SiloStatus.Active));

            silo.Signal($"release-{stalled:N}");
            lateOutcome = await silo.WaitForAsync($"fail-{original.WorkId:N}");
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        Assert.Equal("False|True|ProviderOutcomeUnknown", lateOutcome);
        Assert.False(silo.Exists($"complete-{original.WorkId:N}"));
        var work = await GetWorkAsync(stalled);
        Assert.Equal((GoalWorkStatus.Uncertain, 1, "LeaseExpiredAfterDispatchStart"), (work.Status, work.Attempt, work.LastErrorCode));
        var ledger = await ReadLedgerAsync(stalled);
        Assert.Equal(("Uncertain", 1, (string?)null, (Guid?)null), (ledger.Status, ledger.Attempt, ledger.OutputHash, ledger.LeaseToken));
        Assert.Null(await Store.GetResponseAsync(_tenant, stalled, Subject));
        await AssertResponseStatusAsync(owner, stalled, HttpStatusCode.NotFound);
        Assert.Equal(stalled, await SubmitAsync(owner, stalled, GoalWorkStatus.Uncertain));
        var late = await ProviderOperationAsync(stalled);
        Assert.Equal("Completed", late.Terminal?.Attributes["outcome"]);
        var events = await ReadAuditAsync(stalled);
        Assert.Single(events, item => HasGoalStatus(item, "DispatchStarted"));
        Assert.DoesNotContain(events, item => HasGoalStatus(item, "Succeeded"));

        await AssertOriginalLeaseFencedAsync(survivor, original, originalLedger);
        Assert.Equal(ledger, await ReadLedgerAsync(stalled));
        Assert.Empty(transport.Requests);
        Assert.Empty(fatal.Errors);
    }

    [GoalSiloHelperFact]
    public async Task SiloProcessHelper()
    {
        var barrier = new SiloBarrier(
            GoalSiloHelperEnvironment.Value("DIRECTORY")!, GoalSiloHelperEnvironment.Value("RELEASE") == "true");
        var holds = GoalSiloHelperEnvironment.Guids("DISPATCH_BARRIERS");
        var commits = GoalSiloHelperEnvironment.Guids("COMMIT_BARRIERS");
        var lease = TimeSpan.FromSeconds(int.Parse(GoalSiloHelperEnvironment.Value("LEASE_SECONDS")!, CultureInfo.InvariantCulture));
        var provider = GoalSiloHelperEnvironment.Value("MODE") == "reconciler" ? new SiloRecoveryProvider(barrier, holds) : null;
        var transport = new BarrierModelTransport(barrier, holds.ToDictionary(IdempotencyKey));
        await using var host = CreateHost(transport, provider: provider, services: services =>
            services.AddSingleton<IGoalWorkStore>(new SiloBarrierGoalWorkStore(
                new SqlServerGoalWorkStore(_connectionString), lease, barrier, commits)));
        var silo = host.Services.GetRequiredService<ILocalSiloDetails>().SiloAddress;
        barrier.Signal("silo", $"{Environment.ProcessId} {silo.Endpoint.Port} {silo.Generation}");
        var workers = Enumerable.Range(0, holds.Count + commits.Count)
            .Select(index => index == 0
                ? host.Services.GetRequiredService<GoalWorkDispatcher>()
                : ActivatorUtilities.CreateInstance<GoalWorkDispatcher>(host.Services))
            .ToArray();
        foreach (var worker in workers)
        {
            await worker.StartAsync(CancellationToken.None);
        }

        // The parent test terminates this process; the bound only stops an orphaned helper.
        await Task.Delay(TimeSpan.FromMinutes(4));
        Assert.Fail("The silo helper process was not terminated by its parent test.");
    }

    private async Task<SiloProcess> StartSiloAsync(string mode, Guid[] dispatchBarriers, Guid[] commitBarriers, bool release = false)
    {
        var silo = SiloProcess.Start(new Dictionary<string, string>
        {
            ["MODE"] = mode,
            ["TENANT"] = _tenant.ToString("D"),
            ["SERVICE"] = _serviceId,
            ["SCOPE_KEY"] = _scopeKey,
            ["RESPONSE_KEY"] = OldResponseKey,
            ["DISPATCH_BARRIERS"] = string.Join(',', dispatchBarriers),
            ["COMMIT_BARRIERS"] = string.Join(',', commitBarriers.Select(WorkId)),
            ["RELEASE"] = release ? "true" : "false",
            ["LEASE_SECONDS"] = ((int)SiloLease.TotalSeconds).ToString(CultureInfo.InvariantCulture)
        });
        try
        {
            await silo.WaitForStartAsync();
            foreach (var operation in dispatchBarriers)
            {
                await silo.WaitForAsync($"entered-{operation:N}");
            }

            foreach (var execution in commitBarriers)
            {
                await silo.WaitForAsync($"commit-{WorkId(execution):N}");
            }

            Assert.Equal(2, await CountSilosAsync(SiloStatus.Active));
            return silo;
        }
        catch
        {
            await silo.DisposeAsync();
            throw;
        }
    }

    private async Task<(GoalWorkItem Work, LedgerRow Ledger)> AssertInFlightAsync(Guid execution)
    {
        var work = await GetWorkAsync(execution);
        Assert.Equal((GoalWorkStatus.Dispatching, 1), (work.Status, work.Attempt));
        Assert.NotNull(work.LeaseToken);
        var ledger = await ReadLedgerAsync(execution);
        Assert.Equal(("Dispatching", 1, (int?)1, true, (string?)null),
            (ledger.Status, ledger.Attempt, ledger.GoalAttempt, ledger.CallStarted, ledger.OutputHash));
        Assert.NotNull(ledger.LeaseToken);
        Assert.Null(await Store.GetResponseAsync(_tenant, execution, Subject));
        return (work, ledger);
    }

    private async Task<(GoalWorkItem Work, LedgerRow Ledger)> AssertDurablyCompletedAsync(Guid execution)
    {
        var work = await GetWorkAsync(execution);
        Assert.Equal((GoalWorkStatus.Dispatching, 1), (work.Status, work.Attempt));
        Assert.NotNull(work.LeaseToken);
        var ledger = await ReadLedgerAsync(execution);
        Assert.Equal(("Completed", 1, (int?)1, (int?)1, (string?)AnswerDigest(), (Guid?)null),
            (ledger.Status, ledger.Attempt, ledger.GoalAttempt, ledger.ConfirmedAttempt, ledger.OutputHash, ledger.LeaseToken));
        Assert.Null(await Store.GetResponseAsync(_tenant, execution, Subject));
        return (work, ledger);
    }

    private async Task AssertOriginalLeaseFencedAsync(GoalHost survivor, GoalWorkItem original, LedgerRow ledger)
    {
        var token = original.LeaseToken!.Value;
        var response = survivor.Services.GetRequiredService<IGoalResponseProtector>()
            .Protect(_tenant, original.ExecutionId, original.WorkId, Answer);
        Assert.False(await Store.MarkDispatchStartedAsync(original.WorkId, token));
        Assert.False(await Store.CompleteAsync(original.WorkId, token, AnswerDigest(), response, Provider, Model));
        Assert.False(await Store.FailAsync(original.WorkId, token, "LateOriginalWorker", uncertain: false));
        Assert.False(await Store.ReleaseBeforeDispatchAsync(original.WorkId, token));
        var key = new ProviderOperationKey(_tenant, original.ExecutionId, original.OperationId);
        var providerLedger = new SqlServerProviderExecutionLedger(_connectionString);
        Assert.Null(await providerLedger.ClaimAsync(key, ledger.RequestHash, ledger.CanReconcile, token));
        if (ledger.LeaseToken is { } providerToken)
        {
            var claim = new ProviderExecutionClaim(key, providerToken, token, ledger.Attempt, false, null);
            Assert.False(await providerLedger.MarkStartedAsync(claim));
            Assert.False(await providerLedger.FinishAsync(claim, ProviderExecutionOutcome.Completed, AnswerDigest()));
        }

        var expired = await Assert.ThrowsAsync<InvalidOperationException>(() => RecordLeaseAsync(survivor.Services, original));
        Assert.Contains("no longer current", expired.Message);
    }

    private async Task<ReplayedOperation> ProviderOperationAsync(Guid execution)
    {
        var replay = await new ExecutionReplayService(new SqlServerAuditEventStore(_connectionString))
            .ReplayAsync(_tenant, execution);
        Assert.True(replay.IntegrityVerified);
        return Assert.Single(replay.Operations, operation =>
            operation.Kind == AuditEventKind.Provider && operation.OperationId == execution);
    }

    private async Task<LedgerRow> ReadLedgerAsync(Guid execution)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT Status, Attempt, GoalAttempt, ConfirmedAttempt, CallStarted, CanReconcile, LeaseToken,
                   OutputHash, RequestHash
            FROM dbo.ProviderExecutions
            WHERE TenantId = @tenant AND ExecutionId = @id AND OperationId = @id;
            """, connection);
        command.Parameters.Add("@tenant", SqlDbType.UniqueIdentifier).Value = _tenant;
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = execution;
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new LedgerRow(
            reader.GetString(0),
            reader.GetInt32(1),
            reader.IsDBNull(2) ? null : reader.GetInt32(2),
            reader.IsDBNull(3) ? null : reader.GetInt32(3),
            reader.GetBoolean(4),
            reader.GetBoolean(5),
            reader.IsDBNull(6) ? null : reader.GetGuid(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.GetString(8));
    }

    private async Task<int> CountSilosAsync(SiloStatus status)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT COUNT(*) FROM dbo.OrleansMembershipTable WHERE DeploymentId = @deployment AND Status = @status;
            """, connection);
        command.Parameters.Add("@deployment", SqlDbType.NVarChar, 150).Value = _serviceId;
        command.Parameters.Add("@status", SqlDbType.Int).Value = (int)status;
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private async Task WaitForDeadSiloAsync(SiloProcess silo)
    {
        using var timeout = new CancellationTokenSource(RecoveryDeadline);
        while (true)
        {
            await using (var connection = new SqlConnection(_connectionString))
            {
                await connection.OpenAsync();
                await using var command = new SqlCommand("""
                    SELECT Status FROM dbo.OrleansMembershipTable
                    WHERE DeploymentId = @deployment AND Port = @port AND Generation = @generation;
                    """, connection);
                command.Parameters.Add("@deployment", SqlDbType.NVarChar, 150).Value = _serviceId;
                command.Parameters.Add("@port", SqlDbType.Int).Value = silo.Port;
                command.Parameters.Add("@generation", SqlDbType.Int).Value = silo.Generation;
                if (await command.ExecuteScalarAsync() is int status && status == (int)SiloStatus.Dead)
                {
                    break;
                }
            }

            Assert.False(timeout.IsCancellationRequested, "The surviving silo did not declare the terminated silo dead.");
            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }

        Assert.Equal(1, await CountSilosAsync(SiloStatus.Active));
    }

    private Guid WorkId(Guid execution) => GoalSubmissionService.StableId(_tenant, execution, "goal-work");

    private string IdempotencyKey(Guid execution) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{_tenant:N}:{execution:N}:{execution:N}")));

    private sealed record LedgerRow(
        string Status, int Attempt, int? GoalAttempt, int? ConfirmedAttempt, bool CallStarted, bool CanReconcile,
        Guid? LeaseToken, string? OutputHash, string RequestHash);

    private sealed class SiloProcess : IAsyncDisposable
    {
        private static readonly TimeSpan StartDeadline = TimeSpan.FromMinutes(2);
        private readonly Process _driver;
        private readonly Task<string> _output;
        private readonly Task<string> _error;
        private readonly string _directory;
        private Process? _silo;

        private SiloProcess(Process driver, string directory)
        {
            _driver = driver;
            _directory = directory;
            _output = driver.StandardOutput.ReadToEndAsync();
            _error = driver.StandardError.ReadToEndAsync();
        }

        public int Port { get; private set; }
        public int Generation { get; private set; }

        public static SiloProcess Start(IReadOnlyDictionary<string, string> settings)
        {
            var directory = Path.Combine(Path.GetTempPath(), $"aegis-silo-{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            var root = FindSolutionRoot();
            var startInfo = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = root,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var argument in new[]
                     {
                         "test", Path.Combine(root, "Aegis.IntegrationTests", "Aegis.IntegrationTests.csproj"),
                         "--no-build", "--no-restore", "--nologo", "--configuration", BuildConfiguration(), "--filter",
                         $"FullyQualifiedName~{typeof(SqlServerGoalEndToEndTests).FullName}.{nameof(SiloProcessHelper)}"
                     })
            {
                startInfo.ArgumentList.Add(argument);
            }

            foreach (var (name, value) in settings)
            {
                startInfo.Environment[GoalSiloHelperEnvironment.Prefix + name] = value;
            }

            startInfo.Environment[GoalSiloHelperEnvironment.Prefix + "DIRECTORY"] = directory;
            startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            var driver = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Could not start the silo helper process.");
            return new SiloProcess(driver, directory);
        }

        public async Task WaitForStartAsync()
        {
            var fields = (await WaitForAsync("silo")).Split(' ');
            _silo = Process.GetProcessById(int.Parse(fields[0], CultureInfo.InvariantCulture));
            Port = int.Parse(fields[1], CultureInfo.InvariantCulture);
            Generation = int.Parse(fields[2], CultureInfo.InvariantCulture);
            Assert.NotEqual(Environment.ProcessId, _silo.Id);
        }

        public async Task<string> WaitForAsync(string name)
        {
            var path = Path.Combine(_directory, name);
            var elapsed = Stopwatch.StartNew();
            while (!File.Exists(path))
            {
                if (_driver.HasExited || _silo?.HasExited == true || elapsed.Elapsed > StartDeadline)
                {
                    Assert.Fail($"The silo helper did not reach '{name}'.{Environment.NewLine}{await StopAndDescribeAsync()}");
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100));
            }

            return await File.ReadAllTextAsync(path);
        }

        public void Signal(string name) => File.WriteAllText(Path.Combine(_directory, name), string.Empty);

        public bool Exists(string name) => File.Exists(Path.Combine(_directory, name));

        public async Task KillAsync()
        {
            var silo = _silo ?? throw new InvalidOperationException("The silo helper has not started.");
            Assert.False(silo.HasExited, "The silo process exited before the barrier.");
            // Terminate only the process hosting the silo: no graceful Orleans, host or SQL shutdown runs.
            silo.Kill();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await silo.WaitForExitAsync(timeout.Token);
            Assert.True(silo.HasExited);
            await StopDriverAsync();
        }

        public async ValueTask DisposeAsync()
        {
            if (_silo is { HasExited: false } silo)
            {
                silo.Kill();
            }

            await StopDriverAsync();
            _silo?.Dispose();
            _driver.Dispose();
            try
            {
                Directory.Delete(_directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        private async Task StopDriverAsync()
        {
            if (!_driver.HasExited)
            {
                _driver.Kill(entireProcessTree: true);
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await _driver.WaitForExitAsync(timeout.Token);
        }

        private async Task<string> StopAndDescribeAsync()
        {
            await StopDriverAsync();
            return $"{await _output}{Environment.NewLine}{await _error}";
        }

        private static string BuildConfiguration() =>
            new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                .Parent!.Name;

        private static string FindSolutionRoot()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Aegis.sln")))
            {
                directory = directory.Parent;
            }

            return directory?.FullName
                ?? throw new DirectoryNotFoundException("Could not find Aegis.sln for the silo helper process.");
        }
    }

    private sealed class SiloBarrier(string directory, bool release)
    {
        public void Signal(string name, string content = "")
        {
            var temporary = Path.Combine(directory, $"{name}.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(temporary, content);
            File.Move(temporary, Path.Combine(directory, name), overwrite: true);
        }

        public async Task HoldAsync(Guid operation, CancellationToken cancellationToken)
        {
            Signal($"entered-{operation:N}");
            var released = Path.Combine(directory, $"release-{operation:N}");
            while (!release || !File.Exists(released))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
            }
        }
    }

    private sealed class BarrierModelTransport(SiloBarrier barrier, IReadOnlyDictionary<string, Guid> holds) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (holds.TryGetValue(request.Headers.GetValues("Idempotency-Key").Single(), out var operation))
            {
                await barrier.HoldAsync(operation, cancellationToken);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { choices = new[] { new { message = new { content = Answer } } } })
            };
        }
    }

    private sealed class SiloRecoveryProvider(
        SiloBarrier? barrier = null,
        IReadOnlySet<Guid>? holds = null,
        IReadOnlyDictionary<Guid, string>? lookups = null) : IExecutionProvider, IProviderOperationReconciler
    {
        public string ProviderId => Provider;
        public string RecoveryNamespace => "fixture-account";
        public ProviderCapabilities Capabilities { get; } = new(Provider, [Model], true, false, ProviderCostReporting.None);
        public ConcurrentQueue<ProviderOperationKey> Requests { get; } = new();
        public ConcurrentQueue<ProviderOperationKey> Lookups { get; } = new();

        public async ValueTask<ProviderExecutionResponse> ExecuteAsync(
            ProviderExecutionRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Enqueue(new(request.TenantId, request.ExecutionId, request.OperationId));
            if (barrier is not null && holds?.Contains(request.OperationId) == true)
            {
                await barrier.HoldAsync(request.OperationId, cancellationToken);
            }

            return new(request.OperationId, Provider, ProviderExecutionOutcome.Completed, ProviderCost.Unknown, Answer);
        }

        public ValueTask<ProviderOperationResult?> RetrieveAsync(
            ProviderOperationKey key, string modelId, CancellationToken cancellationToken = default)
        {
            Lookups.Enqueue(key);
            var output = lookups?.GetValueOrDefault(key.OperationId) ?? Answer;
            return ValueTask.FromResult<ProviderOperationResult?>(new(key, modelId, new ProviderExecutionResponse(
                key.OperationId, Provider, ProviderExecutionOutcome.Completed, ProviderCost.Unknown, output)));
        }
    }

    // Shortens the claimed lease, stops chosen work before its goal commit and records late commit attempts.
    private sealed class SiloBarrierGoalWorkStore(
        IGoalWorkStore inner, TimeSpan lease, SiloBarrier barrier, IReadOnlySet<Guid> commitBarriers) : IGoalWorkStore
    {
        public ValueTask<GoalWorkItem> SubmitAsync(GoalSubmissionRecord submission, CancellationToken cancellationToken = default) =>
            inner.SubmitAsync(submission, cancellationToken);

        public ValueTask<GoalWorkItem?> ClaimNextAsync(string workerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default) =>
            inner.ClaimNextAsync(workerId, lease, cancellationToken);

        public ValueTask<GoalWorkItem?> GetAsync(Guid tenantId, Guid workId, CancellationToken cancellationToken = default) =>
            inner.GetAsync(tenantId, workId, cancellationToken);

        public ValueTask<bool> MarkDispatchStartedAsync(Guid workId, Guid leaseToken, CancellationToken cancellationToken = default) =>
            inner.MarkDispatchStartedAsync(workId, leaseToken, cancellationToken);

        public async ValueTask<bool> CompleteAsync(
            Guid workId, Guid leaseToken, string responseSha256, ProtectedGoalResponse response, string providerId,
            string modelId, CancellationToken cancellationToken = default)
        {
            if (commitBarriers.Contains(workId))
            {
                barrier.Signal($"commit-{workId:N}");
                await Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None);
            }

            var completed = await inner.CompleteAsync(workId, leaseToken, responseSha256, response, providerId, modelId, cancellationToken);
            barrier.Signal($"complete-{workId:N}", completed.ToString());
            return completed;
        }

        public ValueTask<StoredGoalResponse?> GetResponseAsync(
            Guid tenantId, Guid executionId, string subjectId, CancellationToken cancellationToken = default) =>
            inner.GetResponseAsync(tenantId, executionId, subjectId, cancellationToken);

        public async ValueTask<bool> FailAsync(
            Guid workId, Guid leaseToken, string errorCode, bool uncertain, CancellationToken cancellationToken = default)
        {
            var failed = await inner.FailAsync(workId, leaseToken, errorCode, uncertain, cancellationToken);
            barrier.Signal($"fail-{workId:N}", $"{failed}|{uncertain}|{errorCode}");
            return failed;
        }

        public ValueTask<bool> ReleaseBeforeDispatchAsync(Guid workId, Guid leaseToken, CancellationToken cancellationToken = default) =>
            inner.ReleaseBeforeDispatchAsync(workId, leaseToken, cancellationToken);
    }

    // Prevents a false death declaration of the in-process survivor silo from failing the whole test run fast.
    private sealed class RecordingFatalErrorHandler : IFatalErrorHandler
    {
        public ConcurrentQueue<string> Errors { get; } = new();

        public bool IsUnexpected(Exception exception) => true;

        public void OnFatalException(object? sender = null, string? context = null, Exception? exception = null) =>
            Errors.Enqueue($"{sender?.GetType().Name}: {context}");

        public void Register(IServiceCollection services) =>
            services.Replace(ServiceDescriptor.Singleton<IFatalErrorHandler>(this));
    }
}

internal static class GoalSiloHelperEnvironment
{
    public const string Prefix = "AEGIS_GOAL_SILO_HELPER_";

    public static string? Value(string name) =>
        Environment.GetEnvironmentVariable(Prefix + name) is { Length: > 0 } value ? value : null;

    public static IReadOnlySet<Guid> Guids(string name) =>
        (Value(name) ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Guid.Parse).ToHashSet();
}

public sealed class GoalSiloHelperFactAttribute : FactAttribute
{
    public GoalSiloHelperFactAttribute()
    {
        if (GoalSiloHelperEnvironment.Value("MODE") is null ||
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(GoalEndToEndSqlFactAttribute.Variable)))
        {
            Skip = "This helper hosts the second silo process for the SQL goal multi-silo recovery tests.";
        }
    }
}
