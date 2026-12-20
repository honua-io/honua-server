// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Geoprocessing;
using Honua.Geoprocessing.CustomCode;
using Honua.Geoprocessing.ProcessRelease;
using Honua.Geoprocessing.Release;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing;

[SecurityTest]
[Protocol(TestProtocols.GPServer)]
[Operation(Operations.Security)]
public sealed class CustomCodeSubmitTests
{
    private const string ValidSha = "0123456789abcdef0123456789abcdef01234567";
    private const string RepoUrl = "https://github.com/honua-io/example.git";

    private readonly IExecutionJobStore _jobStore = Substitute.For<IExecutionJobStore>().WithTrySet();
    private readonly IJobQueue _jobQueue = Substitute.For<IJobQueue>();
    private readonly IUniversalProgressStore _progressStore = Substitute.For<IUniversalProgressStore>();
    private readonly IJobCancellationNotifier _cancellationNotifier = Substitute.For<IJobCancellationNotifier>();
    private readonly IOperatorAuthorizationEvaluator _authEvaluator = Substitute.For<IOperatorAuthorizationEvaluator>();
    private readonly IOperatorApprovalEvaluator _approvalEvaluator = Substitute.For<IOperatorApprovalEvaluator>();
    private readonly ScopedJobTokenIssuer _issuer = new(new Honua.Infrastructure.Security.InMemorySecurityTokenStore(), NullLogger<ScopedJobTokenIssuer>.Instance);

    public CustomCodeSubmitTests()
    {
        _authEvaluator
            .EvaluateAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(AccessDecision.Allowed()));
        _approvalEvaluator
            .Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>())
            .Returns(ApprovalRequirement.NotRequired());
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData("public")]
    [InlineData(null)]
    public async Task SubmitJob_CustomCode_UsesEffectiveTenantForCallback(string? effectiveTenant)
    {
        var principal = OwnerPrincipal();
        CanonicalSecurityActor.StampRequestBinding(principal, effectiveTenant);
        var issuer = Substitute.For<IScopedJobTokenIssuer>();
        issuer.IssueAsync(Arg.Any<ScopedJobTokenRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ScopedJobTokenIssuance("callback-token", DateTimeOffset.UtcNow.AddHours(1)));
        var job = await CreateService(scopedJobTokenIssuer: issuer)
            .SubmitJobAsync(CustomCodePlan(), null, principal, CustomCodeMetadata());

        job.Audit.SubmitterSecurityContext!.TenantId.Should().Be(effectiveTenant);
        await issuer.Received(1).IssueAsync(
            Arg.Is<ScopedJobTokenRequest>(request => request.TenantId == effectiveTenant),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task SubmitJob_LogicalRelease_RequiresCustomCodePermission()
    {
        DenyCustomCodePermission();
        var sut = CreateService();
        var metadata = new Dictionary<string, string> { [GpProcessReleaseAdmission.ProcessParam] = "buffer-features" };

        var act = () => sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), metadata);

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>();
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public Task SubmitJob_LogicalRelease_PreservesPinnedIdentityAcrossDefaultsAndReplay()
        => VerifyReleaseAdmissionAsync("python");

    [UnitTest]
    public Task SubmitJob_DotnetRelease_UsesRegisteredProjectAndPreservesPinsOnReplay()
        => VerifyReleaseAdmissionAsync("dotnet");

    private async Task VerifyReleaseAdmissionAsync(string runtime)
    {
        var store = new InMemoryGpProcessReleaseStore();
        var v1 = await store.PublishAsync(ReleaseLock("1.0.0", "a", runtime), "operator");
        var v2 = await store.PublishAsync(ReleaseLock("2.0.0", "b", runtime), "operator");
        var environment = new GpProcessReleaseEnvironment
        {
            ServerContractVersion = 1,
            SupportedTargetKinds = ["aws-batch"],
            CustomCodeMayUseKubernetes = false,
            ReadyTargets = new[] { "7", "8" }.Select(revision => new GpProcessBindingTarget
            {
                Kind = "aws-batch",
                Image = v1.Lock.RuntimeImage.Reference,
                JobDefinitionArn = "arn:aws:batch:us-west-2:123456789012:job-definition/buffer:" + revision,
            }).ToArray(),
        };
        static GpProcessBindingActivation Activation(string digest, int version, string revision) => new()
        {
            Process = "buffer-features",
            LockDigest = digest,
            ExpectedBindingVersion = version,
            Operation = "deploy",
            Actor = "operator",
            Targets = [new GpProcessBindingTargetIdentity
            {
                Kind = "aws-batch", JobDefinitionArn = "arn:aws:batch:us-west-2:123456789012:job-definition/buffer:" + revision,
            }],
        };
        (await store.ActivateAsync(Activation(v1.Digest, 0, "7"), environment)).Activated.Should().BeTrue();
        var registry = Substitute.For<IExecutionJobDefinitionRegistry>();
        registry.ListAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            new ExecutionJobDefinition
            {
                WorkloadId = "unrelated", WorkloadName = "Unrelated", Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.AwsBatch, Backend = "aws-batch",
                RuntimeProfile = CustomCodeJobContract.RuntimeProfile, ArtifactReference = "worker:latest",
                Parameters = new Dictionary<string, string>
                {
                    ["batch.queue"] = "wrong-queue",
                    [GeoprocessingProtocolMetadataKeys.GPServerWorkspace] = "wrong-workspace",
                },
            },
            new ExecutionJobDefinition
            {
                WorkloadId = "custom-code", WorkloadName = "Custom code", Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.AwsBatch, Backend = "aws-batch",
                RuntimeProfile = CustomCodeJobContract.RuntimeProfile, ArtifactReference = v1.Lock.RuntimeImage.Reference,
                Parameters = new Dictionary<string, string>
                {
                    ["batch.queue"] = "release-queue",
                    [CustomCodeJobContract.DepsManifestParam] = "samples/gp-local-dev/Tool.csproj",
                    [GeoprocessingProtocolMetadataKeys.GPServerWorkspace] = "release-workspace",
                    ["batch.job_definition_arn"] = "arn:aws:batch:us-west-2:123456789012:job-definition/buffer:7",
                    ["batch.job_definition_arn.s"] = "arn:aws:batch:us-west-2:123456789012:job-definition/wrong:99",
                    [CustomCodeJobContract.GitRefParam] = new string('f', 40),
                },
            },
        });
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeSubmissionResult { Status = ExecutionJobStatus.Provisioning, ProviderOperationId = "provider-job" });
        var sut = CreateService(workloadRegistry: registry, backends: [backend],
            releaseAdmission: new GpProcessReleaseAdmission(store, NullLogger<GpProcessReleaseAdmission>.Instance));
        var metadata = CustomCodeMetadata();
        metadata.Remove(CustomCodeJobContract.RuntimeParam);
        metadata.Remove(CustomCodeJobContract.RepoUrlParam);
        metadata.Remove(CustomCodeJobContract.EntrypointParam);
        metadata.Remove(CustomCodeJobContract.DepsManifestParam);
        metadata[CustomCodeJobContract.GitRefParam] = new string('a', 40);
        metadata[GpProcessReleaseAdmission.ProcessParam] = "buffer-features";

        var queued = await sut.SubmitJobAsync(CustomCodePlan(), "release-replay", OwnerPrincipal(), metadata);
        queued.Spec.Parameters[CustomCodeJobContract.GitRefParam].Should().Be(new string('a', 40));
        queued.Spec.Parameters[GpProcessReleaseAdmission.AwsBatchJobDefinitionParam].Should().EndWith(":7");
        queued.Spec.Parameters.Should().NotContainKey("batch.job_definition_arn.s");
        queued.Spec.Artifact.Should().Be(v1.Lock.RuntimeImage.Reference);
        queued.Spec.Parameters[CustomCodeJobContract.DepsManifestParam].Should().Be(runtime == "dotnet"
            ? "samples/gp-local-dev/Tool.csproj"
            : v1.Lock.DependencyLock.Path);
        queued.Spec.WorkloadId.Should().Be("custom-code");
        queued.Spec.Parameters["batch.queue"].Should().Be("release-queue");
        queued.Spec.Parameters[GeoprocessingProtocolMetadataKeys.GPServerWorkspace].Should().Be("release-workspace");
        _jobStore.GetAsync(queued.OperationId, Arg.Any<CancellationToken>()).Returns(queued);

        (await store.ActivateAsync(Activation(v2.Digest, 1, "8"), environment)).Activated.Should().BeTrue();
        var replay = await sut.SubmitJobAsync(CustomCodePlan(), "release-replay", OwnerPrincipal(), metadata);
        replay.OperationId.Should().Be(queued.OperationId);
        replay.Spec.Parameters[GpProcessReleaseAdmission.ReleaseLockDigestParam].Should().Be(v1.Digest);
        await backend.Received(1).StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>());

        metadata[CustomCodeJobContract.ParamsJsonParam] = "{\"distance\":999}";
        var changedInputs = () => sut.SubmitJobAsync(CustomCodePlan(), "release-replay", OwnerPrincipal(), metadata);
        await changedInputs.Should().ThrowAsync<GeoprocessingIdempotencyConflictException>();

        metadata[GpProcessReleaseAdmission.ProcessParam] = "another-process";
        var conflicting = () => sut.SubmitJobAsync(CustomCodePlan(), "release-replay", OwnerPrincipal(), metadata);
        await conflicting.Should().ThrowAsync<GeoprocessingIdempotencyConflictException>();

        registry.ListAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            new ExecutionJobDefinition
            {
                WorkloadId = "unrelated", WorkloadName = "Unrelated", Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.AwsBatch, Backend = "aws-batch",
                RuntimeProfile = CustomCodeJobContract.RuntimeProfile, ArtifactReference = "worker:latest",
            },
        });
        var refusedIssuer = Substitute.For<IScopedJobTokenIssuer>();
        var unavailable = CreateService(workloadRegistry: registry, backends: [backend],
            releaseAdmission: new GpProcessReleaseAdmission(store, NullLogger<GpProcessReleaseAdmission>.Instance),
            scopedJobTokenIssuer: refusedIssuer);
        var newMetadata = CustomCodeMetadata();
        newMetadata[CustomCodeJobContract.RuntimeParam] = runtime;
        newMetadata[GpProcessReleaseAdmission.ProcessParam] = "buffer-features";
        newMetadata.Remove(CustomCodeJobContract.GitRefParam);
        newMetadata.Remove(CustomCodeJobContract.RepoUrlParam);
        newMetadata.Remove(CustomCodeJobContract.EntrypointParam);
        newMetadata.Remove(CustomCodeJobContract.DepsManifestParam);

        var missingWorker = () => unavailable.SubmitJobAsync(CustomCodePlan(), "missing-worker", OwnerPrincipal(), newMetadata);
        await missingWorker.Should().ThrowAsync<GeoprocessingValidationException>()
            .WithMessage("*pinned image and job-definition revision*");
        await refusedIssuer.DidNotReceive().IssueAsync(Arg.Any<ScopedJobTokenRequest>(), Arg.Any<CancellationToken>());

        if (runtime == "dotnet")
        {
            registry.ListAsync(Arg.Any<CancellationToken>()).Returns(new[]
            {
                new ExecutionJobDefinition
                {
                    WorkloadId = "missing-project", WorkloadName = "Missing project", Kind = ExecutionJobKind.Geoprocessing,
                    TargetKind = BatchComputeTargetKind.AwsBatch, Backend = "aws-batch",
                    RuntimeProfile = CustomCodeJobContract.RuntimeProfile, ArtifactReference = v2.Lock.RuntimeImage.Reference,
                    Parameters = new Dictionary<string, string>
                    {
                        ["batch.job_definition_arn"] = "arn:aws:batch:us-west-2:123456789012:job-definition/buffer:8",
                    },
                },
            });
            var missingProject = () => unavailable.SubmitJobAsync(CustomCodePlan(), "missing-project", OwnerPrincipal(), newMetadata);
            await missingProject.Should().ThrowAsync<GeoprocessingValidationException>().WithMessage("*naming its .csproj*");
            await refusedIssuer.DidNotReceive().IssueAsync(Arg.Any<ScopedJobTokenRequest>(), Arg.Any<CancellationToken>());
        }
    }

    // -----------------------------------------------------------------------
    // git_ref: full 40-hex SHA only
    // -----------------------------------------------------------------------

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_BranchRef_RejectedAtSubmit()
    {
        var sut = CreateService();
        var metadata = CustomCodeMetadata(gitRef: "main");

        var act = async () => await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), metadata);

        await act.Should().ThrowAsync<Exception>()
            .Where(e => e.Message.Contains("40-character commit SHA"));
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_FullSha_Accepted()
    {
        var sut = CreateService();
        var job = await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), CustomCodeMetadata());

        job.Spec.RuntimeProfile.Should().Be(CustomCodeJobContract.RuntimeProfile);
    }

    // -----------------------------------------------------------------------
    // Open policy admin gate
    // -----------------------------------------------------------------------

    [UnitTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_OpenPolicy_NonAdminPrincipal_Forbidden()
    {
        // Open policy accepts any HTTPS repo but must require admin elevation so
        // the widest-policy execution surface is never reachable from a non-admin caller.
        var sut = CreateService(options => options.RepoPolicy = CustomCodeRepoPolicy.Open);

        var act = async () => await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), CustomCodeMetadata());

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>()
            .Where(e => !e.RequiresAuthentication,
                "a non-admin authenticated caller must be forbidden (403), not unauthenticated (401)");
    }

    [UnitTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_OpenPolicy_AdminPrincipal_Allowed()
    {
        // An admin caller should be permitted to submit under the Open policy.
        var sut = CreateService(options => options.RepoPolicy = CustomCodeRepoPolicy.Open);

        var job = await sut.SubmitJobAsync(CustomCodePlan(), null, AdminPrincipal(), CustomCodeMetadata());

        job.Spec.RuntimeProfile.Should().Be(CustomCodeJobContract.RuntimeProfile);
    }

    [UnitTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_OrgAllowlistPolicy_NonAdminPrincipal_AllowedWhenOnList()
    {
        // OrgAllowlist does not require the full admin role that the Open policy
        // demands. A non-admin caller that HOLDS the custom-code authorization
        // (Process.ExecuteCustomCode; granted here by the always-allow evaluator) is
        // accepted, proving the who-gate is not an admin-only over-gate.
        var sut = CreateService(options =>
        {
            options.RepoPolicy = CustomCodeRepoPolicy.OrgAllowlist;
            options.RepoAllowlist = ["github.com"];
        });

        var job = await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), CustomCodeMetadata());

        job.Spec.RuntimeProfile.Should().Be(CustomCodeJobContract.RuntimeProfile);
    }

    // -----------------------------------------------------------------------
    // Custom-code submission requires an elevated, custom-code-specific
    // authorization (Process.ExecuteCustomCode) under EVERY repo policy — not just
    // Open. A baseline Process.Execute caller (which the built-in tool catalog uses)
    // must NOT be able to submit operator-supplied code.
    // -----------------------------------------------------------------------

    [UnitTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_OrgAllowlist_WithoutCustomCodePermission_Forbidden()
    {
        // OrgAllowlist is the default posture. A caller authorized for Process.Execute but
        // NOT for Process.ExecuteCustomCode must be rejected.
        DenyCustomCodePermission();
        var sut = CreateService(options =>
        {
            options.RepoPolicy = CustomCodeRepoPolicy.OrgAllowlist;
            options.RepoAllowlist = ["github.com"];
        });

        var act = async () => await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), CustomCodeMetadata());

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>()
            .Where(e => !e.RequiresAuthentication,
                "an authenticated caller lacking the custom-code permission is forbidden (403), not unauthenticated (401)");
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_SignedOnly_WithoutCustomCodePermission_Forbidden()
    {
        // SignedOnly is the strictest repo policy; the who-gate must apply there too.
        // The authorization denial precedes the signature check, so no verifier is needed.
        DenyCustomCodePermission();
        var sut = CreateService(options =>
        {
            options.RepoPolicy = CustomCodeRepoPolicy.SignedOnly;
            options.RepoAllowlist = ["github.com"];
            options.TrustedSignerKeys = ["ABCD1234"];
        });

        var act = async () => await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), CustomCodeMetadata());

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>()
            .Where(e => !e.RequiresAuthentication);
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_SignedOnly_WithCustomCodePermission_Accepted()
    {
        // The same caller, once authorized for custom code, is accepted under SignedOnly
        // (the always-allow evaluator grants ExecuteCustomCode). Proves the gate accepts an
        // authorized caller rather than blanket-denying every non-admin.
        var verifier = new StubSignatureVerifier(new CommitSignatureResult(IsSignatureValid: true, SignerKeyId: "abcd1234", Detail: null));
        var sut = CreateService(
            options =>
            {
                options.RepoPolicy = CustomCodeRepoPolicy.SignedOnly;
                options.RepoAllowlist = ["github.com"];
                options.TrustedSignerKeys = ["ABCD1234"];
            },
            signatureVerifier: verifier);

        var job = await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), CustomCodeMetadata());

        job.Spec.RuntimeProfile.Should().Be(CustomCodeJobContract.RuntimeProfile);
    }

    [UnitTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_BuiltInTool_WithoutCustomCodePermission_StillSucceeds()
    {
        // The who-gate must not over-gate ordinary geoprocessing: the SAME caller
        // that is denied ExecuteCustomCode can still submit a built-in-tool job, because
        // that only requires the baseline Process.Execute (which remains granted).
        DenyCustomCodePermission();
        var sut = CreateService(options =>
        {
            options.RepoPolicy = CustomCodeRepoPolicy.OrgAllowlist;
            options.RepoAllowlist = ["github.com"];
        });

        // No customcode.* metadata → an ordinary built-in-tool submission.
        var job = await sut.SubmitJobAsync(BuiltInPlan(), null, OwnerPrincipal());

        job.OperationId.Should().NotBeNullOrEmpty();
        job.Spec.RuntimeProfile.Should().NotBe(CustomCodeJobContract.RuntimeProfile);
    }

    // -----------------------------------------------------------------------
    // repo_url: https + allowlist policy
    // -----------------------------------------------------------------------

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_RepoNotOnAllowlist_Rejected()
    {
        var sut = CreateService(options => options.RepoAllowlist = ["git.internal.example"]);
        var metadata = CustomCodeMetadata(repoUrl: "https://evil.example/x.git");

        var act = async () => await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), metadata);

        await act.Should().ThrowAsync<Exception>()
            .Where(e => e.Message.Contains("not on the configured repository allowlist"));
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_NonHttpsRepo_Rejected()
    {
        // Use an admin principal so the Open-policy admin gate is satisfied and
        // the URL scheme check is reached — the non-https rejection must still apply to admins.
        var sut = CreateService(options => options.RepoPolicy = CustomCodeRepoPolicy.Open);
        var metadata = CustomCodeMetadata(repoUrl: "http://github.com/honua-io/example.git");

        var act = async () => await sut.SubmitJobAsync(CustomCodePlan(), null, AdminPrincipal(), metadata);

        await act.Should().ThrowAsync<Exception>()
            .Where(e => e.Message.Contains("https"));
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_RepoUrlWithCredentials_Rejected()
    {
        var sut = CreateService(options => options.RepoPolicy = CustomCodeRepoPolicy.Open);
        var metadata = CustomCodeMetadata(repoUrl: "https://user:token@github.com/honua-io/example.git");

        var act = async () => await sut.SubmitJobAsync(CustomCodePlan(), null, AdminPrincipal(), metadata);

        await act.Should().ThrowAsync<Exception>()
            .Where(e => e.Message.Contains("must not embed credentials"));
    }

    [UnitTheory]
    [InlineData("https://github.com\\honua-io\\example.git")]
    [InlineData("https://github.com/honua-io/exam ple.git")]
    [InlineData("https://github.com/honua-io/exam\tple.git")]
    [InlineData("https://github.com/honua-io/@scope/example.git")]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_RepoUrlWithUnsupportedCharacters_Rejected(string repoUrl)
    {
        var sut = CreateService();

        var act = async () => await sut.SubmitJobAsync(
            CustomCodePlan(), null, OwnerPrincipal(), CustomCodeMetadata(repoUrl: repoUrl));

        await act.Should().ThrowAsync<GeoprocessingValidationException>().WithMessage("*repo_url*");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_WorkerReceivesTheCanonicalValidatedRepoUrl()
    {
        var sut = CreateService(options => options.RepoAllowlist = ["github.com/honua-io"]);
        var metadata = CustomCodeMetadata(repoUrl: "https://GitHub.com:443/other/../honua-io/example.git");

        var job = await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), metadata);

        const string canonical = "https://github.com/honua-io/example.git";
        job.Spec.Parameters[CustomCodeJobContract.RepoUrlParam].Should().Be(canonical);
        job.Spec.Parameters[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.RepoUrlEnvName)].Should().Be(canonical);
    }

    // -----------------------------------------------------------------------
    // declared_scope ⊆ owner
    // -----------------------------------------------------------------------

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_DeclaredScopeExceedsOwner_Rejected()
    {
        var sut = CreateService();
        // Owner can only read 'parcels'; declaring write exceeds reach.
        var metadata = CustomCodeMetadata(
            declaredScope: """[{"serviceId":"parcels","access":"write"}]""");

        var act = async () => await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), metadata);

        await act.Should().ThrowAsync<Exception>()
            .Where(e => e.Message.Contains("exceeds the submitter's permissions"));
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_DeclaredScopeWithinOwner_PinsSnapshot()
    {
        var sut = CreateService();
        var metadata = CustomCodeMetadata(
            declaredScope: """[{"serviceId":"parcels","access":"read"}]""");

        var job = await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), metadata);

        job.Audit.CustomCodeOwnerScope.Should().NotBeNull();
        job.Audit.CustomCodeOwnerScope!.DeclaredScope.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new JobResourceScopeEntry("parcels", null, JobResourceAccess.Read));
    }

    // -----------------------------------------------------------------------
    // token mint + injection
    // -----------------------------------------------------------------------

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_MintsScopedTokenInjectedAsEnv_BoundToJobAndScope()
    {
        var sut = CreateService();
        var metadata = CustomCodeMetadata(
            declaredScope: """[{"serviceId":"parcels","layerId":"lots","access":"write"}]""");

        // Owner can write parcels/lots so the declared write is reachable.
        var job = await sut.SubmitJobAsync(CustomCodePlan(), null, WriterPrincipal(), metadata);

        job.Spec.Parameters.Should().ContainKey(CustomCodeJobContract.JobTokenEnvParam);
        job.Spec.Parameters.Should().ContainKey(CustomCodeJobContract.BaseUrlEnvParam)
            .WhoseValue.Should().Be("https://api.honua.test");
        // Server-set output prefix is present and per-job.
        job.Spec.Parameters.Should().ContainKey(CustomCodeJobContract.OutputPrefixParam)
            .WhoseValue.Should().Contain(job.OperationId);

        // The injected token validates ONLY inside this job's context and carries the
        // declared scope as the frozen grant (ResourceScope = declared_scope).
        var token = job.Spec.Parameters[CustomCodeJobContract.JobTokenEnvParam];
        var validation = await _issuer.ValidateAsync(token, job.OperationId, CancellationToken.None);
        validation.Should().NotBeNull();
        validation!.JobId.Should().Be(job.OperationId);
        validation.Principal.HasClaim("permission", "write:parcels/lots").Should().BeTrue();

        // A different job id must NOT validate the token (job-binding).
        (await _issuer.ValidateAsync(token, "gp-other", CancellationToken.None)).Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_ServerSetsOutputPrefix_RefusingRequestValue()
    {
        var sut = CreateService();

        // The output prefix is server-set: a request that names one is refused...
        var withPrefix = CustomCodeMetadata();
        withPrefix[CustomCodeJobContract.OutputPrefixParam] = "s3://other-bucket/prefix";
        var prefixAct = async () => await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), withPrefix);
        (await prefixAct.Should().ThrowAsync<GeoprocessingValidationException>())
            .Which.Message.Should().Contain(CustomCodeJobContract.OutputPrefixParam);

        // ...as is one that names a container environment pass-through the gate injects itself.
        var withEnv = CustomCodeMetadata();
        withEnv[CustomCodeJobContract.JobTokenEnvParam] = "request-value";
        var envAct = async () => await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), withEnv);
        (await envAct.Should().ThrowAsync<GeoprocessingValidationException>())
            .Which.Message.Should().Contain(CustomCodeJobContract.JobTokenEnvParam);

        // The server-allocated per-job prefix and injected environment still arrive.
        var job = await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), CustomCodeMetadata());
        job.Spec.Parameters[CustomCodeJobContract.OutputPrefixParam].Should().Contain(job.OperationId);
        job.Spec.Parameters.Should().ContainKey(CustomCodeJobContract.JobTokenEnvParam);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_OutputPrefixIsThePerJobBrokerUri()
    {
        var job = await CreateService().SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), CustomCodeMetadata());

        job.Spec.Parameters[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.OutputPrefixEnvName)]
            .Should().Be($"s3://honua-broker/{job.OperationId}", "both worker harnesses require an s3:// output prefix");
    }

    [UnitTheory]
    [InlineData("1", 1)]
    [InlineData("2", 2)]
    [InlineData("10", 3)]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCodeWithoutRegisteredWorkload_RequestedAttemptsLimitTheJobWithinThePlatformMaximum(
        string requestedAttempts, int expectedMaxAttempts)
    {
        var metadata = CustomCodeMetadata();
        metadata[GpResourceProfile.RetryAttemptsRequestKey] = requestedAttempts;

        var job = await CreateService().SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), metadata);

        job.RetryPolicy.Should().NotBeNull();
        job.RetryPolicy!.MaxAttempts.Should().Be(expectedMaxAttempts);
    }

    [UnitTheory]
    [InlineData("1", 1)]
    [InlineData(null, 2)]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCodeWithRegisteredWorkload_RequestedAttemptsWinOverTheWorkloadDefault(
        string? requestedAttempts, int expectedMaxAttempts)
    {
        var workloadRegistry = Substitute.For<IExecutionJobDefinitionRegistry>();
        workloadRegistry.ListAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            new ExecutionJobDefinition
            {
                WorkloadId = "customcode-remote",
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "aws-batch",
                WorkloadName = "Custom-code remote",
                ArtifactReference = "ecr/honua-customcode-py:latest",
                RuntimeProfile = CustomCodeJobContract.RuntimeProfile,
                Parameters = new Dictionary<string, string>
                {
                    [GpResourceProfile.BatchRetryAttemptsKey] = "2"
                }
            }
        });
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeSubmissionResult { Status = ExecutionJobStatus.Provisioning, ProviderOperationId = "job-cc-1" });
        var metadata = CustomCodeMetadata();
        if (requestedAttempts is not null)
        {
            metadata[GpResourceProfile.RetryAttemptsRequestKey] = requestedAttempts;
        }

        var job = await CreateService(workloadRegistry: workloadRegistry, backends: [backend])
            .SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), metadata);

        job.RetryPolicy.Should().NotBeNull();
        job.RetryPolicy!.MaxAttempts.Should().Be(expectedMaxAttempts);
    }

    // -----------------------------------------------------------------------
    // routing
    // -----------------------------------------------------------------------

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_RoutesToCustomCodeWorkload()
    {
        var workloadRegistry = Substitute.For<IExecutionJobDefinitionRegistry>();
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        workloadRegistry.ListAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            // The lean GP workload — must NOT be selected for a custom-code job.
            new ExecutionJobDefinition
            {
                WorkloadId = "gp-remote",
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "aws-batch",
                WorkloadName = "GP remote",
                RuntimeProfile = "py311"
            },
            new ExecutionJobDefinition
            {
                WorkloadId = "customcode-remote",
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "aws-batch",
                WorkloadName = "Custom-code remote",
                ArtifactReference = "ecr/honua-customcode-py:latest",
                RuntimeProfile = CustomCodeJobContract.RuntimeProfile,
                Parameters = new Dictionary<string, string>
                {
                    ["batch.job_definition_arn"] = "arn:aws:batch:us-east-1:1:job-definition/customcode:1",
                    ["batch.job_queue_arn"] = "arn:aws:batch:us-east-1:1:job-queue/customcode"
                }
            }
        });
        backend.StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Provisioning,
                ProviderOperationId = "job-cc-1",
                Message = "Submitted"
            });

        var sut = CreateService(workloadRegistry: workloadRegistry, backends: [backend]);
        var job = await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), CustomCodeMetadata());

        job.Spec.WorkloadId.Should().Be("customcode-remote");
        job.Spec.RuntimeProfile.Should().Be(CustomCodeJobContract.RuntimeProfile);
        job.Spec.Parameters.Should().ContainKey("batch.job_definition_arn");
        // env injection survives onto the spec the backend submits.
        job.Spec.Parameters.Should().ContainKey(CustomCodeJobContract.JobTokenEnvParam);
    }

    // -----------------------------------------------------------------------
    // param -> env contract: the customcode.* spec params must reach the
    // harness as env.CUSTOMCODE_* so AwsBatchComputeBackend surfaces them as the
    // CUSTOMCODE_* container env the harness reads. Pins the key map end-to-end.
    // -----------------------------------------------------------------------

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_ProjectsParamsToCustomCodeEnvForHarness()
    {
        var sut = CreateService();
        var metadata = CustomCodeMetadata(
            declaredScope: """[{"serviceId":"parcels","access":"read"}]""");

        var job = await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), metadata);

        // Every present customcode.* parameter is projected to env.CUSTOMCODE_* with
        // the same value (output_prefix is server-set, so it tracks the job id).
        job.Spec.Parameters[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.RuntimeEnvName)]
            .Should().Be("python");
        job.Spec.Parameters[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.RepoUrlEnvName)]
            .Should().Be(RepoUrl);
        job.Spec.Parameters[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.GitRefEnvName)]
            .Should().Be(ValidSha);
        job.Spec.Parameters[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.EntrypointEnvName)]
            .Should().Be("pkg.module:run");
        job.Spec.Parameters[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.DepsManifestEnvName)]
            .Should().Be("requirements.txt");
        job.Spec.Parameters[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.ParamsJsonEnvName)]
            .Should().Be("""{"k":"v"}""");
        job.Spec.Parameters[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.OutputPrefixEnvName)]
            .Should().Be(job.Spec.Parameters[CustomCodeJobContract.OutputPrefixParam])
            .And.Contain(job.OperationId);
        job.Spec.Parameters[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.DeclaredScopeEnvName)]
            .Should().Be("""[{"serviceId":"parcels","access":"read"}]""");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_OmitsCustomCodeEnvForAbsentOptionalParams()
    {
        var sut = CreateService();
        var metadata = CustomCodeMetadata();
        // Drop the optional params_json; it must not appear as env.CUSTOMCODE_*.
        // (deps_manifest became REQUIRED with the Round-4 dotnet-runtime hardening —
        // the validator rejects a submit that omits it — so it stays supplied here.)
        metadata.Remove(CustomCodeJobContract.ParamsJsonParam);

        var job = await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), metadata);

        job.Spec.Parameters.Should().NotContainKey(
            CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.ParamsJsonEnvName));
        // Required params still project, including the now-required deps_manifest.
        job.Spec.Parameters.Should().ContainKey(
            CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.DepsManifestEnvName));
        job.Spec.Parameters.Should().ContainKey(
            CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.RepoUrlEnvName));
    }

    [UnitTest]
    [Operation(Operations.ContractTesting)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public void CustomCodeJobContract_ParameterToEnvName_MatchesHarnessKeys()
    {
        // The harness (docker/worker-customcode-python/harness/jobspec.py) reads these
        // exact CUSTOMCODE_* names. Pinning the map here catches parallel-build drift
        // between the server and harness halves of the contract.
        CustomCodeJobContract.ParameterToEnvName.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["customcode.runtime"] = "CUSTOMCODE_RUNTIME",
            ["customcode.repo_url"] = "CUSTOMCODE_REPO_URL",
            ["customcode.git_ref"] = "CUSTOMCODE_GIT_REF",
            ["customcode.entrypoint"] = "CUSTOMCODE_ENTRYPOINT",
            ["customcode.deps_manifest"] = "CUSTOMCODE_DEPS_MANIFEST",
            ["customcode.params_json"] = "CUSTOMCODE_PARAMS_JSON",
            ["customcode.output_prefix"] = "CUSTOMCODE_OUTPUT_PREFIX",
            ["customcode.declared_scope"] = "CUSTOMCODE_DECLARED_SCOPE",
        });

        // Each projection produces an env. spec key the Batch backend strips to the
        // bare CUSTOMCODE_* name.
        CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.RepoUrlEnvName)
            .Should().Be("env.CUSTOMCODE_REPO_URL");
    }

    // -----------------------------------------------------------------------
    // runtime = dotnet (Phase 2)
    // -----------------------------------------------------------------------

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_DotnetRuntime_Accepted()
    {
        var sut = CreateService();
        var metadata = DotnetCustomCodeMetadata();

        var job = await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), metadata);

        // dotnet routes through the same custom-code runtime profile as python; the
        // runtime selector flows through verbatim for the iac to resolve to an image.
        job.Spec.RuntimeProfile.Should().Be(CustomCodeJobContract.RuntimeProfile);
        job.Spec.Parameters.Should().ContainKey(CustomCodeJobContract.RuntimeParam)
            .WhoseValue.Should().Be(CustomCodeJobContract.DotnetRuntime);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_DotnetRuntime_RoutesToCustomCodeWorkload()
    {
        var workloadRegistry = Substitute.For<IExecutionJobDefinitionRegistry>();
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        workloadRegistry.ListAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            new ExecutionJobDefinition
            {
                WorkloadId = "gp-remote",
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "aws-batch",
                WorkloadName = "GP remote",
                RuntimeProfile = "py311"
            },
            new ExecutionJobDefinition
            {
                WorkloadId = "customcode-remote",
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "aws-batch",
                WorkloadName = "Custom-code remote",
                ArtifactReference = "ecr/honua-customcode:latest",
                RuntimeProfile = CustomCodeJobContract.RuntimeProfile,
                Parameters = new Dictionary<string, string>
                {
                    ["batch.job_definition_arn"] = "arn:aws:batch:us-east-1:1:job-definition/customcode:1",
                    ["batch.job_queue_arn"] = "arn:aws:batch:us-east-1:1:job-queue/customcode"
                }
            }
        });
        backend.StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Provisioning,
                ProviderOperationId = "job-cc-dotnet-1",
                Message = "Submitted"
            });

        var sut = CreateService(workloadRegistry: workloadRegistry, backends: [backend]);
        var job = await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), DotnetCustomCodeMetadata());

        job.Spec.WorkloadId.Should().Be("customcode-remote");
        job.Spec.RuntimeProfile.Should().Be(CustomCodeJobContract.RuntimeProfile);
        job.Spec.Parameters.Should().ContainKey(CustomCodeJobContract.RuntimeParam)
            .WhoseValue.Should().Be(CustomCodeJobContract.DotnetRuntime);
        job.Spec.Parameters.Should().ContainKey(CustomCodeJobContract.JobTokenEnvParam);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_DotnetRuntime_PythonStyleEntrypoint_Rejected()
    {
        var sut = CreateService();
        // A 'module:func' (python) entrypoint is invalid for the dotnet runtime.
        var metadata = DotnetCustomCodeMetadata(entrypoint: "pkg.module:run");

        var act = async () => await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), metadata);

        await act.Should().ThrowAsync<Exception>()
            .Where(e => e.Message.Contains("Assembly::Namespace.Type"));
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_UnknownRuntime_Rejected()
    {
        var sut = CreateService();
        var metadata = DotnetCustomCodeMetadata();
        metadata[CustomCodeJobContract.RuntimeParam] = "ruby";

        var act = async () => await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), metadata);

        await act.Should().ThrowAsync<Exception>()
            .Where(e => e.Message.Contains("runtime must be"));
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_DotnetRuntime_BranchRef_RejectedAtSubmit()
    {
        var sut = CreateService();
        var metadata = DotnetCustomCodeMetadata(gitRef: "main");

        var act = async () => await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), metadata);

        await act.Should().ThrowAsync<Exception>()
            .Where(e => e.Message.Contains("40-character commit SHA"));
    }

    // -----------------------------------------------------------------------
    // Phase 3: per-tenant repository allowlist
    // -----------------------------------------------------------------------

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_RepoOnOrgButNotTenantAllowlist_Rejected()
    {
        // Org allows github.com; tenant-A is additionally constrained to a specific
        // org path, so a bare github.com/honua-io repo for tenant-A is rejected.
        var sut = CreateService(options =>
        {
            options.RepoAllowlist = ["github.com"];
            options.TenantRepoAllowlist["tenant-A"] = ["github.com/trusted-org"];
        });

        var act = async () => await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), CustomCodeMetadata());

        await act.Should().ThrowAsync<Exception>()
            .Where(e => e.Message.Contains("tenant 'tenant-A'"));
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_RepoOnTenantAllowlist_Accepted()
    {
        var sut = CreateService(options =>
        {
            options.RepoAllowlist = ["github.com"];
            options.TenantRepoAllowlist["tenant-A"] = ["github.com/honua-io"];
        });

        var job = await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), CustomCodeMetadata());

        job.Spec.RuntimeProfile.Should().Be(CustomCodeJobContract.RuntimeProfile);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_TenantWithoutListFallsThroughToOrgAllowlist()
    {
        // A tenant absent from the per-tenant map is constrained by the org list
        // alone — behavior-preserving for tenants the operator has not scoped.
        var sut = CreateService(options =>
        {
            options.RepoAllowlist = ["github.com"];
            options.TenantRepoAllowlist["tenant-OTHER"] = ["github.com/nobody"];
        });

        var job = await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), CustomCodeMetadata());

        job.Spec.RuntimeProfile.Should().Be(CustomCodeJobContract.RuntimeProfile);
    }

    // -----------------------------------------------------------------------
    // Phase 3: signed-only commit-signature policy
    // -----------------------------------------------------------------------

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_SignedOnly_UnsignedCommit_Rejected()
    {
        var verifier = new StubSignatureVerifier(CommitSignatureResult.Unverifiable("commit is not signed"));
        var sut = CreateService(
            options =>
            {
                options.RepoPolicy = CustomCodeRepoPolicy.SignedOnly;
                options.TrustedSignerKeys = ["ABCD1234"];
            },
            signatureVerifier: verifier);

        var act = async () => await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), CustomCodeMetadata());

        await act.Should().ThrowAsync<Exception>()
            .Where(e => e.Message.Contains("signed-only policy") && e.Message.Contains("not signed"));
        verifier.LastSha.Should().Be(ValidSha);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_SignedOnly_WronglySignedCommit_Rejected()
    {
        // Valid signature, but by an untrusted key.
        var verifier = new StubSignatureVerifier(new CommitSignatureResult(IsSignatureValid: true, SignerKeyId: "DEADBEEF", Detail: null));
        var sut = CreateService(
            options =>
            {
                options.RepoPolicy = CustomCodeRepoPolicy.SignedOnly;
                options.TrustedSignerKeys = ["ABCD1234"];
            },
            signatureVerifier: verifier);

        var act = async () => await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), CustomCodeMetadata());

        await act.Should().ThrowAsync<Exception>()
            .Where(e => e.Message.Contains("not on the configured trusted-signer list"));
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_SignedOnly_TrustedSignedCommit_Accepted()
    {
        var verifier = new StubSignatureVerifier(new CommitSignatureResult(IsSignatureValid: true, SignerKeyId: "abcd1234", Detail: null));
        var sut = CreateService(
            options =>
            {
                options.RepoPolicy = CustomCodeRepoPolicy.SignedOnly;
                options.RepoAllowlist = ["github.com"];
                options.TrustedSignerKeys = ["ABCD1234"]; // case-insensitive match
            },
            signatureVerifier: verifier);

        var job = await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), CustomCodeMetadata());

        job.Spec.RuntimeProfile.Should().Be(CustomCodeJobContract.RuntimeProfile);
        verifier.LastRepo!.Host.Should().Be("github.com");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_SignedOnly_NoTrustedKeysConfigured_FailsClosed()
    {
        // Signed-only with an empty trusted-key list rejects everything, regardless of
        // verifier outcome — the verifier is never consulted.
        var verifier = new StubSignatureVerifier(new CommitSignatureResult(IsSignatureValid: true, SignerKeyId: "ABCD1234", Detail: null));
        var sut = CreateService(
            options =>
            {
                options.RepoPolicy = CustomCodeRepoPolicy.SignedOnly;
                options.TrustedSignerKeys = [];
            },
            signatureVerifier: verifier);

        var act = async () => await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), CustomCodeMetadata());

        await act.Should().ThrowAsync<Exception>()
            .Where(e => e.Message.Contains("no trusted signer keys are configured"));
        verifier.LastSha.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_SignedOnly_DefaultVerifier_FailsClosed()
    {
        // No verifier registered (the DI default is the fail-closed verifier): even
        // with trusted keys configured, every signed-only submission is rejected
        // because the default verifier reports the commit unverifiable.
        var sut = CreateService(options =>
        {
            options.RepoPolicy = CustomCodeRepoPolicy.SignedOnly;
            options.TrustedSignerKeys = ["ABCD1234"];
        });

        var act = async () => await sut.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), CustomCodeMetadata());

        await act.Should().ThrowAsync<Exception>()
            .Where(e => e.Message.Contains("no commit-signature verifier is configured"));
    }

    // -----------------------------------------------------------------------
    // helpers
    // -----------------------------------------------------------------------

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCode_WithoutArtifactBrokerStorage_RejectsBeforeMinting()
    {
        var issuer = Substitute.For<IScopedJobTokenIssuer>();
        var service = CreateService(scopedJobTokenIssuer: issuer, hasArtifactStorage: false);
        var submit = async () => await service.SubmitJobAsync(CustomCodePlan(), null, OwnerPrincipal(), CustomCodeMetadata());
        await submit.Should().ThrowAsync<GeoprocessingValidationException>().WithMessage("*durable cloud storage*");
        await issuer.DidNotReceiveWithAnyArgs().IssueAsync(default!, default);
    }

    private GeoprocessingJobService CreateService(
        Action<CustomCodeOptions>? configure = null,
        IExecutionJobDefinitionRegistry? workloadRegistry = null,
        IEnumerable<IBatchComputeBackend>? backends = null,
        ICustomCodeCommitSignatureVerifier? signatureVerifier = null,
        GpProcessReleaseAdmission? releaseAdmission = null,
        IScopedJobTokenIssuer? scopedJobTokenIssuer = null,
        bool hasArtifactStorage = true)
    {
        var options = new CustomCodeOptions
        {
            RepoPolicy = CustomCodeRepoPolicy.OrgAllowlist,
            RepoAllowlist = ["github.com"],
            ApiBaseUrl = "https://api.honua.test"
        };
        configure?.Invoke(options);

        var storage = Substitute.For<ICloudFileStorage>();
        storage.Provider.Returns(Honua.Core.Features.Infrastructure.Domain.CloudStorageProvider.AwsS3);
        return new GeoprocessingJobService(
            _progressStore, [_cancellationNotifier],
            _authEvaluator, _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore, _jobQueue,
            workloadRegistry: workloadRegistry,
            backends: backends,
            scopedJobTokenIssuer: scopedJobTokenIssuer ?? _issuer,
            customCodeOptions: new StaticOptionsMonitor<CustomCodeOptions>(options),
            customCodeSignatureVerifier: signatureVerifier,
            releaseAdmission: releaseAdmission,
            customCodeArtifactStorage: hasArtifactStorage ? storage : null);
    }

    private void DenyCustomCodePermission()
        => _authEvaluator
            .EvaluateAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Is<OperatorAuthorizationRequest>(r => r.Operation == OperatorOperation.ExecuteCustomCode),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(AccessDecision.Forbidden("custom-code submission is not authorized")));

    private static AnalysisPlan BuiltInPlan() => new()
    {
        PlanId = "builtin-plan-1",
        IntentId = "builtin-intent-1",
        Steps =
        [
            new AnalysisPlanStep
            {
                StepId = "step-1",
                Kind = AnalysisPlanStepKind.Geoprocess,
                ProcessId = "geometry.buffer",
                Inputs = new Dictionary<string, string>
                {
                    ["wkb"] = "AQEAAAAAAAAAAAAAAAAAAAAAAAAA",
                    ["srid"] = "4326",
                    ["distance"] = "100"
                }
            }
        ]
    };

    private sealed class StubSignatureVerifier(CommitSignatureResult result) : ICustomCodeCommitSignatureVerifier
    {
        public Uri? LastRepo { get; private set; }
        public string? LastSha { get; private set; }

        public ValueTask<CommitSignatureResult> VerifyAsync(Uri repoUrl, string commitSha, CancellationToken cancellationToken)
        {
            LastRepo = repoUrl;
            LastSha = commitSha;
            return ValueTask.FromResult(result);
        }
    }

    private static Dictionary<string, string> CustomCodeMetadata(
        string gitRef = ValidSha,
        string repoUrl = RepoUrl,
        string? declaredScope = null)
    {
        var metadata = new Dictionary<string, string>
        {
            [CustomCodeJobContract.RuntimeParam] = "python",
            [CustomCodeJobContract.RepoUrlParam] = repoUrl,
            [CustomCodeJobContract.GitRefParam] = gitRef,
            [CustomCodeJobContract.EntrypointParam] = "pkg.module:run",
            [CustomCodeJobContract.DepsManifestParam] = "requirements.txt",
            [CustomCodeJobContract.ParamsJsonParam] = """{"k":"v"}"""
        };
        if (declaredScope is not null)
        {
            metadata[CustomCodeJobContract.DeclaredScopeParam] = declaredScope;
        }

        return metadata;
    }

    private static Dictionary<string, string> DotnetCustomCodeMetadata(
        string gitRef = ValidSha,
        string repoUrl = RepoUrl,
        string entrypoint = "MyTool::My.Namespace.BufferTool",
        string? declaredScope = null)
    {
        var metadata = new Dictionary<string, string>
        {
            [CustomCodeJobContract.RuntimeParam] = CustomCodeJobContract.DotnetRuntime,
            [CustomCodeJobContract.RepoUrlParam] = repoUrl,
            [CustomCodeJobContract.GitRefParam] = gitRef,
            [CustomCodeJobContract.EntrypointParam] = entrypoint,
            [CustomCodeJobContract.DepsManifestParam] = "tool/MyTool.csproj",
            [CustomCodeJobContract.ParamsJsonParam] = """{"k":"v"}"""
        };
        if (declaredScope is not null)
        {
            metadata[CustomCodeJobContract.DeclaredScopeParam] = declaredScope;
        }

        return metadata;
    }

    private static AnalysisPlan CustomCodePlan() => new()
    {
        PlanId = "cc-plan-1",
        IntentId = "cc-intent-1",
        Steps = [new AnalysisPlanStep { StepId = "step-1", Kind = AnalysisPlanStepKind.Geoprocess }]
    };

    // Owner can READ parcels (read:parcels) but cannot write it.
    private static ClaimsPrincipal OwnerPrincipal()
        => new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, "alice"),
                new Claim(ClaimTypes.NameIdentifier, "alice"),
                new Claim(TenantClaimType, "tenant-A"),
                new Claim("permission", "read:parcels")
            ],
            "Test"));

    // Writer can WRITE parcels (service-wide, via the data-editor:parcels role),
    // which covers the parcels/lots layer. The service-scoped editor role is the
    // reach grammar the Phase-0 issuer freezes the minted token against.
    private static ClaimsPrincipal WriterPrincipal()
        => new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, "bob"),
                new Claim(ClaimTypes.NameIdentifier, "bob"),
                new Claim(TenantClaimType, "tenant-A"),
                new Claim(ClaimTypes.Role, "data-editor:parcels")
            ],
            "Test"));

    // Admin carries the "admin" role that gates the Open repo policy.
    private static ClaimsPrincipal AdminPrincipal()
        => new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, "admin-user"),
                new Claim(ClaimTypes.NameIdentifier, "admin-user"),
                new Claim(TenantClaimType, "tenant-A"),
                new Claim(ClaimTypes.Role, "admin"),
                new Claim("permission", "read:parcels")
            ],
            "Test"));

    private const string TenantClaimType = "tenant_id";

    private static readonly IOptionsMonitor<GeoprocessingExecutorOptions> DefaultExecutorOptions =
        new StaticOptionsMonitor<GeoprocessingExecutorOptions>(new GeoprocessingExecutorOptions());

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
    private static GpProcessReleaseLock ReleaseLock(string version, string shaChar, string runtime)
        => new()
        {
            Process = new GpReleaseProcess
            {
                Name = "buffer-features",
                Version = version,
                Runtime = runtime,
                Entrypoint = runtime == "dotnet" ? "Tool::Example.BufferTool" : "buffer_features:execute",
                Contract = new GpReleaseContract { InputSchemaSha256 = "sha256:" + new string('1', 64), OutputSchemaSha256 = "sha256:" + new string('2', 64) },
            },
            Source = new GpReleaseSource { Repository = "honua-io/honua-samples", Sha = new string(shaChar[0], 40), DescriptorPath = "samples/gp-local-dev/honua-gp.yaml" },
            DependencyLock = new GpReleaseFileDigest { Path = runtime == "dotnet" ? "samples/gp-local-dev/packages.lock.json" : "samples/gp-local-dev/requirements.lock", Sha256 = "sha256:" + new string('d', 64) },
            RuntimeImage = new GpReleaseRuntimeImage { Reference = "ghcr.io/honua-io/honua-gp-worker@sha256:" + new string('b', 64), Digest = "sha256:" + new string('b', 64) },
            WorkflowVersion = "wf-2026.1-7",
            ConfigurationReferences = [],
            Targets = [new GpReleaseTarget { Kind = "aws-batch", WorkerImageDigest = "sha256:" + new string('b', 64), JobDefinitionName = "buffer" }],
            Compatibility = new GpReleaseCompatibility { ServerContractVersion = new GpReleaseContractWindow { Minimum = 1, Maximum = 2 } },
            Artifacts = [new GpReleaseArtifact { Name = $"buffer-features-{version}.tar.gz", Sha256 = "sha256:" + new string('e', 64), SizeBytes = 1 }],
            ValidationReceipts = [new GpReleaseValidationReceipt { Name = "golden-tests.junit.xml", Sha256 = "sha256:" + new string('9', 64), Status = "pass" }],
            GeneratedAt = "2026-10-15T04:00:00Z",
        };
}
