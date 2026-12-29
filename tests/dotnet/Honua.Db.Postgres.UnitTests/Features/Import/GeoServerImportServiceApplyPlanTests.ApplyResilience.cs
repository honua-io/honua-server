// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoServerImportServiceApplyPlanTests
{
    [Fact]
    public async Task ImportConfigurationAsync_WithCountingHandler_PushesAmbientRecorderAndCountsAllHttpRequests()
    {
        var fixture = LoadFixture("CatalogApplySlice");
        using var countingHandler = new MigrationRequestCountingHandler(NullLogger<MigrationRequestCountingHandler>.Instance)
        {
            InnerHandler = new FixtureHttpHandler(fixture.Responses)
        };
        var service = CreateService(countingHandler, new RecordingLayerPublishingService(), new RecordingMigrationCatalogWriter());

        var result = await service.ImportConfigurationAsync(OpsApplyRequest(fixture));

        result.Success.Should().BeTrue();
        result.RunMetrics.Should().NotBeNull();
        result.RunMetrics!.Totals.SourceRequestCount.Should().NotBeNull();
        result.RunMetrics.Totals.SourceRequestCount!.Value.Should().BeGreaterThan(1);
        result.RunMetrics.Totals.BytesRead.Should().NotBeNull();
        result.RunMetrics.Totals.BytesRead!.Value.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task ScanSourceAsync_WithCountingHandler_PushesAmbientRecorderIntoScope()
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var sawRecorderCount = 0;
        using var observer = new AmbientRecorderObservingHandler(
            new FixtureHttpHandler(fixture.Responses),
            () => sawRecorderCount++);
        var service = CreateService(observer);

        var inventory = await service.ScanSourceAsync(new GeoServerDiscoveryRequest
        {
            GeoServerRestUrl = fixture.ServiceUrl,
            TimeoutSeconds = 5
        });

        inventory.Resources.Should().NotBeEmpty();
        sawRecorderCount.Should().BeGreaterThan(1);
    }

    [Fact]
    public async Task ImportConfigurationAsync_ApplyProgress_StaysMonotonicallyBoundedWithinPlanStepCount()
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var progress = new ListProgress<GeoServerImportProgress>();
        var service = CreateService(
            new FixtureHttpHandler(fixture.Responses),
            new RecordingLayerPublishingService(),
            new RecordingMigrationCatalogWriter());

        var result = await service.ImportConfigurationAsync(OpsApplyRequest(fixture), progress);

        result.Success.Should().BeTrue();
        var totalSteps = result.ApplyPlan!.Summary.TotalStepCount;
        totalSteps.Should().BeGreaterThan(0);

        var stepUpdates = progress.Values
            .Where(static item => item.CurrentPhase is not null &&
                item.CurrentPhase.StartsWith("Processed GeoServer migration step ", StringComparison.Ordinal))
            .ToArray();
        stepUpdates.Should().HaveCount(totalSteps);
        stepUpdates.Select(static item => item.ResourcesProcessed).Should().Equal(Enumerable.Range(1, totalSteps));
        stepUpdates.Select(static item => item.CurrentPhase)
            .Should().Equal(Enumerable.Range(1, totalSteps).Select(n => $"Processed GeoServer migration step {n} of {totalSteps}"));
        stepUpdates.Should().OnlyContain(item => item.PercentComplete <= 100d);

        var processedSequence = progress.Values.Select(static item => item.ResourcesProcessed).ToArray();
        processedSequence.Should().BeInAscendingOrder();
        progress.Values.Last().ResourcesProcessed.Should().Be(totalSteps);
        progress.Values.Last().EstimatedTotalResources.Should().Be(totalSteps);
        progress.Values.Last().PercentComplete.Should().Be(100d);
    }

    private sealed class AmbientRecorderObservingHandler(HttpMessageHandler innerHandler, Action onAmbientSeen)
        : DelegatingHandler(innerHandler)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (MigrationMetricsAmbient.Current is not null)
            {
                onAmbientSeen();
            }

            return base.SendAsync(request, cancellationToken);
        }
    }
}
