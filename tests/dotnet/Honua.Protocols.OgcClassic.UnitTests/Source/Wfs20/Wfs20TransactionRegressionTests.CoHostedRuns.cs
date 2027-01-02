// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.Collaboration.FeatureLocks;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Infrastructure.Events;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Protocols.OgcClassic.UnitTests.Wfs20;

public sealed partial class Wfs20TransactionRegressionTests
{
    [UnitTest]
    public async Task HandleTransactionAsync_CoHostedPublications_OutboxRowsNameTheAddressedService()
    {
        var services = new List<string?>();
        var transaction = new BatchRecordingTransaction(batch =>
        {
            var row = batch.Operations.Single().Feature!.Value;
            services.Add(FeatureMutationOutboxScope.Current?.EntryFactory(row.Id, "update", row)?.ServiceId);
            return UpdatedRows(batch);
        });
        var outbox = Substitute.For<IOutboxCapabilityProvider>();
        outbox.SupportsTransactionalOutbox.Returns(true);
        var events = new FeatureMutationEventService(
            Substitute.For<IFeatureChangeEventPublisher>(), outboxCapabilityProvider: outbox);

        var (status, response) = await ExecuteCoHostedAsync(CoHostedUpdateBody, transaction, events);

        status.Should().Be(StatusCodes.Status200OK, response);
        services.Should().Equal("svcA", "svcB");
    }

    [UnitTest]
    public async Task HandleTransactionAsync_CoHostedPublications_DirectEventsNameTheAddressedService()
    {
        var published = new List<(long ObjectId, string ServiceId)>();
        var publisher = Substitute.For<IFeatureChangeEventPublisher>();
        publisher.PublishAsync(
                Arg.Do<FeatureChangeEventRequest>(request => published.Add((request.ObjectId, request.ServiceId))),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var (status, response) = await ExecuteCoHostedAsync(
            CoHostedUpdateBody, new BatchRecordingTransaction(UpdatedRows), new FeatureMutationEventService(publisher));

        status.Should().Be(StatusCodes.Status200OK, response);
        published.Should().Equal((1L, "svcA"), (2L, "svcB"));
    }

    [UnitTest]
    public async Task HandleTransactionAsync_SameRowThroughCoHostedPublications_SecondWriteExpectsTheFirstWrittenState()
    {
        var transaction = new BatchRecordingTransaction(batch => UpdatedRows(batch, "written-by-first-run"));

        var (status, response) = await ExecuteCoHostedAsync(
            NameUpdate("svcA", 1, "first") + NameUpdate("svcB", 1, "second"), transaction);

        status.Should().Be(StatusCodes.Status200OK, response);
        transaction.Batches.Should().HaveCount(2);
        ExpectedTokenOf(transaction.Batches[0]).Should().NotBe("written-by-first-run");
        ExpectedTokenOf(transaction.Batches[1]).Should().Be("written-by-first-run");
    }

    [UnitTest]
    public async Task HandleTransactionAsync_InterleavedCoHostedPublications_WritesInRequestOrder()
    {
        var transaction = new BatchRecordingTransaction(UpdatedRows);

        var (status, response) = await ExecuteCoHostedAsync(
            NameUpdate("svcA", 1, "first") + NameUpdate("svcB", 2, "second") + NameUpdate("svcA", 2, "third"), transaction);

        status.Should().Be(StatusCodes.Status200OK, response);
        transaction.Batches
            .Select(static batch => batch.Operations.Single().Feature!.Value.Attributes["name"])
            .Should().Equal("first", "second", "third");
    }

    [UnitTest]
    public async Task HandleTransactionAsync_ConcurrentWriteDuringCoHostedUpdate_ReplaysTheTransaction()
    {
        var attempts = 0;
        var transaction = new BatchRecordingTransaction(batch => attempts++ == 0
            ? FeatureEditResult.Rollback([], [EditOperationResult.PreconditionFailed(1)], [])
            : UpdatedRows(batch));

        var (status, response) = await ExecuteCoHostedAsync(CoHostedUpdateBody, transaction);

        status.Should().Be(StatusCodes.Status200OK, response);
        transaction.Batches.Should().HaveCount(3, "the first attempt stops at its first batch and the replay writes both");
    }

    private static string NameUpdate(string service, long objectId, string name) => $"""
        <wfs:Update typeName="{service}:shared">
          <wfs:Property><wfs:ValueReference>name</wfs:ValueReference><wfs:Value>{name}</wfs:Value></wfs:Property>
          <fes:Filter><fes:ResourceId rid="{service}.shared.{objectId}"/></fes:Filter>
        </wfs:Update>
        """;

    private static string? ExpectedTokenOf(FeatureEditBatch batch) => batch.Preconditions.Single().ExpectedStateToken;

    private static FeatureEditResult UpdatedRows(FeatureEditBatch batch) => UpdatedRows(batch, writtenStateToken: null);

    private static FeatureEditResult UpdatedRows(FeatureEditBatch batch, string? writtenStateToken)
        => FeatureEditResult.Success(0, batch.Operations.Length, 0, updateResults:
        [
            .. batch.Operations.Select(operation =>
                EditOperationResult.Success(operation.Feature!.Value.Id) with { WrittenStateToken = writtenStateToken })
        ]);

    private static async Task<(int Status, string Body)> ExecuteCoHostedAsync(
        string actions,
        BatchRecordingTransaction transaction,
        FeatureMutationEventService? mutationEvents = null)
    {
        var provider = CreateCoHostedPublicationsProvider();
        var reader = CreateCoHostedFeatureReader(new Dictionary<(int, long), Feature>
        {
            [(10, 1)] = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "row1")),
            [(10, 2)] = Feature.Create(2, null, ImmutableDictionary<string, object?>.Empty.Add("name", "row2"))
        });
        var handler = CreateLoggedHandler(
            (provider, new RecordingTransactionalWriter(transaction), reader), NullLogger<Wfs20Handler>.Instance, mutationEvents);
        return await ExecuteWithLockServiceAsync(actions, (provider, handler), new InMemoryFeatureLockService());
    }

    private sealed class BatchRecordingTransaction(
        Func<FeatureEditBatch, FeatureEditResult> onApply) : IFeatureWriterTransaction
    {
        public List<FeatureEditBatch> Batches { get; } = [];

        public Task<FeatureEditResult> ApplyEditsAsync(
            int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
        {
            Batches.Add(editBatch);
            return Task.FromResult(onApply(editBatch));
        }

        public Task<FeatureWriterTransactionCommitOutcome> CommitAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(FeatureWriterTransactionCommitOutcome.Committed);

        public Task RollbackAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
