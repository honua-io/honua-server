// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Temporal.Abstractions;
using Honua.Core.Features.Temporal.Domain;
using Honua.Core.Features.Temporal.Services;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Core.Tests.Features.Temporal;

public sealed class TemporalRollbackRunnerTests
{
    private const int StorageLayerId = 7;

    private readonly ITemporalHistoryStore _historyStore = Substitute.For<ITemporalHistoryStore>();
    private readonly IChangeTracker _changeTracker = Substitute.For<IChangeTracker>();
    private readonly IFeatureWriter _writer = Substitute.For<IFeatureWriter>();
    private readonly ITemporalRollbackAnnouncer _announcer = Substitute.For<ITemporalRollbackAnnouncer>();

    public TemporalRollbackRunnerTests()
    {
        _changeTracker.GetCommittedGenerationAsync(Arg.Any<CancellationToken>()).Returns(10L);
        _historyStore.MeasureRollbackAsync(Arg.Any<TemporalGenerationWindow>(), Arg.Any<CancellationToken>())
            .Returns(TemporalRollbackScope.Empty);
        FeaturesToRestore(Inserted(42));
        WriterReturns(FeatureEditResult.Success(0, 0, 1));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task CorrectiveJob_RestoresEachFeatureInOneBatchAndEvictsTheLayer()
    {
        FeaturesToRestore(Deleted(41), Inserted(42), Updated(43));

        await RunJobAsync();

        var batch = AppliedBatches().Should().ContainSingle().Subject;
        batch.RollbackOnFailure.Should().BeTrue();
        batch.Operations.Select(operation => (operation.Kind, operation.ObjectId ?? operation.Feature!.Value.Id)).Should().Equal(
            (FeatureEditOperationKind.Delete, 42L),
            (FeatureEditOperationKind.Update, 43L),
            (FeatureEditOperationKind.Create, 41L));
        batch.Operations[2].Feature!.Value.CreateUnderOwnId.Should().BeTrue();
        await _announcer.Received(1).InvalidateAsync(Arg.Any<TemporalRollbackSubmission>());
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task CorrectiveJob_WhenNoFeatureDiffersAnyMore_SucceedsWithoutWriting()
    {
        FeaturesToRestore();

        await RunJobAsync();

        AppliedBatches().Should().BeEmpty();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task CorrectiveJob_WhenTheWriterRollsTheEditsBack_FailsWithTheReason()
    {
        WriterReturns(FeatureEditResult.Rollback(deleteResults: [EditOperationResult.Failure("Feature 42 is locked", objectId: 42L)]));

        (await FluentActions.Awaiting(RunJobAsync).Should().ThrowAsync<TemporalRollbackIncompleteException>())
            .WithMessage("*no feature was changed*Feature 42 is locked*");
        await _announcer.DidNotReceive().InvalidateAsync(Arg.Any<TemporalRollbackSubmission>());
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task CorrectiveJob_WhenTheCommitOutcomeIsUnknown_FailsAndEvictsTheLayer()
    {
        WriterReturns(FeatureEditResult.FailureWithUnknownCommitOutcome(
            deleteResults: [EditOperationResult.FailureWithUnknownCommitOutcome("Transaction commit outcome is unknown.", objectId: 42L)]));

        await FluentActions.Awaiting(RunJobAsync).Should().ThrowAsync<TemporalRollbackIncompleteException>();
        await _announcer.Received(1).InvalidateAsync(Arg.Any<TemporalRollbackSubmission>());
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task CorrectiveJob_WhenTheWriterThrowsAfterApplying_FailsAsUnconfirmedAndEvictsTheLayer()
    {
        _writer.ApplyEditsAsync(default, default, default)
            .ThrowsAsyncForAnyArgs(new InvalidOperationException("recording failed"));

        (await FluentActions.Awaiting(RunJobAsync).Should().ThrowAsync<TemporalRollbackIncompleteException>())
            .WithMessage("*some may have been applied*");
        await _announcer.Received(1).InvalidateAsync(Arg.Any<TemporalRollbackSubmission>());
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task CorrectiveJob_WhenTheLayerStillDiffersAfterwards_Fails()
    {
        _historyStore.MeasureRollbackAsync(Arg.Any<TemporalGenerationWindow>(), Arg.Any<CancellationToken>())
            .Returns(new TemporalRollbackScope { DifferingFeatures = 2 });

        await FluentActions.Awaiting(RunJobAsync).Should().ThrowAsync<TemporalRollbackIncompleteException>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task CorrectiveJob_WhenHistoryIsCompactedPastTheTarget_FailsWithoutWriting()
    {
        _changeTracker.GetCompactedThroughGenerationAsync(Arg.Any<CancellationToken>()).Returns(6L);

        await FluentActions.Awaiting(RunJobAsync).Should().ThrowAsync<TemporalValidationException>();
        AppliedBatches().Should().BeEmpty();
    }

    private async Task RunJobAsync()
    {
        TemporalCorrectiveJob? job = null;
        var jobSink = Substitute.For<ITemporalCorrectiveJobSink>();
        jobSink.SubmitAsync(Arg.Do<TemporalCorrectiveJob>(submitted => job = submitted), Arg.Any<CancellationToken>())
            .Returns(("temporal-test", "Queued"));
        var services = new ServiceCollection();
        services.AddScoped(_ => new TemporalRollbackExecution(new TemporalRollbackDependencies
        {
            HistoryStore = _historyStore,
            FeatureWriter = _writer,
            ChangeTracker = _changeTracker,
            Announcer = _announcer
        }));
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var runner = new TemporalRollbackRunner(jobSink, provider.GetRequiredService<IServiceScopeFactory>());

        await runner.SubmitRollbackAsync(new TemporalRollbackSubmission
        {
            ServiceId = "svc",
            LayerId = 0,
            StorageLayerId = StorageLayerId,
            Publication = new MetadataV2Layer
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "pub", Name = "layer" },
                ServiceId = "svc",
                ResourceId = "res",
                LayerIndex = 0
            },
            Resource = new MetadataV2Object { Metadata = new MetadataV2ObjectMetadata { Id = "res", Name = "layer" } },
            Target = new ResolvedTemporalCheckpoint(TemporalCheckpoint.ForGeneration(5L), 5L)
        });
        await job!.Work(CancellationToken.None);
    }

    private void FeaturesToRestore(params TemporalRollbackFeature[] features)
        => _historyStore.GetRollbackFeaturesAsync(new TemporalGenerationWindow(StorageLayerId, 5L, 10L), Arg.Any<CancellationToken>())
            .Returns(features);

    private void WriterReturns(FeatureEditResult result)
        => _writer.ApplyEditsAsync(default, default, default).ReturnsForAnyArgs(result);

    private IEnumerable<FeatureEditBatch> AppliedBatches()
        => _writer.ReceivedCalls()
            .Where(static call => call.GetMethodInfo().Name == nameof(IFeatureWriter.ApplyEditsAsync))
            .Select(static call => (FeatureEditBatch)call.GetArguments()[1]!);

    private static TemporalRollbackFeature Inserted(long objectId)
        => new() { ObjectId = objectId, ExistedAtCheckpoint = false, ExistsNow = true };

    private static TemporalRollbackFeature Updated(long objectId)
        => new() { ObjectId = objectId, ExistedAtCheckpoint = true, ExistsNow = true, Attributes = EmptyAttributes() };

    private static TemporalRollbackFeature Deleted(long objectId)
        => new() { ObjectId = objectId, ExistedAtCheckpoint = true, ExistsNow = false, Attributes = EmptyAttributes() };

    private static JsonElement EmptyAttributes()
    {
        using var document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }
}
