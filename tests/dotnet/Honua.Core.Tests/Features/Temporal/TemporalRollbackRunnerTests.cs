// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Temporal.Abstractions;
using Honua.Core.Features.Temporal.Domain;
using Honua.Core.Features.Temporal.Services;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Core.Tests.Features.Temporal;

public sealed class TemporalRollbackRunnerTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SubmitRollbackAsync_WhenScopeFactoryProvided_ResolvesWriterFromNewScope()
    {
        var historyStore = Substitute.For<ITemporalHistoryStore>();
        var changeTracker = Substitute.For<IChangeTracker>();
        var requestWriter = Substitute.For<IFeatureWriter>();
        var backgroundWriter = Substitute.For<IFeatureWriter>();
        var jobSink = Substitute.For<ITemporalCorrectiveJobSink>();
        changeTracker.GetCommittedGenerationAsync(Arg.Any<CancellationToken>()).Returns(10L);
        historyStore.GetChangesInWindowAsync(7, 5L, 10L, 0L, 1000, Arg.Any<CancellationToken>())
            .Returns([new TemporalChangeRecord(6L, 42L, TemporalChangeKind.Insert, DateTimeOffset.UtcNow, Attribution: null)]);
        TemporalCorrectiveJob? capturedJob = null;
        jobSink.SubmitAsync(Arg.Do<TemporalCorrectiveJob>(job => capturedJob = job), Arg.Any<CancellationToken>())
            .Returns(("temporal-test", "Queued"));
        backgroundWriter.ApplyEditsAsync(default, default, default).ReturnsForAnyArgs(FeatureEditResult.Success(0, 0, 1));
        var services = new ServiceCollection();
        services.AddScoped<IFeatureWriter>(_ => backgroundWriter);
        await using var rootProvider = services.BuildServiceProvider();
        var runner = new TemporalRollbackRunner(new TemporalRollbackDependencies
        {
            HistoryStore = historyStore,
            FeatureWriter = requestWriter,
            ChangeTracker = changeTracker,
            JobSink = jobSink,
            ScopeFactory = rootProvider.GetRequiredService<IServiceScopeFactory>()
        });
        var target = new ResolvedTemporalCheckpoint(TemporalCheckpoint.ForGeneration(5L), 5L);

        await runner.SubmitRollbackAsync("svc", 0, 7, target, "rollback");
        capturedJob.Should().NotBeNull();
        await capturedJob!.Work(CancellationToken.None);

        requestWriter.ReceivedCalls().Should().BeEmpty();
        var call = backgroundWriter.ReceivedCalls()
            .Single(static c => c.GetMethodInfo().Name == nameof(IFeatureWriter.ApplyEditsAsync));
        call.GetArguments()[0].Should().Be(7);
        var batch = call.GetArguments()[1].Should().BeOfType<FeatureEditBatch>().Subject;
        batch.Deletes.Should().Equal(42L);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task CorrectiveJob_WhenTheWriterRollsTheEditsBack_Fails()
    {
        var historyStore = Substitute.For<ITemporalHistoryStore>();
        var changeTracker = Substitute.For<IChangeTracker>();
        var writer = Substitute.For<IFeatureWriter>();
        var jobSink = Substitute.For<ITemporalCorrectiveJobSink>();
        changeTracker.GetCommittedGenerationAsync(Arg.Any<CancellationToken>()).Returns(10L);
        historyStore.GetChangesInWindowAsync(7, 5L, 10L, 0L, 1000, Arg.Any<CancellationToken>())
            .Returns([new TemporalChangeRecord(6L, 42L, TemporalChangeKind.Insert, DateTimeOffset.UtcNow, Attribution: null)]);
        writer.ApplyEditsAsync(default, default, default).ReturnsForAnyArgs(FeatureEditResult.Rollback(deleteResults: [EditOperationResult.Failure("Feature 42 not found", objectId: 42L)]));
        TemporalCorrectiveJob? job = null;
        jobSink.SubmitAsync(Arg.Do<TemporalCorrectiveJob>(submitted => job = submitted), Arg.Any<CancellationToken>())
            .Returns(("temporal-test", "Queued"));
        var runner = new TemporalRollbackRunner(historyStore, writer, changeTracker, jobSink);

        await runner.SubmitRollbackAsync(
            "svc", 0, 7, new ResolvedTemporalCheckpoint(TemporalCheckpoint.ForGeneration(5L), 5L), "rollback");
        var run = () => job!.Work(CancellationToken.None);

        await run.Should().ThrowAsync<TemporalRollbackIncompleteException>();
    }
}
