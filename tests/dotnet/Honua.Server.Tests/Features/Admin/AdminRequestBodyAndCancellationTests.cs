// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Geoprocessing.ProcessRelease;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.Admin;

[Trait("Tier", "Fast")]
public sealed class AdminRequestBodyAndCancellationTests
{
    private const int Limit = 16;
    private const string DatasetId = "network-1";
    private const long Generation = 4;
    private const long RowVersion = 9;

    [UnitTest]
    public async Task ReadAsync_DeclaredLengthOverTheLimit_ReturnsNull()
    {
        var context = DeclaredLengthContext(new byte[Limit], declaredLength: Limit + 1);

        var body = await BoundedRequestBodyReader.ReadAsync(context.Request, Limit, CancellationToken.None);

        body.Should().BeNull();
    }

    [UnitTest]
    public async Task ReadAsync_StreamedBodyOverTheLimit_ReturnsNull()
    {
        var context = StreamedContext(new byte[Limit + 1]);

        var body = await BoundedRequestBodyReader.ReadAsync(context.Request, Limit, CancellationToken.None);

        body.Should().BeNull();
    }

    [UnitTest]
    public async Task ReadTextAsync_BodyAtTheLimit_ReturnsTheText()
    {
        var context = StreamedContext(Encoding.UTF8.GetBytes(new string('a', Limit)));

        var body = await BoundedRequestBodyReader.ReadTextAsync(context.Request, Limit, CancellationToken.None);

        body.Should().Be(new string('a', Limit));
    }

    [UnitTest]
    public async Task HandlePublishRelease_LockDocumentOverTheLimit_Returns413WithoutStoring()
    {
        var store = Substitute.For<IGpProcessReleaseStore>();
        var context = StreamedContext(new byte[1_048_577]);

        var result = await GpProcessReleaseEndpoints.HandlePublishRelease(store, context);

        StatusOf(result).Should().Be(StatusCodes.Status413PayloadTooLarge);
        store.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    public async Task HandleApplyEditBatch_BatchOverTheLimit_Returns413WithoutApplying()
    {
        var generations = Substitute.For<INetworkTopologyGenerationStore>();
        generations.GetAsync(DatasetId, Generation, Arg.Any<CancellationToken>()).Returns(new NetworkTopologyGeneration(
            DatasetId, Generation, 1, NetworkTopologyGenerationState.Draft, RowVersion, 4326,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, null));
        var datasets = Substitute.For<INetworkDatasetResolver>();
        datasets.ResolveAsync(DatasetId, Arg.Any<CancellationToken>())
            .Returns(new NetworkDataset(DatasetId, "Network", "edges", "vertices"));
        var edits = Substitute.For<INetworkTopologyEditStore>();
        var context = StreamedContext(new byte[(10 * 1_048_576) + 1]);
        context.Request.Headers["Idempotency-Key"] = "edit-batch-1";
        context.Request.Headers.IfMatch = $"\"{RowVersion}\"";

        var result = await NetworkTopologyEditAdminEndpoints.HandleApplyEditBatch(
            DatasetId, Generation, context, datasets, generations, edits,
            NullLogger<NetworkTopologyEditAdminEndpoints.NetworkTopologyEditAdminLogCategory>.Instance, CancellationToken.None);

        StatusOf(result).Should().Be(StatusCodes.Status413PayloadTooLarge);
        edits.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    public async Task HandleListGenerations_CallerCancelled_PropagatesTheCancellation()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var generations = Substitute.For<INetworkTopologyGenerationStore>();
        generations.ListAsync(DatasetId, cancelled.Token).ThrowsAsync(new OperationCanceledException(cancelled.Token));

        var list = () => NetworkTopologyEditAdminEndpoints.HandleListGenerations(
            DatasetId, new DefaultHttpContext(), generations,
            NullLogger<NetworkTopologyEditAdminEndpoints.NetworkTopologyEditAdminLogCategory>.Instance, cancelled.Token);

        await list.Should().ThrowAsync<OperationCanceledException>();
    }

    [UnitTest]
    public async Task HandleCreatePolicy_CallerCancelled_PropagatesTheCancellation()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var store = Substitute.For<IFieldMaskPolicyStore>();
        store.CreatePolicyAsync(Arg.Any<FieldMaskPolicy>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new OperationCanceledException(cancelled.Token));

        var create = () => FieldMaskPolicyEndpoints.HandleCreatePolicy(
            new CreateFieldMaskPolicyRequest { Role = "viewer", Service = "*", Layer = "*", Attribute = "owner" },
            store,
            new ReadPolicyEnforceabilityChecker(null, null, null),
            NullLogger<FieldMaskPolicyEndpoints.FieldMaskPolicyEndpointsLog>.Instance,
            new DefaultHttpContext { RequestAborted = cancelled.Token });

        await create.Should().ThrowAsync<OperationCanceledException>();
    }

    private static DefaultHttpContext StreamedContext(byte[] body)
    {
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(body);
        return context;
    }

    private static DefaultHttpContext DeclaredLengthContext(byte[] body, long declaredLength)
    {
        var context = StreamedContext(body);
        context.Request.ContentLength = declaredLength;
        return context;
    }

    private static int? StatusOf(IResult result) => (result as IStatusCodeHttpResult)?.StatusCode;
}
