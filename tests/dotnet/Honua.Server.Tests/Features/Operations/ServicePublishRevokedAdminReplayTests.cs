// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Geoprocessing;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.ServicePublish;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class ServicePublishRevokedAdminReplayTests
{
    private const string ConnectionId = "11111111-1111-1111-1111-111111111111";
    private const string StepPrefix = "honua.geoprocessing.step.0.";
    private const string Fingerprint =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private const string Receipt =
        "{\"processId\":\"sink.external-postgis\",\"schema\":\"results\",\"table\":\"output\","
        + "\"batchId\":\"batch-1\",\"committed\":true,\"featuresWritten\":2,\"featuresRejected\":0,"
        + "\"endpointFingerprint\":\"" + Fingerprint + "\"}";

    [UnitTest]
    public async Task PrepareAsync_ApprovedReplayWithRevokedAdminRole_ThrowsInvalidOperationException()
    {
        var executor = BuildExecutor("alice", "tenant-a");
        var admin = new OperationPolicyContext
        {
            PrincipalId = "demoted-admin",
            TenantId = "tenant-a",
            Roles = ["admin"],
        };
        var prepared = await executor.PrepareAsync(BuildPublishRequest(), admin);
        var replayRequest = RoundTripApprovalRequest(prepared, admin);

        var noRoleReplay = admin with { Roles = [], ApprovedProposalId = "approved-revoked-1" };
        await FluentActions.Invoking(() => executor.PrepareAsync(replayRequest, noRoleReplay))
            .Should().ThrowAsync<InvalidOperationException>();

        var viewerReplay = admin with { Roles = ["viewer"], ApprovedProposalId = "approved-revoked-2" };
        await FluentActions.Invoking(() => executor.PrepareAsync(replayRequest, viewerReplay))
            .Should().ThrowAsync<InvalidOperationException>();
    }

    [UnitTest]
    public async Task PrepareAsync_ApprovedReplayWithRetainedAdminRole_SucceedsForAnotherUsersArtifact()
    {
        var executor = BuildExecutor("alice", "tenant-a");
        var admin = new OperationPolicyContext
        {
            PrincipalId = "active-admin",
            TenantId = "tenant-a",
            Roles = ["admin"],
        };
        var prepared = await executor.PrepareAsync(BuildPublishRequest(), admin);
        var replayRequest = RoundTripApprovalRequest(prepared, admin);

        var replay = await executor.PrepareAsync(
            replayRequest,
            admin with { ApprovedProposalId = "approved-active-1" });

        replay.VerifiedCommittedSinkPublication.Should().NotBeNull();
        replay.VerifiedCommittedSinkPublication!.PublisherWasAdministrator.Should().BeTrue();
        replay.VerifiedCommittedSinkPublication.SourceOwnerActorId.Should().Be("alice");
    }

    [UnitTest]
    public async Task PrepareAsync_ApprovedReplayForAdminAgentApiKey_AcceptsScopedAdminKeyAndRejectsNonAdminKey()
    {
        var executor = BuildExecutor("alice", "tenant-a");
        var agentAdminKey = new OperationPolicyContext
        {
            PrincipalId = "apikey:api-key:11111111-1111-1111-1111-111111111111",
            TenantId = "tenant-a",
            Roles = ["admin", "agent"],
        };
        var prepared = await executor.PrepareAsync(BuildPublishRequest(), agentAdminKey);
        var replayRequest = RoundTripApprovalRequest(prepared, agentAdminKey);

        var replay = await executor.PrepareAsync(
            replayRequest,
            agentAdminKey with { Roles = ["scoped-admin-key", "agent"], ApprovedProposalId = "approved-agent-1" });
        replay.VerifiedCommittedSinkPublication.Should().NotBeNull();
        replay.VerifiedCommittedSinkPublication!.PublisherWasAdministrator.Should().BeTrue();
        replay.VerifiedCommittedSinkPublication.SourceOwnerActorId.Should().Be("alice");

        var downgraded = agentAdminKey with { Roles = ["scoped-key", "agent"], ApprovedProposalId = "approved-agent-2" };
        await FluentActions.Invoking(() => executor.PrepareAsync(replayRequest, downgraded))
            .Should().ThrowAsync<InvalidOperationException>();
    }

    [UnitTest]
    public async Task PrepareAsync_ApprovedReplayForNonAdminOwner_SucceedsWithoutWideningOnPromotion()
    {
        var executor = BuildExecutor("alice", "tenant-a");
        var owner = new OperationPolicyContext
        {
            PrincipalId = "alice",
            TenantId = "tenant-a",
            Roles = ["viewer"],
        };
        var prepared = await executor.PrepareAsync(BuildPublishRequest(), owner);
        var replayRequest = RoundTripApprovalRequest(prepared, owner);

        var ownerReplay = await executor.PrepareAsync(
            replayRequest,
            owner with { ApprovedProposalId = "approved-owner-1" });
        ownerReplay.VerifiedCommittedSinkPublication!.PublisherWasAdministrator.Should().BeFalse();

        var promotedReplay = await executor.PrepareAsync(
            replayRequest,
            owner with { Roles = ["admin"], ApprovedProposalId = "approved-owner-2" });
        promotedReplay.VerifiedCommittedSinkPublication!.PublisherWasAdministrator.Should().BeFalse();
    }

    private static OperationRequest RoundTripApprovalRequest(
        OperationRequest prepared,
        OperationPolicyContext context)
    {
        var durable = ServicePublishApprovalPayload.From(prepared, context);
        var serialized = JsonSerializer.Serialize(
            durable,
            ServicePublishApprovalJsonContext.Default.ServicePublishApprovalPayload);
        return JsonSerializer.Deserialize(
                serialized,
                ServicePublishApprovalJsonContext.Default.ServicePublishApprovalPayload)!
            .ToOperationRequest();
    }

    private static OperationRequest BuildPublishRequest() => new()
    {
        OperationId = ServicePublishOperation.OperationId,
        ConnectionId = ConnectionId,
        Parameters = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["schema"] = "results",
            ["table"] = "output",
            ["layerName"] = "Output",
            [VerifiedCommittedSinkPublication.SourceJobIdKey] = "job-1",
            [VerifiedCommittedSinkPublication.SourceArtifactIdKey] = "job-1:artifact:1",
        },
    };

    private static ServicePublishExecutor BuildExecutor(string ownerActorId, string tenantId)
    {
        var job = BuildJob(ownerActorId, tenantId);
        var jobs = Substitute.For<IExecutionJobStore>();
        jobs.GetAsync(job.OperationId, Arg.Any<CancellationToken>()).Returns(job);
        return new ServicePublishExecutor(
            Substitute.For<ILayerPublishingService>(),
            new ServicePublishConnections(Substitute.For<ISecureConnectionResolver>()),
            Substitute.For<IMetadataV2GraphProvider>(),
            TimeProvider.System,
            sourceProof: new CommittedSinkPublicationSources(jobs, Substitute.For<IProcessCatalog>()));
    }

    private static ExecutionJobRecord BuildJob(string ownerActorId, string tenantId)
    {
        var reference = "data:application/json;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(Receipt));
        return new ExecutionJobRecord
        {
            OperationId = "job-1",
            Status = ExecutionJobStatus.Succeeded,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            UpdatedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            ArtifactReferences = [reference],
            CommittedEffectReferences = [reference],
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "test",
                WorkloadName = "sink.external-postgis",
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = "sink.external-postgis",
                    [ExecutionJobParameterKeys.GeoprocessingOutputArtifactKinds] = nameof(ArtifactKind.FeatureLayer),
                    [StepPrefix + "schema"] = "results",
                    [StepPrefix + "table"] = "output",
                    [StepPrefix + "connectionId"] = ConnectionId,
                },
            },
            Audit = new OperationAuditInfo
            {
                RequestedBy = ownerActorId,
                TenantId = tenantId,
                SubmitterSecurityContext = new JobSecurityContext(ownerActorId, tenantId, [])
                {
                    OwnerActorId = ownerActorId,
                },
            },
        };
    }
}
