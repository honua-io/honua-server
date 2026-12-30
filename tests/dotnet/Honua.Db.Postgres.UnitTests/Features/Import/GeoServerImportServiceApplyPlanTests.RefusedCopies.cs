// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Migration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoServerImportServiceApplyPlanTests
{
    [Theory]
    [InlineData(MigrationFeatureCopyStatus.Copied, 1, "Correct the source table and import again")]
    [InlineData(MigrationFeatureCopyStatus.AlreadyApplied, 0, "Correct the copy and import again")]
    public async Task ImportConfigurationAsync_CopyCannotBePublished_DiscardsOnlyAFreshCopyAndSaysWhatToCorrect(
        MigrationFeatureCopyStatus status, int discardedCopies, string advice)
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var publisher = new RecordingLayerPublishingService { PublishRefusal = "Primary key is required." };
        var catalogWriter = new RecordingMigrationCatalogWriter { FeatureCopyStatus = status };

        var result = await CreateService(new FixtureHttpHandler(fixture.Responses), publisher, catalogWriter)
            .ImportConfigurationAsync(OpsApplyRequest(fixture));

        LayerOutcomes(result).Should().Equal(("layer:ops:roads", "manual-review", null));
        result.ApplyExecution!.StepResults.Single(static step => step.SourceId == "layer:ops:roads")
            .Message.Should().Contain("Primary key is required.").And.Contain(advice);
        catalogWriter.DiscardedCopies.Should().BeEquivalentTo(catalogWriter.FeatureCopyRequests.Take(discardedCopies));
    }

    [Theory]
    [InlineData("unprocessable", "Unprocessable", "Geometry falls outside target CRS area of use.")]
    [InlineData("unknown", "Unknown", "Unexpected catalog publisher failure.")]
    [InlineData("unexpected", "layer-publish", "Transient database disconnect.")]
    public async Task ImportConfigurationAsync_PublishFailsAfterFreshCopy_LogsCauseAndDiscardsCopy(
        string failureKind, string expectedOperationToken, string expectedCause)
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var cause = BuildPublishFailure(failureKind, expectedCause);
        var logger = CreateEnabledImportLogger();
        var publisher = CreateFailingPublisher(cause);
        var catalogWriter = new RecordingMigrationCatalogWriter { FeatureCopyStatus = MigrationFeatureCopyStatus.Copied };

        var result = await CreateLoggedService(fixture, new LoggedServiceDependencies(publisher, catalogWriter, logger))
            .ImportConfigurationAsync(OpsApplyRequest(fixture));

        LayerOutcomes(result).Should().Equal(("layer:ops:roads", "failed", null));
        catalogWriter.DiscardedCopies.Should().BeEquivalentTo(catalogWriter.FeatureCopyRequests);
        AssertApplyStepFailedLogged(logger, expectedOperationToken, cause);
    }

    [Fact]
    public async Task ImportConfigurationAsync_UnprocessablePublishFailureAfterExistingCopy_LogsCauseAndRetainsCopy()
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var cause = new LayerPublishingException(LayerPublishingErrorKind.Unprocessable, "Area-of-use check rejected layer.");
        var logger = CreateEnabledImportLogger();
        var publisher = CreateFailingPublisher(cause);
        var catalogWriter = new RecordingMigrationCatalogWriter { FeatureCopyStatus = MigrationFeatureCopyStatus.AlreadyApplied };

        var result = await CreateLoggedService(fixture, new LoggedServiceDependencies(publisher, catalogWriter, logger))
            .ImportConfigurationAsync(OpsApplyRequest(fixture));

        LayerOutcomes(result).Should().Equal(("layer:ops:roads", "failed", null));
        catalogWriter.DiscardedCopies.Should().BeEmpty();
        AssertApplyStepFailedLogged(logger, "Unprocessable", cause);
    }

    [Fact]
    public async Task ImportConfigurationAsync_ConflictRecoveryLayerPublishingException_LogsCauseAndErrorKind()
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var linkFailure = new LayerPublishingException(LayerPublishingErrorKind.NotFound, "Existing layer 240 was deleted.");
        var logger = CreateEnabledImportLogger();
        var publisher = CreateConflictLinkFailurePublisher(linkFailure);
        var catalogWriter = new RecordingMigrationCatalogWriter { FeatureCopyStatus = MigrationFeatureCopyStatus.SourceMissing };

        var result = await CreateLoggedService(fixture, new LoggedServiceDependencies(publisher, catalogWriter, logger))
            .ImportConfigurationAsync(OpsApplyRequest(fixture));

        LayerOutcomes(result).Should().Equal(("layer:ops:roads", "failed", null));
        AssertApplyStepFailedLogged(logger, "conflict-recovery:NotFound", linkFailure);
    }

    private static Exception BuildPublishFailure(string failureKind, string message) => failureKind switch
    {
        "unprocessable" => new LayerPublishingException(LayerPublishingErrorKind.Unprocessable, message),
        "unknown" => new LayerPublishingException(LayerPublishingErrorKind.Unknown, message),
        _ => new InvalidOperationException(message)
    };

    private static ILogger<GeoServerImportService> CreateEnabledImportLogger()
    {
        var logger = Substitute.For<ILogger<GeoServerImportService>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        return logger;
    }

    private static ILayerPublishingService CreateFailingPublisher(Exception publishFailure)
    {
        var publisher = Substitute.For<ILayerPublishingService>();
        publisher.PublishLayerAsync(Arg.Any<string>(), Arg.Any<LayerPublishRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<PublishedLayerSummary>(publishFailure));
        return publisher;
    }

    private static ILayerPublishingService CreateConflictLinkFailurePublisher(Exception linkFailure)
    {
        var publisher = CreateFailingPublisher(
            new LayerPublishingException(LayerPublishingErrorKind.Conflict, "Layer already exists.", 240));
        publisher.FindLayerNameAsync(Arg.Any<string>(), 240, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("roads"));
        publisher.FindLayerAccessAsync(Arg.Any<string>(), Arg.Any<PublishedLayerReference>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<PublishedLayerAccess?>(new PublishedLayerAccess { Enabled = true }));
        publisher.LinkExistingLayerToServiceAsync(
                Arg.Any<string>(), 240, Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<PublishedLayerSummary?>(linkFailure));
        return publisher;
    }

    private static void AssertApplyStepFailedLogged(
        ILogger<GeoServerImportService> logger,
        string expectedOperationToken,
        Exception expectedException)
    {
        var logCalls = logger.ReceivedCalls()
            .Where(static call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(static call => call.GetArguments())
            .ToArray();

        logCalls.Should().ContainSingle(args =>
            (LogLevel)args[0]! == LogLevel.Error &&
            ((EventId)args[1]!).Id == 8019 &&
            ((EventId)args[1]!).Name == "ApplyStepFailed" &&
            args[2]!.ToString()!.Contains(expectedOperationToken, StringComparison.Ordinal) &&
            ReferenceEquals(args[3], expectedException));
    }

    private static GeoServerImportService CreateLoggedService(
        FixtureScenario fixture,
        LoggedServiceDependencies dependencies)
    {
        var httpClient = new HttpClient(new FixtureHttpHandler(fixture.Responses));
        var restClient = new GeoServerRestClient(
            httpClient,
            NullLogger<GeoServerRestClient>.Instance,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));
        var connectionProvider = Substitute.For<IDatabaseConnectionProvider>();
        connectionProvider.GetConnectionString().Returns("Host=localhost;Database=honua");
        var crsRegistry = Substitute.For<ICrsRegistry>();
#pragma warning disable CA2012 // NSubstitute records the setup call; each invocation receives a fresh ValueTask.
        crsRegistry.ResolveBySridAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => ValueTask.FromResult<CrsDefinition?>(callInfo.Arg<int>() switch
            {
                3857 => new CrsDefinition("http://www.opengis.net/def/crs/EPSG/0/3857", 3857, AxisOrder.EastNorth, false),
                4326 => new CrsDefinition("http://www.opengis.net/def/crs/EPSG/0/4326", 4326, AxisOrder.EastNorth, true),
                _ => null
            }));
#pragma warning restore CA2012

        return new GeoServerImportService(
            restClient,
            connectionProvider,
            crsRegistry,
            dependencies.Logger,
            layerPublishingService: dependencies.Publisher,
            catalogWriter: dependencies.CatalogWriter);
    }

    private sealed record LoggedServiceDependencies(
        ILayerPublishingService Publisher,
        IMigrationCatalogWriter CatalogWriter,
        ILogger<GeoServerImportService> Logger);
}
