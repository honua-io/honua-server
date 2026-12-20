// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Geoprocessing.ProcessRelease;
using Honua.Geoprocessing.Release;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Admin;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class AdminApiWave21HardeningTests
{
    private const int OneMiB = 1_048_576;
    private const int TenMiB = 10 * 1024 * 1024;

    [UnitTest]
    [Endpoint("POST /api/v1/admin/gp/process-releases")]
    public async Task HandlePublishRelease_DeclaredContentLengthOverLimit_Returns413()
    {
        var context = new DefaultHttpContext();
        context.Request.ContentLength = OneMiB + 1;
        context.Request.Body = new MemoryStream("{}"u8.ToArray());

        var result = await GpProcessReleaseEndpoints.HandlePublishRelease(
            new InMemoryGpProcessReleaseStore(),
            context);

        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
    }

    [UnitTest]
    [Endpoint("POST /api/v1/admin/gp/process-releases")]
    public async Task HandlePublishRelease_StreamOverLimitWithoutContentLength_Returns413()
    {
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(new byte[OneMiB + 1]);

        var result = await GpProcessReleaseEndpoints.HandlePublishRelease(
            new InMemoryGpProcessReleaseStore(),
            context);

        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
    }

    [UnitTest]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/generations/{generation}/edits")]
    public async Task HandleApplyEditBatch_StreamOverLimitWithoutContentLength_Returns413()
    {
        var context = CreateEditBatchContext(new byte[TenMiB + 1], CancellationToken.None);

        var result = await NetworkTopologyEditAdminEndpoints.HandleApplyEditBatch(
            "roads",
            2,
            context,
            new StubDatasetResolver(NetworkDataset.Default),
            new StubGenerationStore(CreateDraftGeneration()),
            new ThrowingEditStore(new InvalidOperationException("should not run")),
            NullLogger<NetworkTopologyEditAdminEndpoints.NetworkTopologyEditAdminLogCategory>.Instance,
            CancellationToken.None);

        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
    }

    [UnitTest]
    [Endpoint("GET /api/v1/admin/network-datasets/{id}/generations")]
    public async Task HandleListGenerations_CallerCanceled_PropagatesOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => NetworkTopologyEditAdminEndpoints.HandleListGenerations(
            "roads",
            new DefaultHttpContext(),
            new CancelingGenerationStore(),
            NullLogger<NetworkTopologyEditAdminEndpoints.NetworkTopologyEditAdminLogCategory>.Instance,
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [UnitTest]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/generations")]
    public async Task HandleAllocateDraftGeneration_CallerCanceled_PropagatesOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => NetworkTopologyEditAdminEndpoints.HandleAllocateDraftGeneration(
            "roads",
            new DefaultHttpContext(),
            new CancelingGenerationStore(),
            NullLogger<NetworkTopologyEditAdminEndpoints.NetworkTopologyEditAdminLogCategory>.Instance,
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [UnitTest]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/generations/{generation}/edits")]
    public async Task HandleApplyEditBatch_CallerCanceled_PropagatesOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var context = CreateEditBatchContext("{}"u8.ToArray(), cts.Token);

        var act = () => NetworkTopologyEditAdminEndpoints.HandleApplyEditBatch(
            "roads",
            2,
            context,
            new StubDatasetResolver(NetworkDataset.Default),
            new CancelingGenerationStore(),
            new ThrowingEditStore(new InvalidOperationException("should not run")),
            NullLogger<NetworkTopologyEditAdminEndpoints.NetworkTopologyEditAdminLogCategory>.Instance,
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [UnitTest]
    [Endpoint("POST /api/v1/admin/field-mask-policies")]
    public async Task HandleCreatePolicy_CallerCanceled_PropagatesOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var context = new DefaultHttpContext { RequestAborted = cts.Token };
        var request = new CreateFieldMaskPolicyRequest
        {
            Role = "viewer",
            Service = "*",
            Layer = "parcels",
            Attribute = "owner_ssn",
        };

        var act = () => FieldMaskPolicyEndpoints.HandleCreatePolicy(
            request,
            new CancelingFieldMaskPolicyStore(),
            new ReadPolicyEnforceabilityChecker(null, null, null),
            NullLogger<FieldMaskPolicyEndpoints.FieldMaskPolicyEndpointsLog>.Instance,
            context);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private static DefaultHttpContext CreateEditBatchContext(byte[] body, CancellationToken cancellationToken)
    {
        var context = new DefaultHttpContext { RequestAborted = cancellationToken };
        context.Request.Headers["Idempotency-Key"] = "idem-1";
        context.Request.Headers["If-Match"] = "\"1\"";
        context.Request.Body = new MemoryStream(body);
        return context;
    }

    private static NetworkTopologyGeneration CreateDraftGeneration() => new(
        "roads",
        2,
        1,
        NetworkTopologyGenerationState.Draft,
        1,
        4326,
        DateTimeOffset.UnixEpoch,
        DateTimeOffset.UnixEpoch,
        null,
        null);

    private sealed class StubDatasetResolver(NetworkDataset? dataset) : INetworkDatasetResolver
    {
        public Task<NetworkDataset?> ResolveAsync(string datasetId, CancellationToken cancellationToken = default)
            => Task.FromResult(dataset);
    }

    private sealed class StubGenerationStore(NetworkTopologyGeneration? generation) : INetworkTopologyGenerationStore
    {
        public Task<IReadOnlyList<NetworkTopologyGeneration>> ListAsync(string datasetId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<NetworkTopologyGeneration>>(generation is null ? [] : [generation]);

        public Task<NetworkTopologyGeneration?> GetAsync(string datasetId, long gen, CancellationToken cancellationToken = default)
            => Task.FromResult(generation);

        public Task<NetworkTopologyGeneration> AllocateDraftAsync(string datasetId, CancellationToken cancellationToken = default)
            => Task.FromResult(generation ?? throw new NetworkTopologyActiveGenerationMissingException(datasetId));
    }

    private sealed class CancelingGenerationStore : INetworkTopologyGenerationStore
    {
        public Task<IReadOnlyList<NetworkTopologyGeneration>> ListAsync(string datasetId, CancellationToken cancellationToken = default)
            => Task.FromCanceled<IReadOnlyList<NetworkTopologyGeneration>>(cancellationToken);

        public Task<NetworkTopologyGeneration?> GetAsync(string datasetId, long gen, CancellationToken cancellationToken = default)
            => Task.FromCanceled<NetworkTopologyGeneration?>(cancellationToken);

        public Task<NetworkTopologyGeneration> AllocateDraftAsync(string datasetId, CancellationToken cancellationToken = default)
            => Task.FromCanceled<NetworkTopologyGeneration>(cancellationToken);
    }

    private sealed class ThrowingEditStore(Exception exception) : INetworkTopologyEditStore
    {
        public Task<NetworkTopologyEditResult> ApplyEditBatchAsync(
            string datasetId,
            long generation,
            long expectedRowVersion,
            string idempotencyKey,
            string contentHash,
            NetworkTopologyEditBatch batch,
            string actor,
            CancellationToken cancellationToken = default)
            => Task.FromException<NetworkTopologyEditResult>(exception);
    }

    private sealed class CancelingFieldMaskPolicyStore : IFieldMaskPolicyStore
    {
        public Task<IReadOnlyList<FieldMaskPolicy>> ListPoliciesAsync(CancellationToken cancellationToken = default)
            => Task.FromCanceled<IReadOnlyList<FieldMaskPolicy>>(cancellationToken);

        public Task<FieldMaskPolicy?> GetPolicyAsync(Guid policyId, CancellationToken cancellationToken = default)
            => Task.FromCanceled<FieldMaskPolicy?>(cancellationToken);

        public Task<FieldMaskPolicy> CreatePolicyAsync(FieldMaskPolicy policy, CancellationToken cancellationToken = default)
            => Task.FromCanceled<FieldMaskPolicy>(cancellationToken);

        public Task<bool> DeletePolicyAsync(Guid policyId, CancellationToken cancellationToken = default)
            => Task.FromCanceled<bool>(cancellationToken);

        public Task<IReadOnlyList<FieldMaskPolicy>> GetEffectivePoliciesAsync(
            IReadOnlyList<string> roles,
            string service,
            string layer,
            CancellationToken cancellationToken = default)
            => Task.FromCanceled<IReadOnlyList<FieldMaskPolicy>>(cancellationToken);
    }
}
