// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Amazon.Batch.Model;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class CustomCodeBatchBoundaryTests
{
    [UnitTest]
    public void CredentialFreeFargateDefinition_AcceptsProviderOnlyExecutionRole()
        => AwsSdkBatchJobClient.ValidateCredentialFreeCustomCodeDefinition(SafeDefinition(), []);

    [UnitTheory]
    [InlineData("task-role")]
    [InlineData("ec2")]
    [InlineData("secret")]
    [InlineData("root")]
    [InlineData("static-key")]
    [InlineData("metadata-uri")]
    [InlineData("volume")]
    public void UnsafeCustomCodeDefinition_IsRejected(string defect)
    {
        var definition = SafeDefinition();
        switch (defect)
        {
            case "task-role": definition.ContainerProperties.JobRoleArn = "arn:aws:iam::123:role/shared"; break;
            case "ec2": definition.PlatformCapabilities = ["EC2"]; break;
            case "secret": definition.ContainerProperties.Secrets = [new Secret { Name = "TOKEN", ValueFrom = "secret" }]; break;
            case "root": definition.ContainerProperties.User = "0"; break;
            case "static-key": definition.ContainerProperties.Environment = [new Amazon.Batch.Model.KeyValuePair { Name = "AWS_SECRET_ACCESS_KEY", Value = "fake" }]; break;
            case "metadata-uri": definition.ContainerProperties.Environment = [new Amazon.Batch.Model.KeyValuePair { Name = "AWS_CONTAINER_CREDENTIALS_FULL_URI", Value = "http://metadata.invalid" }]; break;
            case "volume": definition.ContainerProperties.Volumes = [new Volume { Name = "host" }]; break;
        }
        Assert.Throws<InvalidOperationException>(() => AwsSdkBatchJobClient.ValidateCredentialFreeCustomCodeDefinition(definition, []));
    }

    [UnitTest]
    public void CredentialOverride_IsRejectedEvenForSafeDefinition()
        => Assert.Throws<InvalidOperationException>(() => AwsSdkBatchJobClient.ValidateCredentialFreeCustomCodeDefinition(
            SafeDefinition(), [new AwsBatchEnvironmentOverride("AWS_ACCESS_KEY_ID", "fake")]));

    [UnitTest]
    public async Task Dispatch_RotatesAttemptCapabilityAndPersistsExactDispatchedToken()
    {
        var client = new StubAwsBatchJobClient();
        var issuer = Substitute.For<IScopedJobTokenIssuer>();
        issuer.IssueAsync(Arg.Any<ScopedJobTokenRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => new ScopedJobTokenIssuance("capability-" + call.Arg<ScopedJobTokenRequest>().Attempt, DateTimeOffset.UtcNow.AddHours(1)));
        var backend = new AwsBatchComputeBackend(client, Options.Create(new AwsBatchExecutionOptions()),
            NullLogger<AwsBatchComputeBackend>.Instance, issuer);
        var owner = new CustomCodeOwnerScope("owner", "tenant", [], [], [])
        {
            SubjectId = "sub-owner-42",
            PrincipalName = "Owner Name",
        };
        var job = AwsBatchComputeBackendTests.CreateJob() with { Audit = new OperationAuditInfo { CustomCodeOwnerScope = owner } };
        var prepared = await backend.PrepareSubmissionAsync(job, CancellationToken.None);
        var startDeadline = DateTimeOffset.FromUnixTimeSeconds(long.Parse(prepared!["env.HONUA_JOB_START_DEADLINE"], System.Globalization.CultureInfo.InvariantCulture));
        await AssertIssuedForOwnerAsync(issuer, request => request.ExpiresAt > startDeadline.AddHours(1));
        var firstParameters = job.Spec.Parameters.Concat(prepared!).ToDictionary(pair => pair.Key, pair => pair.Value);
        var first = await backend.StartAsync(job with { Spec = job.Spec with { Parameters = firstParameters } });
        Assert.Equal("1", first.ResolvedParameters!["env.HONUA_JOB_ATTEMPT"]);
        Assert.Equal("capability-1", first.ResolvedParameters["env.HONUA_JOB_TOKEN"]);
        Assert.True(client.LastSubmission!.RequireCredentialFreeCustomCode);
        Assert.Equal(1, client.LastSubmission.RetryAttempts);
        Assert.Contains(client.LastSubmission.EnvironmentOverrides, entry => entry.Name == "HONUA_JOB_ID" && entry.Value == job.OperationId);
        var retryJob = job with { AttemptCount = 1 };
        prepared = await backend.PrepareSubmissionAsync(retryJob, CancellationToken.None);
        var retryParameters = job.Spec.Parameters.Concat(prepared!).ToDictionary(pair => pair.Key, pair => pair.Value);
        var retry = await backend.StartAsync(retryJob with { Spec = job.Spec with { Parameters = retryParameters } });
        Assert.Equal("2", retry.ResolvedParameters!["env.HONUA_JOB_ATTEMPT"]);
        Assert.Equal("capability-2", retry.ResolvedParameters["env.HONUA_JOB_TOKEN"]);
        await issuer.DidNotReceive().RevokeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await backend.OnPreparationCommittedAsync(job with { Spec = job.Spec with { Parameters = firstParameters } },
            retryJob with { Spec = job.Spec with { Parameters = retryParameters } }, CancellationToken.None);
        await issuer.Received(1).RevokeAsync("capability-1", Arg.Any<CancellationToken>());
        await AssertIssuedForOwnerAsync(issuer, request =>
            request.Attempt == 2 && request.JobId == job.OperationId && request.TenantId == "tenant");
    }

    private static Task<ScopedJobTokenIssuance> AssertIssuedForOwnerAsync(
        IScopedJobTokenIssuer issuer,
        Func<ScopedJobTokenRequest, bool> predicate)
        => issuer.Received(1).IssueAsync(Arg.Is<ScopedJobTokenRequest>(request =>
            predicate(request)
            && request.SubjectId == "sub-owner-42"
            && request.PrincipalName == "Owner Name"), Arg.Any<CancellationToken>());

    [UnitTest]
    public async Task Dispatch_ContainerOverrides_CarrySingleUseCodeNotCapability()
    {
        var client = new StubAwsBatchJobClient();
        var issuer = Substitute.For<IScopedJobTokenIssuer>();
        issuer.IssueAsync(Arg.Any<ScopedJobTokenRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ScopedJobTokenIssuance("capability-1", DateTimeOffset.UtcNow.AddHours(1)));
        var backend = new AwsBatchComputeBackend(client, Options.Create(new AwsBatchExecutionOptions()),
            NullLogger<AwsBatchComputeBackend>.Instance, issuer);
        var job = AwsBatchComputeBackendTests.CreateJob() with
        {
            Audit = new OperationAuditInfo { CustomCodeOwnerScope = new CustomCodeOwnerScope("owner", "tenant", [], [], []) }
        };

        var prepared = await backend.PrepareSubmissionAsync(job, CancellationToken.None);
        var parameters = job.Spec.Parameters.Concat(prepared!).ToDictionary(pair => pair.Key, pair => pair.Value);
        var started = await backend.StartAsync(job with { Spec = job.Spec with { Parameters = parameters } });

        var code = prepared![AwsBatchComputeBackend.RedemptionCodeParameter];
        Assert.Matches("^[0-9a-f]{64}$", code);
        Assert.False(started.ResolvedParameters!.ContainsKey(AwsBatchComputeBackend.RedemptionCodeParameter),
            "a post-start provenance merge must never restore a code the job already redeemed");
        Assert.DoesNotContain(client.LastSubmission!.EnvironmentOverrides, entry => entry.Value.Contains("capability-1", StringComparison.Ordinal));
        Assert.DoesNotContain(client.LastSubmission.EnvironmentOverrides, entry => entry.Name == "HONUA_JOB_TOKEN");
        Assert.Contains(client.LastSubmission.EnvironmentOverrides, entry => entry.Name == "HONUA_JOB_REDEMPTION_CODE" && entry.Value == code);
    }

    [UnitTest]
    public async Task Dispatch_PreparationWithoutRedemptionCode_FailsBeforeSubmit()
    {
        var client = new StubAwsBatchJobClient();
        var backend = new AwsBatchComputeBackend(client, Options.Create(new AwsBatchExecutionOptions()),
            NullLogger<AwsBatchComputeBackend>.Instance, Substitute.For<IScopedJobTokenIssuer>());
        var job = AwsBatchComputeBackendTests.CreateJob();
        var parameters = new Dictionary<string, string>(job.Spec.Parameters, StringComparer.Ordinal)
        {
            [AwsBatchComputeBackend.JobTokenParameter] = "capability-1",
            ["env.HONUA_JOB_ID"] = job.OperationId,
            ["env.HONUA_JOB_ATTEMPT"] = "1",
        };
        var legacy = job with
        {
            Audit = new OperationAuditInfo { CustomCodeOwnerScope = new CustomCodeOwnerScope("owner", "tenant", [], [], []) },
            Spec = job.Spec with { Parameters = parameters },
        };

        var result = await backend.StartAsync(legacy);

        Assert.Equal(ExecutionJobStatus.Failed, result.Status);
        Assert.Null(client.LastSubmission);
    }

    [UnitTest]
    public async Task Dispatch_InjectsAdmittedCorrelationAndTraceWithoutClobberingTraceId()
    {
        var client = new StubAwsBatchJobClient();
        var issuer = Substitute.For<IScopedJobTokenIssuer>();
        issuer.IssueAsync(Arg.Any<ScopedJobTokenRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ScopedJobTokenIssuance("capability-1", DateTimeOffset.UtcNow.AddHours(1)));
        var backend = new AwsBatchComputeBackend(client, Options.Create(new AwsBatchExecutionOptions()),
            NullLogger<AwsBatchComputeBackend>.Instance, issuer);
        const string traceId = "4bf92f3577b34da6a3ce929d0e0e4736";
        var traceParent = "00-" + traceId + "-00f067aa0ba902b7-01";
        var job = AwsBatchComputeBackendTests.CreateJob() with
        {
            Audit = new OperationAuditInfo
            {
                CustomCodeOwnerScope = new CustomCodeOwnerScope("owner", "tenant", [], [], []),
                CorrelationId = "corr-admitted",
                TraceParent = traceParent
            }
        };

        var prepared = await backend.PrepareSubmissionAsync(job, CancellationToken.None);
        Assert.NotNull(prepared);
        Assert.Equal("corr-admitted", prepared![JobEventIdentity.CorrelationParameter]);
        Assert.Equal(traceParent, prepared[JobEventIdentity.TraceParentParameter]);
        Assert.Equal(traceId, prepared[JobEventIdentity.TraceIdParameter]);

        var parameters = job.Spec.Parameters.Concat(prepared).ToDictionary(pair => pair.Key, pair => pair.Value);
        var started = await backend.StartAsync(job with { Spec = job.Spec with { Parameters = parameters } });
        Assert.Equal("capability-1", started.ResolvedParameters!["env.HONUA_JOB_TOKEN"]);
        Assert.False(started.ResolvedParameters.ContainsKey(JobEventIdentity.CorrelationParameter));
        Assert.Contains(client.LastSubmission!.EnvironmentOverrides, entry => entry.Name == JobEventIdentity.CorrelationEnvironmentName && entry.Value == "corr-admitted");
        Assert.Contains(client.LastSubmission.EnvironmentOverrides, entry => entry.Name == JobEventIdentity.TraceParentEnvironmentName && entry.Value == traceParent);

        var preserved = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var preset = job with
        {
            Audit = new OperationAuditInfo
            {
                CustomCodeOwnerScope = job.Audit.CustomCodeOwnerScope,
                CorrelationId = "password=hunter2",
                TraceParent = traceParent
            },
            Spec = job.Spec with
            {
                Parameters = new Dictionary<string, string>(job.Spec.Parameters, StringComparer.Ordinal)
                {
                    [JobEventIdentity.TraceIdParameter] = preserved
                }
            }
        };
        var preparedPreset = await backend.PrepareSubmissionAsync(preset, CancellationToken.None);
        Assert.NotNull(preparedPreset);
        Assert.False(preparedPreset!.ContainsKey(JobEventIdentity.CorrelationParameter));
        Assert.False(preparedPreset.ContainsKey(JobEventIdentity.TraceIdParameter));
        Assert.Equal(traceParent, preparedPreset[JobEventIdentity.TraceParentParameter]);
        Assert.Equal(preserved, preset.Spec.Parameters[JobEventIdentity.TraceIdParameter]);
    }

    [UnitTheory]
    [InlineData("RUNNABLE", false)]
    [InlineData("STARTING", true)]
    public async Task ExpiredQueueBudget_CancelsProviderBeforeUserExecution(string status, bool terminate)
    {
        var client = new StubAwsBatchJobClient { NextDescribeResult = new AwsBatchJobState { JobId = "queued-job", Status = status } };
        var backend = new AwsBatchComputeBackend(client, NullLogger<AwsBatchComputeBackend>.Instance);
        var job = AwsBatchComputeBackendTests.CreateJob(providerOperationId: "queued-job");
        job = job with
        {
            Audit = new OperationAuditInfo { CustomCodeOwnerScope = new CustomCodeOwnerScope("owner", "tenant", [], [], []) },
            Spec = job.Spec with { Parameters = new Dictionary<string, string>(job.Spec.Parameters) { ["env.HONUA_JOB_START_DEADLINE"] = "1" } }
        };
        var observed = await backend.ObserveAsync(job);
        Assert.Equal(job.Status, observed.Status);
        Assert.Equal(terminate ? 1 : 0, client.TerminateCallCount);
        Assert.Equal(terminate ? 0 : 1, client.CancelCallCount);
    }

    [UnitTest]
    public async Task ExpiredQueuedDiscovery_UsesOriginalDeadlineAndDoesNotMintReplacement()
    {
        var issuer = Substitute.For<IScopedJobTokenIssuer>();
        var client = new StubAwsBatchJobClient
        {
            NextListJobsResult = [new AwsBatchJobState { JobId = "accepted-before-crash", Status = "RUNNABLE" }]
        };
        var backend = new AwsBatchComputeBackend(client, Options.Create(new AwsBatchExecutionOptions()),
            NullLogger<AwsBatchComputeBackend>.Instance, issuer);
        var job = AwsBatchComputeBackendTests.CreateJob(status: ExecutionJobStatus.Provisioning);
        job = job with
        {
            Audit = new OperationAuditInfo { CustomCodeOwnerScope = new CustomCodeOwnerScope("owner", "tenant", [], [], []) },
            Spec = job.Spec with
            {
                Parameters = new Dictionary<string, string>(job.Spec.Parameters)
                {
                    ["env.HONUA_JOB_START_DEADLINE"] = "1",
                    ["env.HONUA_JOB_ATTEMPT"] = "1"
                }
            }
        };
        var observed = await backend.ObserveAsync(job);
        Assert.Equal(job.Status, observed.Status);
        Assert.Equal("accepted-before-crash", observed.ProviderOperationId);
        Assert.Equal(1, client.CancelCallCount);
        await issuer.DidNotReceive().IssueAsync(Arg.Any<ScopedJobTokenRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [InlineData(1, ExecutionJobStatus.Failed)]
    [InlineData(2, ExecutionJobStatus.Failed)]
    [InlineData(3, ExecutionJobStatus.Queued)]
    [InlineData(137, ExecutionJobStatus.Queued)]
    [InlineData(null, ExecutionJobStatus.Queued)]
    public async Task FailedAttempt_IsRequeuedOnlyWhenTheHarnessDidNotReportTheFailure(
        int? exitCode, ExecutionJobStatus expectedStatus)
    {
        var client = new StubAwsBatchJobClient
        {
            NextDescribeResult = new AwsBatchJobState { JobId = "attempt-1", Status = "FAILED", ExitCode = exitCode }
        };
        var job = OwnerScopedJob(
            AwsBatchComputeBackendTests.CreateJob(providerOperationId: "attempt-1", status: ExecutionJobStatus.Running),
            RuntimeProfiles.CustomCode);

        var stored = await ReconcileAsync(job, client);

        Assert.Equal(expectedStatus, stored.Status);
    }

    [UnitTheory]
    [InlineData(RuntimeProfiles.Native)]
    [InlineData(RuntimeProfiles.Managed)]
    public async Task FailedAttempt_OwnerScopedJobOutsideTheHarnessLane_IsRequeuedOnExitCodeOne(string runtimeProfile)
    {
        var client = new StubAwsBatchJobClient
        {
            NextDescribeResult = new AwsBatchJobState { JobId = "attempt-1", Status = "FAILED", ExitCode = 1 }
        };
        var job = OwnerScopedJob(
            AwsBatchComputeBackendTests.CreateJob(providerOperationId: "attempt-1", status: ExecutionJobStatus.Running),
            runtimeProfile);

        var stored = await ReconcileAsync(job, client);

        Assert.Equal(ExecutionJobStatus.Queued, stored.Status);
    }

    [UnitTest]
    public async Task FailedAttemptDiscoveredByName_WithHarnessReportedFailure_IsNotRequeued()
    {
        var client = new StubAwsBatchJobClient
        {
            NextListJobsResult = [new AwsBatchJobState { JobId = "attempt-1", Status = "FAILED", ExitCode = 1 }]
        };
        var job = OwnerScopedJob(
            AwsBatchComputeBackendTests.CreateJob(status: ExecutionJobStatus.Provisioning),
            RuntimeProfiles.GpuPack);

        var stored = await ReconcileAsync(job, client);

        Assert.Equal(ExecutionJobStatus.Failed, stored.Status);
    }

    private static ExecutionJobRecord OwnerScopedJob(ExecutionJobRecord job, string runtimeProfile) => job with
    {
        AttemptCount = 1,
        Spec = job.Spec with { RuntimeProfile = runtimeProfile },
        Audit = new OperationAuditInfo { CustomCodeOwnerScope = new CustomCodeOwnerScope("owner", "tenant", [], [], []) }
    };

    private static async Task<ExecutionJobRecord> ReconcileAsync(ExecutionJobRecord job, StubAwsBatchJobClient client)
    {
        var store = new InMemoryExecutionJobStore();
        Assert.True(await store.TryCreateAsync(job));
        var reconciler = new ExecutionJobReconciler(
            store,
            [new AwsBatchComputeBackend(client, NullLogger<AwsBatchComputeBackend>.Instance)],
            Substitute.For<IUniversalProgressStore>(),
            NullLogger<ExecutionJobReconciler>.Instance);

        await reconciler.ReconcileExecutionJobAsync(job.OperationId);

        return (await store.GetAsync(job.OperationId))!;
    }

    [UnitTheory]
    [InlineData("-999999999")]
    [InlineData("0")]
    [InlineData("2000000000")]
    public async Task PrepareSubmissionAsync_TimeoutSecondsOutsideRunWindow_RefusesToIssueToken(string rawTimeout)
    {
        var issuer = Substitute.For<IScopedJobTokenIssuer>();
        var backend = CreateCustomCodeBackend(issuer);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => backend.PrepareSubmissionAsync(CustomCodeJobWithTimeout(rawTimeout), CancellationToken.None));

        await issuer.DidNotReceive().IssueAsync(Arg.Any<ScopedJobTokenRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task PrepareSubmissionAsync_TimeoutSecondsWithinRunWindow_TokenCoversRunTime()
    {
        var issuer = Substitute.For<IScopedJobTokenIssuer>();
        ScopedJobTokenRequest? captured = null;
        issuer.IssueAsync(Arg.Do<ScopedJobTokenRequest>(req => captured = req), Arg.Any<CancellationToken>())
            .Returns(new ScopedJobTokenIssuance("capability-1", DateTimeOffset.UtcNow.AddHours(1)));
        var backend = CreateCustomCodeBackend(issuer);

        var prepared = await backend.PrepareSubmissionAsync(CustomCodeJobWithTimeout("7200"), CancellationToken.None);

        var startDeadline = DateTimeOffset.FromUnixTimeSeconds(long.Parse(prepared!["env.HONUA_JOB_START_DEADLINE"], System.Globalization.CultureInfo.InvariantCulture));
        var expectedExpiry = startDeadline.AddSeconds(7200).AddMinutes(5);
        Assert.NotNull(captured);
        Assert.InRange(Math.Abs((captured!.ExpiresAt - expectedExpiry).TotalSeconds), 0, 2);
    }

    private static AwsBatchComputeBackend CreateCustomCodeBackend(IScopedJobTokenIssuer issuer)
        => new(new StubAwsBatchJobClient(), Options.Create(new AwsBatchExecutionOptions()),
            NullLogger<AwsBatchComputeBackend>.Instance, issuer);

    private static ExecutionJobRecord CustomCodeJobWithTimeout(string rawTimeout)
    {
        var job = AwsBatchComputeBackendTests.CreateJob() with
        {
            Audit = new OperationAuditInfo { CustomCodeOwnerScope = new CustomCodeOwnerScope("owner", "tenant", [], [], []) }
        };
        var parameters = new Dictionary<string, string>(job.Spec.Parameters, StringComparer.Ordinal)
        {
            [AwsBatchParameterKeys.TimeoutSeconds] = rawTimeout
        };
        return job with { Spec = job.Spec with { Parameters = parameters } };
    }

    private static JobDefinition SafeDefinition() => new()
    {
        PlatformCapabilities = ["FARGATE"],
        ContainerProperties = new ContainerProperties { User = "1001:1001", ExecutionRoleArn = "arn:aws:iam::123:role/execution" }
    };
}
