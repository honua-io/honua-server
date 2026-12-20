// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Ai.AnalysisContent;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Query;
using Honua.Geoprocessing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed class AnalysisContentDiagnosticRedactionTests
{
    [UnitTest]
    [Operation(Operations.JobStatus)]
    public async Task GetJobFailureAsync_WithConnectionStringAndSqlPath_RedactsMessage()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.GetJobAsync("job-leak", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(FailedJob("job-leak", "ERROR: relation \"private_parcels\" does not exist; Host=db.internal;Database=honua;Username=svc_reader"));
        var sut = CreateAnalysisService(jobService, []);

        var failure = await sut.GetJobFailureAsync("job-leak", AnalysisPrincipal(), CancellationToken.None);

        failure.Message.Should().NotContain("db.internal");
        failure.Message.Should().NotContain("private_parcels");
        failure.Message.Should().NotContain("svc_reader");
    }

    [UnitTest]
    [Operation(Operations.JobStatus)]
    public async Task GetJobLogsAsync_WithPathCloudKeyAndSensitiveMetadataKeys_RedactsAndDrops()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.GetJobAsync("job-log-leak", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(FailedJob("job-log-leak", "failed"));
        var logStore = Substitute.For<IExecutionLogStore>();
        logStore.TailAsync("job-log-leak", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ExecutionLogTail
            {
                Items =
                [
                    new ExecutionLogEntry
                    {
                        Timestamp = DateTimeOffset.UtcNow,
                        Level = ExecutionLogLevel.Error,
                        Message = "Failed reading /app/secrets/key.pem with AKIAIOSFODNN7EXAMPLE",
                        Metadata = new Dictionary<string, string>
                        {
                            ["authorization"] = "opaque-header",
                            ["dsn"] = "opaque-dsn",
                            ["host"] = "internal-db",
                            ["stage"] = "prepare"
                        }
                    }
                ],
                TotalCount = 1
            });
        var sut = CreateAnalysisService(jobService, [logStore]);

        var logs = await sut.GetJobLogsAsync("job-log-leak", 50, AnalysisPrincipal(), CancellationToken.None);

        var entry = logs.Entries.Should().ContainSingle().Subject;
        entry.Message.Should().NotContain("/app/secrets/key.pem");
        entry.Message.Should().NotContain("AKIAIOSFODNN7EXAMPLE");
        entry.Metadata.Should().NotContainKey("authorization");
        entry.Metadata.Should().NotContainKey("dsn");
        entry.Metadata.Should().NotContainKey("host");
        entry.Metadata!["stage"].Should().Be("prepare");
    }

    [UnitTest]
    [Operation(Operations.JobStatus)]
    public async Task GetJobLogsAsync_WithBenignUrlBeforeCredentialedUrl_RedactsMessage()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.GetJobAsync("job-multi-url", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(FailedJob("job-multi-url", "failed"));
        var logStore = Substitute.For<IExecutionLogStore>();
        logStore.TailAsync("job-multi-url", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ExecutionLogTail
            {
                Items =
                [
                    new ExecutionLogEntry
                    {
                        Timestamp = DateTimeOffset.UtcNow,
                        Level = ExecutionLogLevel.Error,
                        Message = "See https://docs.example.test then failed on mysql://svc_user:s3cr3t@db.internal:3306/app"
                    }
                ],
                TotalCount = 1
            });
        var sut = CreateAnalysisService(jobService, [logStore]);

        var logs = await sut.GetJobLogsAsync("job-multi-url", 50, AnalysisPrincipal(), CancellationToken.None);

        var entry = logs.Entries.Should().ContainSingle().Subject;
        entry.Message.Should().NotContain("s3cr3t");
        entry.Message.Should().NotContain("svc_user");
        entry.Message.Should().NotContain("db.internal");
    }

    private static ExecutionJobRecord FailedJob(string jobId, string errorMessage) => new()
    {
        OperationId = jobId,
        Status = ExecutionJobStatus.Failed,
        CreatedAt = DateTimeOffset.UnixEpoch,
        UpdatedAt = DateTimeOffset.UnixEpoch,
        ErrorMessage = errorMessage,
        CompletedAt = DateTimeOffset.UtcNow,
        Spec = new ExecutionJobSpec
        {
            TargetKind = BatchComputeTargetKind.KubernetesJob,
            Backend = "test",
            Kind = ExecutionJobKind.Geoprocessing,
            WorkloadName = "gp-test",
            Parameters = new Dictionary<string, string>()
        }
    };

    private static AnalysisContentService CreateAnalysisService(
        IGeoprocessingJobService jobService,
        IEnumerable<IExecutionLogStore> logStores)
        => new(
            new InMemoryAnalysisContentStore(TimeProvider.System),
            Substitute.For<IMetadataV2GraphProvider>(),
            Substitute.For<IQueryProcessor>(),
            new StorageLayerFeatureReaders(Substitute.For<IFeatureReader>()),
            jobService,
            logStores,
            TimeProvider.System,
            NullLogger<AnalysisContentService>.Instance,
            Substitute.For<ILayerAccessAuthorizer>());

    private static ClaimsPrincipal AnalysisPrincipal() => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, "platform-admin"), new Claim(ClaimTypes.Role, "admin")],
        authenticationType: "Test"));
}
