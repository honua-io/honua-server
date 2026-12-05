// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.ControlPlane;
using Honua.ControlPlane.Executors;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Infrastructure.Migrations;
using Honua.Core.Features.ControlPlane.Restore;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class ComposeProposalExecutorTests
{
    private static string Digest(char hex) => "sha256:" + new string(hex, 64);

    [UnitTheory]
    [InlineData(":")]
    [InlineData(";")]
    public async Task StartImageAsync_CustomerComposeFileList_PreservesOverridesBeforeManagedImage(string separator)
    {
        var root = Path.Join(Path.GetTempPath(), "honua-compose-unit", Guid.NewGuid().ToString("N"));
        var options = ValidOptions(root, Digest('a'));
        var files = new[] { "compose.yaml", "compose.executor.yaml", "customer.yaml", ComposeExecutorProtocol.OverrideFileName };
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"{ComposeExecutorOptions.SectionName}:ComposeFileList"] = string.Join(separator, files),
            [$"{ComposeExecutorOptions.SectionName}:ComposePathSeparator"] = separator,
        }).Build();
        config.GetSection(ComposeExecutorOptions.SectionName).Bind(options);
        foreach (var name in files)
            await File.WriteAllTextAsync(Path.Combine(options.ProjectDirectory, name), "services: {}\n");
        var docker = new RecordingDocker();
        using var controller = new ComposeProjectController(options, docker);

        var failure = await controller.StartImageAsync(Digest('b'), CancellationToken.None);

        Assert.Null(failure);
        var arguments = Assert.Single(docker.Argv);
        var composeFiles = arguments.Select((argument, index) => (argument, index))
            .Where(item => item.argument == "-f").Select(item => arguments[item.index + 1]);
        Assert.Equal(files.Select(name => Path.Combine(options.ProjectDirectory, name)), composeFiles);
    }

    [UnitTest]
    public async Task Observe_MissingProjectIdentity_ReportsUnknownWithoutScopeMismatch()
    {
        var root = Path.Join(Path.GetTempPath(), "honua-compose-unit", Guid.NewGuid().ToString("N"));
        var options = ValidOptions(root, Digest('a'));
        var docker = Substitute.For<IDockerComposeProcess>();
        docker.RunAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(new DockerProcessResult(0, "{\"Service\":\"honua\",\"Project\":\"\",\"ID\":\"container\",\"State\":\"running\"}", string.Empty));
        using var controller = new ComposeProjectController(options, docker);
        var response = await controller.ExecuteAsync(new ComposeExecutorRequest { Op = "observe" });
        Assert.True(response.Ok);
        Assert.Equal("Unknown", Assert.Single(response.Services, row => row.Service == "honua").Status);
        Assert.NotEqual(ComposeExecutorCodes.ScopeViolation, response.Code);
    }

    [UnitTest]
    public async Task Restart_UnregisteredService_RefusesBeforeDocker()
    {
        var root = Path.Join(Path.GetTempPath(), "honua-compose-unit", Guid.NewGuid().ToString("N"));
        var options = ValidOptions(root, Digest('a'));
        var docker = new RecordingDocker();
        using var controller = new ComposeProjectController(options, docker);
        var result = await controller.ExecuteAsync(new ComposeExecutorRequest { Op = "restart", Service = "compose-manager" });
        Assert.False(result.Ok);
        Assert.Equal(ComposeExecutorCodes.ScopeViolation, result.Code);
        Assert.Empty(docker.Argv);
    }

    [UnitTest]
    public void ExtraProjectOrCommand_IsScopeViolation_AndDoesNotParse()
    {
        Assert.False(ComposeExecutorProtocol.TryReadRequest(
            "{\"op\":\"status\",\"project\":\"other\"}",
            out _,
            out var projectFailure));
        Assert.Equal(ComposeExecutorCodes.ScopeViolation, projectFailure!.Code);

        Assert.False(ComposeExecutorProtocol.TryReadRequest(
            "{\"op\":\"status\",\"command\":\"rm\"}",
            out _,
            out var commandFailure));
        Assert.Equal(ComposeExecutorCodes.ScopeViolation, commandFailure!.Code);
    }

    [UnitTest]
    public async Task ImageOverrideWriteFailure_ReturnsFailureBeforeStartingImage()
    {
        var root = Path.Combine(Path.GetTempPath(), "honua-compose-unit", Guid.NewGuid().ToString("N"));
        var options = ValidOptions(root, Digest('a'));
        Directory.CreateDirectory(Path.Combine(options.ProjectDirectory, ComposeExecutorProtocol.OverrideFileName + ".tmp"));
        var docker = new RecordingDocker();
        using var controller = new ComposeProjectController(options, docker);

        var response = await controller.StartImageAsync(Digest('a'), CancellationToken.None);

        Assert.NotNull(response);
        Assert.False(response.Ok);
        Assert.Equal(ComposeExecutorCodes.ReadbackIncomplete, response.Code);
        Assert.Empty(docker.Argv);
    }

    [UnitTest]
    public async Task BackupAfterRestore_UsesFreshPostgresStagingFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "honua-compose-unit", Guid.NewGuid().ToString("N"));
        var options = ValidOptions(root, Digest('a'));
        options.DatabaseSchema = "ServingData";
        var docker = new StagingDocker();
        using var controller = new ComposeProjectController(options, docker);

        var first = await controller.TakeBackupAsync(Digest('b'), 140, CancellationToken.None);
        Assert.Null(first.Failure);
        var manifestPath = Path.Combine(options.BackupDirectory, first.BackupId!, "manifest.json");
        var manifest = System.Text.Json.JsonSerializer.Deserialize(
            await File.ReadAllTextAsync(manifestPath), ComposeExecutorJsonContext.Default.ComposeBackupManifest);
        Assert.NotNull(manifest);
        Assert.Null(await controller.ApplyDumpAsync(manifest, CancellationToken.None));

        var second = await controller.TakeBackupAsync(Digest('b'), 140, CancellationToken.None);
        Assert.Null(second.Failure);
        Assert.NotEqual(first.BackupId, second.BackupId);
        Assert.Equal(2, docker.DumpPaths.Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain(docker.RestorePaths, path => docker.DumpPaths.Contains(path));
        Assert.Empty(docker.StagedFiles);
        Assert.All(docker.Dumps, args => Assert.Contains("--exclude-table-data=\"ServingData\".operation_secrets", args));
        var invalidation = new RestoreCredentialCommands("ServingData");
        Assert.Equal([invalidation.DeleteSql, invalidation.CountSql], docker.Invalidations);
        await AssertRestoredImageHeldAsync(options, docker, first.BackupId!);
        docker.RemainingSecrets = "1";
        var retained = await controller.ApplyDumpAsync(manifest, CancellationToken.None);
        Assert.Equal(PreMigrationRestoreCodes.RestoreIncomplete, retained?.Code);
        docker.RefuseInvalidation = true;
        var failure = await controller.ApplyDumpAsync(manifest, CancellationToken.None);
        Assert.Equal(PreMigrationRestoreCodes.RestoreIncomplete, failure?.Code);
    }

    private static async Task AssertRestoredImageHeldAsync(
        ComposeExecutorOptions options, StagingDocker docker, string backupId)
    {
        Assert.Equal(backupId, await File.ReadAllTextAsync(Path.Join(options.BackupDirectory, "restore-pending")));
        using var restarted = new ComposeProjectController(options, docker);
        Assert.Equal(PreMigrationRestoreCodes.RestoreIncomplete,
            (await restarted.StartImageAsync(Digest('b'), CancellationToken.None))?.Code);
        File.Delete(Path.Join(options.BackupDirectory, "restore-pending"));
        Assert.Equal(PreMigrationRestoreCodes.RestoreIncomplete,
            (await restarted.StartImageAsync(Digest('b'), CancellationToken.None))?.Code);
        var expiryFence = Path.Join(options.BackupDirectory, "attachment-issuance-stopped");
        Assert.True(File.Exists(expiryFence));
        File.SetLastWriteTimeUtc(expiryFence, DateTime.UtcNow.AddMinutes(-6));
        Assert.Null(await restarted.StartImageAsync(Digest('b'), CancellationToken.None));
    }

    // Models a sticky Postgres temporary directory: a dump copied by the executor has a
    // different owner, so a later pg_dump cannot overwrite it even when run as root.
    private sealed class StagingDocker : IDockerComposeProcess
    {
        public Dictionary<string, string> StagedFiles { get; } = new(StringComparer.Ordinal);
        public List<string> DumpPaths { get; } = [];
        public List<string[]> Dumps { get; } = [];
        public List<string> Invalidations { get; } = [];
        public string RemainingSecrets { get; set; } = "0";
        public bool RefuseInvalidation { get; set; }
        public List<string> RestorePaths { get; } = [];

        public async Task<DockerProcessResult> RunAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var args = arguments.ToArray();
            if (Array.IndexOf(args, "pg_dump") >= 0)
            {
                var remote = args[Array.LastIndexOf(args, "-f") + 1];
                Dumps.Add(args);
                DumpPaths.Add(remote);
                if (StagedFiles.TryGetValue(remote, out var owner) && owner != "postgres-container")
                    return new DockerProcessResult(1, string.Empty, "permission denied");
                StagedFiles[remote] = "postgres-container";
            }
            else if (Array.IndexOf(args, "cp") is var cp && cp >= 0)
            {
                var source = args[cp + 1];
                var destination = args[cp + 2];
                if (source.StartsWith("postgres:", StringComparison.Ordinal))
                    await File.WriteAllTextAsync(destination, "backup", cancellationToken);
                else
                {
                    var remote = destination["postgres:".Length..];
                    RestorePaths.Add(remote);
                    StagedFiles[remote] = "executor";
                }
            }
            else if (Array.IndexOf(args, "psql") >= 0)
            {
                Invalidations.Add(args[^1]);
                if (RefuseInvalidation)
                    return new DockerProcessResult(1, string.Empty, "invalidation failed");
                if (args[^1].StartsWith("SELECT", StringComparison.Ordinal))
                    return new DockerProcessResult(0, RemainingSecrets, string.Empty);
            }
            else if (Array.IndexOf(args, "rm") is var rm && rm >= 0)
                StagedFiles.Remove(args[^1]);
            return new DockerProcessResult(0, string.Empty, string.Empty);
        }
    }

    [UnitTest]
    public async Task ChecksumMismatch_DoesNotCallDocker()
    {
        var root = Path.Combine(Path.GetTempPath(), "honua-compose-unit", Guid.NewGuid().ToString("N"));
        var release = Digest('a');
        var prior = Digest('b');
        var options = ValidOptions(root, release);
        var backupId = "backup-" + new string('c', 32);
        var directory = Path.Combine(options.BackupDirectory, backupId);
        Directory.CreateDirectory(directory);
        var dump = Path.Combine(directory, ComposeExecutorProtocol.DumpFileName);
        await File.WriteAllTextAsync(dump, "not-the-hashed-bytes");
        var manifest = new ComposeBackupManifest
        {
            BackupId = backupId,
            Project = options.ProjectName,
            Service = options.ServiceName,
            Image = prior,
            SchemaVersion = 141,
            Sha256 = new string('d', 64),
            CreatedAt = DateTimeOffset.UtcNow,
            DumpFile = ComposeExecutorProtocol.DumpFileName
        };
        await File.WriteAllTextAsync(
            Path.Combine(directory, "manifest.json"),
            System.Text.Json.JsonSerializer.Serialize(manifest, ComposeExecutorJsonContext.Default.ComposeBackupManifest));

        var docker = new RecordingDocker();
        using var controller = new ComposeProjectController(options, docker);
        var response = await controller.ExecuteAsync(new ComposeExecutorRequest
        {
            Op = "rollback",
            Image = prior,
            BackupId = backupId,
            RequestId = "checksum"
        });

        Assert.Empty(docker.Argv);
        Assert.False(response.Ok);
        Assert.False(response.ReadbackComplete);
        Assert.Equal(PreMigrationRestoreCodes.BackupChecksumMismatch, response.Code);
    }

    [UnitTest]
    public async Task Rollback_NewerIncompleteBackupForAnotherImage_DoesNotMaskMatchingBackup()
    {
        var root = Path.Combine(Path.GetTempPath(), "honua-compose-unit", Guid.NewGuid().ToString("N"));
        var prior = Digest('b');
        var options = ValidOptions(root, Digest('a'));
        var older = "backup-" + new string('d', 32);
        var newer = "backup-" + new string('e', 32);
        var bytes = System.Text.Encoding.UTF8.GetBytes("backup data");
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        foreach (var (id, image, created) in new[]
        {
            (older, prior, DateTimeOffset.UtcNow.AddMinutes(-1)),
            (newer, Digest('c'), DateTimeOffset.UtcNow)
        })
        {
            var directory = Path.Combine(options.BackupDirectory, id);
            Directory.CreateDirectory(directory);
            var manifest = new ComposeBackupManifest
            {
                BackupId = id,
                Project = options.ProjectName,
                Service = options.ServiceName,
                Image = image,
                SchemaVersion = 140,
                Sha256 = hash,
                CreatedAt = created,
                DumpFile = ComposeExecutorProtocol.DumpFileName
            };
            await File.WriteAllTextAsync(Path.Combine(directory, "manifest.json"),
                System.Text.Json.JsonSerializer.Serialize(manifest, ComposeExecutorJsonContext.Default.ComposeBackupManifest));
            if (id == older) await File.WriteAllBytesAsync(Path.Combine(directory, ComposeExecutorProtocol.DumpFileName), bytes);
        }
        var docker = new RecordingDocker();
        using var controller = new ComposeProjectController(options, docker);
        var response = await controller.ExecuteAsync(new ComposeExecutorRequest { Op = "rollback", Image = prior });
        Assert.Equal(ComposeExecutorCodes.ReadbackIncomplete, response.Code);
        Assert.NotEmpty(docker.Argv);
    }

    [UnitTest]
    public async Task Plan_BlocksScopeImageAndConfig_BeforeCallingTheExecutor()
    {
        var client = new RecordingClient();
        var backend = Backend(client, Digest('a'), socketPath: "/tmp/honua-compose-unit.sock");

        var scope = await backend.PlanAsync(Spec(Digest('a'), new Dictionary<string, string> { ["compose.project"] = "other" }));
        var image = await backend.PlanAsync(Spec("honua:latest", new Dictionary<string, string>()));
        var config = await backend.PlanAsync(Spec(Digest('a'), new Dictionary<string, string> { ["telemetry.healthz.url"] = "http://127.0.0.1/healthz" }));
        var unconfigured = Backend(client, releaseImage: string.Empty, socketPath: string.Empty);
        var missing = await unconfigured.PlanAsync(Spec(Digest('a'), new Dictionary<string, string>()));

        Assert.Contains(ComposeExecutorCodes.ScopeViolation, scope.BlockingReasons);
        Assert.Contains(ComposeExecutorCodes.ImageNotImmutable, image.BlockingReasons);
        Assert.Contains(ComposeExecutorCodes.ConfigUnsupported, config.BlockingReasons);
        Assert.Contains(ComposeExecutorCodes.ExecutorUnconfigured, missing.BlockingReasons);
        Assert.Empty(client.Ops);
    }

    [UnitTest]
    public async Task Rollback_WhenServingHealthIsUnavailable_StillReachesRecoveryExecutor()
    {
        var prior = Digest('b');
        var client = new RecordingClient { Response = Ready(prior) };
        var backend = Backend(client, Digest('a'), "/tmp/honua-compose-unit.sock");
        var plan = await backend.PlanAsync(Spec(prior, new Dictionary<string, string>()));
        Assert.Empty(plan.BlockingReasons);
        Assert.Empty(client.Ops);
        var result = await backend.StartAsync(Operation(prior, "approver"));
        Assert.Equal(WorkflowOperationStatus.Reconciling, result.Status);
        Assert.Equal(["rollback"], client.Ops);
    }

    [UnitTest]
    public async Task Observe_UnhealthyCandidateDuringProtection_RecommendsRollback()
    {
        var release = Digest('a');
        var client = new RecordingClient { Response = new ComposeExecutorResponse { Ok = false, Code = ComposeExecutorCodes.ReadbackIncomplete } };
        var backend = Backend(client, release, "/tmp/honua-compose-unit.sock");
        var operation = Operation(release, "approver");
        operation = operation with
        {
            Status = WorkflowOperationStatus.Reconciling,
            Deploy = operation.Deploy! with
            {
                Protection = new DeployProtectionState
                {
                    PreviousRevision = Digest('b'),
                    CandidateRevision = release,
                    FirstExposureAt = DateTimeOffset.UtcNow,
                    ObservationDeadline = DateTimeOffset.UtcNow.AddMinutes(10),
                    PolicyDigest = "test-policy"
                }
            }
        };
        var observation = await backend.ObserveAsync(operation);
        Assert.Equal(WorkflowOperationStatus.Failed, observation.Status);
        Assert.True(observation.RollbackRecommended);
    }

    [UnitTest]
    public async Task Observe_UnhealthyExposedCandidateBeforeProtection_RecommendsRollback()
    {
        var release = Digest('a');
        var client = new RecordingClient { Response = new ComposeExecutorResponse { Ok = false, Code = ComposeExecutorCodes.ReadbackIncomplete } };
        var backend = Backend(client, release, "/tmp/honua-compose-unit.sock");
        var operation = Operation(release, "approver");
        operation = operation with { Status = WorkflowOperationStatus.Reconciling, Deploy = operation.Deploy! with { TrafficExposedAt = DateTimeOffset.UtcNow } };
        var observation = await backend.ObserveAsync(operation);
        Assert.Equal(WorkflowOperationStatus.Failed, observation.Status);
        Assert.True(observation.RollbackRecommended);
    }

    [UnitTest]
    public async Task Observe_InterruptedCutoverWithPriorCheckpoint_RecommendsRollback()
    {
        var release = Digest('a');
        var client = new RecordingClient { Response = new ComposeExecutorResponse { Ok = false, Code = ComposeExecutorCodes.ReadbackIncomplete } };
        var observation = await Backend(client, release, "/tmp/honua-compose-unit.sock").ObserveAsync(Operation(release, "approver"));
        Assert.Equal(WorkflowOperationStatus.Failed, observation.Status);
        Assert.True(observation.RollbackRecommended);
    }

    [UnitTest]
    public async Task StartWithoutApproval_DoesNotConverge()
    {
        var client = new RecordingClient { Response = Ready(Digest('a')) };
        var backend = Backend(client, Digest('a'), "/tmp/honua-compose-unit.sock");
        var result = await backend.StartAsync(Operation(Digest('a'), approvedBy: null));

        Assert.Equal(WorkflowOperationStatus.Failed, result.Status);
        Assert.Equal(ComposeExecutorCodes.ApprovalRequired, result.Message);
        Assert.Empty(client.Ops);
    }

    [UnitTest]
    public async Task FailedCutoverWithBackup_EntersRecoveryWithPriorRevision()
    {
        var release = Digest('a');
        var prior = Digest('b');
        var client = Substitute.For<IComposeExecutorClient>();
        client.ExecuteAsync(Arg.Is<ComposeExecutorRequest>(request => request.Op == "status"), Arg.Any<CancellationToken>())
            .Returns(Ready(prior));
        client.ExecuteAsync(Arg.Is<ComposeExecutorRequest>(request => request.Op == "converge"), Arg.Any<CancellationToken>())
            .Returns(new ComposeExecutorResponse { Ok = false, BackupId = "backup-" + new string('c', 32), Code = ComposeExecutorCodes.ReadbackIncomplete });
        var result = await Backend(client, release, "/tmp/honua-compose-unit.sock").StartAsync(Operation(release, "approver"));
        Assert.Equal(WorkflowOperationStatus.Reconciling, result.Status);
        Assert.Equal(prior, result.ObservedRevision);
    }

    [UnitTest]
    public async Task MissingAudit_DoesNotBecomeSuccessOrTriggerAutomaticRecovery()
    {
        var release = Digest('a');
        var prior = Digest('b');
        var client = Substitute.For<IComposeExecutorClient>();
        client.ExecuteAsync(Arg.Is<ComposeExecutorRequest>(request => request.Op == "status" && !request.RequireAudit), Arg.Any<CancellationToken>())
            .Returns(Ready(prior));
        client.ExecuteAsync(Arg.Is<ComposeExecutorRequest>(request => request.Op == "converge" || request.RequireAudit), Arg.Any<CancellationToken>())
            .Returns(new ComposeExecutorResponse { Ok = false, BackupId = "backup-" + new string('c', 32), Code = ComposeExecutorCodes.AuditUnrecorded });
        var backend = Backend(client, release, "/tmp/honua-compose-unit.sock");
        var submission = await backend.StartAsync(Operation(release, "approver"));
        Assert.Equal(WorkflowOperationStatus.Failed, submission.Status);
        var observation = await backend.ObserveAsync(Operation(release, "approver"));
        Assert.Equal(WorkflowOperationStatus.Failed, observation.Status);
        Assert.False(observation.RollbackRecommended);
    }

    [UnitTest]
    public async Task SocketClient_InternalTimeoutIsTransportFailure_CallerCancellationIsPreserved()
    {
        var path = Path.Combine(Path.GetTempPath(), "honua-sock-" + Guid.NewGuid().ToString("N"));
        using var listener = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix,
            System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        listener.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(path));
        listener.Listen(2);
        try
        {
            var options = Options.Create(new ComposeExecutorOptions { SocketPath = path });
            var client = new ComposeSocketClient(options, NullLogger<ComposeSocketClient>.Instance)
            {
                Timeout = TimeSpan.FromMilliseconds(150)
            };
            var request = new ComposeExecutorRequest { Op = "status" };
            var timedOut = client.ExecuteAsync(request, CancellationToken.None);
            using var first = await listener.AcceptAsync();
            await Assert.ThrowsAsync<IOException>(() => timedOut);
            using var caller = new CancellationTokenSource();
            var cancellationClient = new ComposeSocketClient(options, NullLogger<ComposeSocketClient>.Instance);
            var cancelled = cancellationClient.ExecuteAsync(request, caller.Token);
            using var second = await listener.AcceptAsync();
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [UnitTest]
    public async Task LostConvergeResponse_RemainsReconcilableWithPriorRevision()
    {
        var release = Digest('a');
        var prior = Digest('b');
        var client = Substitute.For<IComposeExecutorClient>();
        client.ExecuteAsync(Arg.Is<ComposeExecutorRequest>(request => request.Op == "status"), Arg.Any<CancellationToken>())
            .Returns(Ready(prior));
        client.ExecuteAsync(Arg.Is<ComposeExecutorRequest>(request => request.Op == "converge"), Arg.Any<CancellationToken>())
            .Returns<Task<ComposeExecutorResponse>>(_ => throw new IOException("response lost"));
        var result = await Backend(client, release, "/tmp/honua-compose-unit.sock").StartAsync(Operation(release, "approver"));
        Assert.Equal(WorkflowOperationStatus.Reconciling, result.Status);
        Assert.Equal(prior, result.ObservedRevision);
    }

    [UnitTest]
    public async Task SamePrincipalSubmit_ThrowsBeforeConverge_AndADifferentPrincipalConverges()
    {
        var release = Digest('a');
        var prior = Digest('b');
        var client = new RecordingClient { Response = Ready(prior) };
        using var host = new OperationHumanApprovalTestHost();
        var requester = await host.CreateHumanAsync("requester");
        var approver = await host.CreateHumanAsync("approver");
        var compose = ComposeServiceRequiringApproval(client, release, host);

        var created = await compose.Service.CreateAsync(
            "compose-local", release, prior, "agent", "converge", "compose-unit-create", "corr",
            OperationPriority.Normal, submitImmediately: true, parameterOverrides: null, principal: requester.Principal);

        Assert.NotNull(created);
        Assert.Equal(WorkflowOperationStatus.AwaitingApproval, created.Status);
        Assert.Equal(["status"], client.Ops);

        var same = await Assert.ThrowsAsync<ResourceConflictException>(() => SubmitReviewedAsync(compose, requester, created.OperationId));
        Assert.Contains("Separation of duties", same.Message, StringComparison.Ordinal);
        Assert.Equal(["status"], client.Ops);

        var submitted = await SubmitReviewedAsync(compose, approver, created.OperationId);
        Assert.NotNull(submitted);
        Assert.Equal(WorkflowOperationStatus.Reconciling, submitted.Status);
        Assert.Equal(prior, submitted.Deploy!.CurrentRevision);
        Assert.Equal(["status", "status", "converge"], client.Ops);
    }

    private static ReviewedCompose ComposeServiceRequiringApproval(
        RecordingClient client, string release, OperationHumanApprovalTestHost host)
    {
        var store = new MemoryWorkflows();
        var targets = new MemoryTargets(new DeployTargetDefinition
        {
            TargetId = "compose-local",
            TargetKind = DeployTargetKind.LocalCompose,
            Backend = ComposeDeployBackend.AdapterBackendName,
            Environment = "local",
            TargetName = "honua",
            ArtifactReference = release,
            RequiresApproval = true
        });
        var service = new DeployWorkflowService(
            targets,
            [store],
            [Backend(client, release, "/tmp/honua-compose-unit.sock")],
            new NotRequiredApproval(),
            NullLogger<DeployWorkflowService>.Instance,
            humanApprovalAuthority: host.Authority);
        return new ReviewedCompose(service, host, store);
    }

    // Each submission carries the submitting person's own current review of the plan.
    private static async Task<WorkflowOperationRecord?> SubmitReviewedAsync(
        ReviewedCompose compose, ApprovalTestHuman human, string operationId)
    {
        var operation = (await compose.Store.GetAsync(operationId))!;
        compose.Host.DeployReviewRequest(human, operation, "submit");
        var review = await compose.Host.Authority.OpenDeployReviewAsync(operation, "submit", compose.Host.Context);
        compose.Host.DeployApproveRequest(human, operation, "submit", review);
        return await compose.Service.SubmitAsync(
            operationId, OperationHumanApprovalTestHost.Approval(human).ApprovedBy, "reviewed", CancellationToken.None);
    }

    private sealed record ReviewedCompose(DeployWorkflowService Service, OperationHumanApprovalTestHost Host, MemoryWorkflows Store);

    [UnitTest]
    public async Task ApprovedProposal_WithoutTargetApprovalFlag_PreservesApprover()
    {
        var release = Digest('a');
        var prior = Digest('b');
        var client = new RecordingClient { Response = Ready(prior) };
        var store = new MemoryWorkflows();
        var payload = new DeployExecutionPayload { TargetId = "compose-local", DesiredRevision = release, CurrentRevision = prior };
        using var human = new OperationHumanApprovalTestHost();
        var proposal = await DeployHumanApprovalReplayTests.CreateApprovedProposalAsync(human, false, payload);
        var proposals = Substitute.For<IOperationProposalStore>();
        proposals.GetAsync(proposal.ProposalId, Arg.Any<CancellationToken>()).Returns(proposal);
        var service = new DeployWorkflowService(new MemoryTargets(new DeployTargetDefinition
        {
            TargetId = "compose-local",
            TargetKind = DeployTargetKind.LocalCompose,
            Backend = ComposeDeployBackend.AdapterBackendName,
            Environment = "local",
            TargetName = "honua",
            ArtifactReference = release,
            RequiresApproval = false
        }), [store], [Backend(client, release, "/tmp/compose-test.sock")],
            new NotRequiredApproval(), NullLogger<DeployWorkflowService>.Instance, proposalStore: proposals);
        var executor = new DeployOperationExecutor(service);
        var request = DeployHumanApprovalReplayTests.CreateExecutionRequest(proposal) with
        {
            IdempotencyKey = "compose-immediate-approval",
            ExecutionPayload = payload.Serialize()
        };
        var id = await executor.ExecuteAsync(request, payload.Serialize());
        var workflow = await service.GetAsync(id!);
        Assert.Equal(WorkflowOperationStatus.Reconciling, workflow!.Status);
        Assert.Equal(proposal.ResolvedBy, workflow.Audit.ApprovedBy);
        Assert.Contains("converge", client.Ops);
    }

    [UnitTest]
    public async Task ApplyConfig_AndRestartScope_FailBeforeTheExecutor()
    {
        var client = new RecordingClient { Response = Ready(Digest('a')) };
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IComposeExecutorClient>(client);
        using var provider = services.BuildServiceProvider();
        var applier = new OpsActionAdminConfigChangeApplier(
            provider.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            NullLogger<OpsActionAdminConfigChangeApplier>.Instance);

        var config = await Assert.ThrowsAsync<OpsActionException>(() =>
            applier.ApplyAsync("{\"action\":\"compose.apply_config\"}"));
        var scope = await Assert.ThrowsAsync<OpsActionException>(() =>
            applier.ApplyAsync("{\"action\":\"compose.restart_service\",\"target\":\"other\"}"));
        var parameters = await Assert.ThrowsAsync<OpsActionException>(() =>
            applier.ApplyAsync("{\"action\":\"compose.restart_service\",\"params\":{\"image\":\"sha256:abc\"}}"));

        Assert.Equal(ComposeExecutorCodes.ConfigUnsupported, config.Message);
        Assert.Equal(ComposeExecutorCodes.ScopeViolation, scope.Message);
        Assert.Equal(ComposeExecutorCodes.ConfigUnsupported, parameters.Message);
        Assert.Empty(client.Ops);
    }

    [UnitTest]
    public void QualifiedJournalNames_AndContractMigrations_RequireRestore()
    {
        const string incompatible = "Honua.Server.Migrations.142_CreateAiFinancialAccounting.sql";
        const string contract = "Honua.Server.Migrations.143_Narrow.sql";
        const string expand = "Honua.Server.Migrations.140_CreateAiExecutionAdmission.sql";
        const string newerExpand = "Honua.Server.Migrations.144_Expand.sql";

        Assert.Equal(142, MigrationReaderCompatibility.ReadSchemaNumber(incompatible));
        Assert.Null(ComposeReaderGate.SchemaVersion(["not-a-migration"]));
        Assert.Equal(142, ComposeReaderGate.SchemaVersion([incompatible, "Honua.Server.Migrations.141_Expand.sql"]));

        Assert.True(ComposeReaderGate.Assess(
            [incompatible],
            [new ComposeCompatibilityRow(incompatible, 1, MigrationReaderCompatibilityClassification.ReaderIncompatible, 142)],
            141).Required);
        Assert.True(ComposeReaderGate.Assess(
            [contract],
            [new ComposeCompatibilityRow(contract, 1, MigrationReaderCompatibilityClassification.Contract, 0)],
            141).Required);


        Assert.True(ComposeReaderGate.Assess(["unrecognized"], [], 141).Required);
        Assert.True(ComposeReaderGate.Assess(
            [newerExpand], [new ComposeCompatibilityRow(newerExpand, 99, "expand", 0)], 141).Required);
        Assert.Equal(RestoreDecisionKind.Refuse, ReaderIncompatibleRestorePolicy.Decide(new RestoreAssessment
        {
            CompatibilityKnown = true,
            PriorImageMaxSchema = null,
            Applied = ComposeReaderGate.Applied([expand], [new ComposeCompatibilityRow(expand, 1, "expand", 0)]),
            InPlaceDatabase = true
        }).Kind);

        var shipped = ComposeReaderGate.Assess(
            [expand],
            [new ComposeCompatibilityRow(expand, 1, MigrationReaderCompatibilityClassification.Expand, 0)],
            141);
        Assert.False(shipped.Required);
        Assert.Empty(shipped.ExpandScriptsToVerify);

        var ahead = ComposeReaderGate.Assess(
            [newerExpand],
            [new ComposeCompatibilityRow(newerExpand, 1, MigrationReaderCompatibilityClassification.Expand, 0)],
            141);
        Assert.False(ahead.Required);
        Assert.Equal([newerExpand], ahead.ExpandScriptsToVerify);

    }

    [UnitTest]
    public async Task ConfiguredComposeFiles_ArePassedInOrderBeforeTheImageOverride()
    {
        var root = Path.Combine(Path.GetTempPath(), "honua-compose-unit", Guid.NewGuid().ToString("N"));
        var options = ValidOptions(root, Digest('a'));
        var overlay = Path.Combine(options.ProjectDirectory, "compose.executor.yaml");
        var imageOverride = Path.Combine(options.ProjectDirectory, ComposeExecutorProtocol.OverrideFileName);
        await File.WriteAllTextAsync(overlay, "services: {}\n");
        await File.WriteAllTextAsync(imageOverride, "services: {}\n");
        options.ComposeFiles = ["compose.yaml", "compose.executor.yaml"];

        var docker = new RecordingDocker();
        using var controller = new ComposeProjectController(options, docker);
        await controller.ExecuteAsync(new ComposeExecutorRequest { Op = "status", RequestId = "files" });

        Assert.NotEmpty(docker.Argv);
        var files = new List<string>();
        var args = docker.Argv[0];
        for (var index = 0; index < args.Length - 1; index++)
        {
            if (args[index] == "-f")
            {
                files.Add(Path.GetFullPath(args[index + 1]));
            }
        }

        Assert.Equal(
            [
                Path.GetFullPath(Path.Combine(options.ProjectDirectory, "compose.yaml")),
                Path.GetFullPath(overlay),
                Path.GetFullPath(imageOverride)
            ],
            files);
    }

    [UnitTest]
    public async Task LocalComposeRollback_PreservesTheSealedBackupAndRejectsAnIdempotencyChange()
    {
        var release = Digest('a');
        var prior = Digest('b');
        var backup = "backup-" + new string('c', 32);
        var client = new RecordingClient { Response = Ready(prior) };
        var store = new MemoryWorkflows();
        var payload = new DeployExecutionPayload
        {
            TargetId = "compose-local",
            DesiredRevision = prior,
            CurrentRevision = release,
            Rollback = true,
            BackupId = backup
        };
        using var human = new OperationHumanApprovalTestHost();
        var proposal = await DeployHumanApprovalReplayTests.CreateApprovedProposalAsync(human, false, payload);
        var proposals = Substitute.For<IOperationProposalStore>();
        proposals.GetAsync(proposal.ProposalId, Arg.Any<CancellationToken>()).Returns(proposal);
        var service = new DeployWorkflowService(
            new MemoryTargets(new DeployTargetDefinition
            {
                TargetId = "compose-local",
                TargetKind = DeployTargetKind.LocalCompose,
                Backend = ComposeDeployBackend.AdapterBackendName,
                Environment = "local",
                TargetName = "honua",
                ArtifactReference = release,
                RequiresApproval = true
            }),
            [store], [Backend(client, release, "/tmp/compose-test.sock")],
            new NotRequiredApproval(), NullLogger<DeployWorkflowService>.Instance, proposalStore: proposals);
        var executor = new DeployOperationExecutor(service);
        var request = DeployHumanApprovalReplayTests.CreateExecutionRequest(proposal) with
        {
            IdempotencyKey = "compose-sealed-backup",
            ExecutionPayload = payload.Serialize()
        };
        var plan = await executor.PlanAsync(request);
        Assert.NotNull(plan);
        Assert.Empty(plan.BlockingReasons);
        Assert.Contains(plan.Diff, line => line.Contains(backup, StringComparison.Ordinal));
        Assert.Contains(plan.DryRun, line => line.Contains(backup, StringComparison.Ordinal));
        var id = await executor.ExecuteAsync(request, payload.Serialize());
        Assert.NotNull(id);
        var operation = await service.GetAsync(id);
        Assert.Equal(backup, operation!.Deploy!.PreMigrationBackupId);
        Assert.Equal(backup, client.Requests.Single(value => value.Op == "rollback").BackupId);

        await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync(
            request, (payload with { BackupId = "backup-" + new string('d', 32) }).Serialize()));
        Assert.Single(client.Requests, value => value.Op == "rollback");
    }

    private static ComposeExecutorOptions ValidOptions(string root, string release)
    {
        var project = Path.Combine(root, "project");
        var backup = Path.Combine(root, "backups");
        Directory.CreateDirectory(project);
        Directory.CreateDirectory(backup);
        File.WriteAllText(Path.Combine(project, "compose.yaml"), "services: {}\n");
        return new ComposeExecutorOptions
        {
            ProjectDirectory = project,
            ProjectName = "honua-g44-unit",
            ComposeFile = "compose.yaml",
            BackupDirectory = backup,
            CustomerProbeUrl = "http://127.0.0.1:9/customer",
            HealthProbeUrl = "http://127.0.0.1:9/healthz/ready",
            ReleaseImage = release,
            SocketPath = Path.Combine(root, "executor.sock")
        };
    }

    private static ComposeDeployBackend Backend(IComposeExecutorClient client, string releaseImage, string socketPath)
        => new(
            client,
            Options.Create(new ComposeExecutorOptions
            {
                SocketPath = socketPath,
                ReleaseImage = releaseImage
            }),
            NullLogger<ComposeDeployBackend>.Instance);

    private static DeployOperationSpec Spec(string desired, Dictionary<string, string> parameters)
        => new()
        {
            TargetId = "compose-local",
            TargetKind = DeployTargetKind.LocalCompose,
            Backend = ComposeDeployBackend.AdapterBackendName,
            Environment = "local",
            TargetName = "honua",
            DesiredRevision = desired,
            RequiresApproval = true,
            Parameters = parameters
        };

    private static WorkflowOperationRecord Operation(string desired, string? approvedBy)
        => new()
        {
            OperationId = "op-compose",
            Kind = WorkflowOperationKind.Deploy,
            Status = WorkflowOperationStatus.Submitted,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Audit = new OperationAuditInfo { RequestedBy = "agent", ApprovedBy = approvedBy },
            Deploy = new DeployOperationSpec
            {
                TargetId = "compose-local",
                TargetKind = DeployTargetKind.LocalCompose,
                Backend = ComposeDeployBackend.AdapterBackendName,
                Environment = "local",
                TargetName = "honua",
                CurrentRevision = Digest('b'),
                DesiredRevision = desired
            }
        };

    private static ComposeExecutorResponse Ready(string image)
        => new()
        {
            Ok = true,
            ReadbackComplete = true,
            RunningImage = image,
            SchemaVersion = 141,
            Message = "Readback completed."
        };

    private sealed class RecordingDocker : IDockerComposeProcess
    {
        public List<string[]> Argv { get; } = [];

        public Task<DockerProcessResult> RunAsync(
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            Argv.Add(arguments.ToArray());
            return Task.FromResult(new DockerProcessResult(0, string.Empty, string.Empty));
        }
    }

    private sealed class RecordingClient : IComposeExecutorClient
    {
        public List<string?> Ops { get; } = [];

        public ComposeExecutorResponse Response { get; set; } = new();

        public List<ComposeExecutorRequest> Requests { get; } = [];

        public Task<ComposeExecutorResponse> ExecuteAsync(ComposeExecutorRequest request, CancellationToken cancellationToken)
        {
            Ops.Add(request.Op);
            Requests.Add(request);
            var running = string.Equals(request.Op, "status", StringComparison.Ordinal)
                ? Response.RunningImage
                : request.Image ?? Response.RunningImage;
            return Task.FromResult(Response with { RunningImage = running });
        }
    }

    private sealed class NotRequiredApproval : IOperatorApprovalEvaluator
    {
        public ApprovalRequirement Evaluate(ClaimsPrincipal principal, OperatorAuthorizationRequest request)
            => ApprovalRequirement.NotRequired();
    }

    private sealed class MemoryTargets(DeployTargetDefinition target) : IDeployTargetRegistry
    {
        public Task<IReadOnlyList<DeployTargetDefinition>> ListAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DeployTargetDefinition>>([target]);

        public Task<DeployTargetDefinition?> GetAsync(string targetId, CancellationToken cancellationToken = default)
            => Task.FromResult<DeployTargetDefinition?>(target);
    }

    private sealed class MemoryWorkflows : IWorkflowOperationStore
    {
        private readonly Dictionary<string, WorkflowOperationRecord> _items = new(StringComparer.Ordinal);

        public Task<bool> TryCreateAsync(WorkflowOperationRecord operation, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
            => Task.FromResult(_items.TryAdd(operation.OperationId, operation));

        public Task<WorkflowOperationRecord?> GetAsync(string operationId, CancellationToken cancellationToken = default)
            => Task.FromResult(_items.TryGetValue(operationId, out var item) ? item : null);

        public Task<WorkflowOperationRecord?> GetByMetadataPackageIdAsync(string packageId, CancellationToken cancellationToken = default)
            => Task.FromResult<WorkflowOperationRecord?>(null);

        public Task SetAsync(WorkflowOperationRecord operation, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            _items[operation.OperationId] = operation;
            return Task.CompletedTask;
        }

        public Task<bool> TrySetAsync(WorkflowOperationRecord operation, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            if (!_items.TryGetValue(operation.OperationId, out var current) || current.Version != operation.Version)
            {
                return Task.FromResult(false);
            }

            _items[operation.OperationId] = operation with { Version = operation.Version + 1 };
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<WorkflowOperationRecord>> ListActiveAsync(WorkflowOperationKind? kind = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WorkflowOperationRecord>>(_items.Values.ToArray());

        public Task<bool> TryAcquireLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<bool> RenewLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task ReleaseLeaseAsync(string operationId, string ownerId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
