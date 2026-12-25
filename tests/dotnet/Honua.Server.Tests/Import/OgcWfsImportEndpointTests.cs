// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Db.Postgres.Features.Migration;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Import;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class OgcWfsImportEndpointTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new();
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.Client;
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/ogc-wfs/start")]
    public async Task Import_UnownedTarget_Returns409AfterValidation()
    {
        var service = Substitute.For<IOgcWfsImportService>();
        service.ImportFeaturesAsync(Arg.Any<OgcWfsImportRequest>(), Arg.Any<CancellationToken>())
            .Returns(new OgcWfsImportResult
            {
                Success = false,
                SourceServiceUrl = "https://example.com/wfs",
                Manifest = new MigrationManifestArtifact
                {
                    SourceKind = "ogc-wfs",
                    Source = new MigrationSourceIdentity { DisplayName = "WFS", BaseUrl = "https://example.com/wfs", ServiceType = "WFS" },
                    Summary = new MigrationManifestSummary()
                },
                ParityEvidence = new MigrationParityEvidenceArtifact
                {
                    SourceKind = "ogc-wfs",
                    Source = new MigrationSourceIdentity { DisplayName = "WFS", BaseUrl = "https://example.com/wfs", ServiceType = "WFS" },
                    OverallState = "fail",
                    Summary = "Unowned target refused.",
                    CutoverReadiness = new MigrationCutoverReadinessSummary { State = "fail" }
                },
                ErrorCode = ImportTableOwnershipException.Code,
                ErrorMessage = ImportTableOwnershipException.CreateSafeMessage("honua_data.roads")
            });
        var fixture = new WebAppFixture().ReplaceService<IOgcWfsImportService>(service);
        await fixture.InitializeAsync();
        try
        {
            using var invalid = await fixture.Client.PostAsJsonAsync("/api/v1/admin/import/ogc-wfs/start", new { });
            invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            await service.DidNotReceive().ImportFeaturesAsync(Arg.Any<OgcWfsImportRequest>(), Arg.Any<CancellationToken>());

            using var response = await fixture.Client.PostAsJsonAsync("/api/v1/admin/import/ogc-wfs/start", new { ServiceUrl = "https://example.com/wfs", ApplyMode = true, OverwriteExisting = true, MovedFromServiceUrl = "https://old.example/wfs", TargetSchema = "honua_data" });
            var payload = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.Conflict, payload);
            payload.Should().Contain(ImportTableOwnershipException.Code).And.Contain("honua_data.roads");
            await service.Received(1).ImportFeaturesAsync(
                Arg.Is<OgcWfsImportRequest>(request => request.MovedFromServiceUrl == "https://old.example/wfs"), Arg.Any<CancellationToken>());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTheory]
    [Endpoint("POST /api/v1/admin/import/ogc-wfs/start")]
    [InlineData(0)]
    [InlineData(int.MaxValue)]
    public async Task Start_WithTimeoutOutOfRange_ReturnsBadRequest(int seconds)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/import/ogc-wfs/start",
            new { ServiceUrl = "https://example.com/wfs", DryRun = true, RequestTimeoutSeconds = seconds });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("requestTimeoutSeconds must be");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/ogc-wfs/start")]
    public async Task Start_WithMissingServiceUrl_ReturnsBadRequest()
    {
        var response = await _client.PostAsJsonAsync("/api/v1/admin/import/ogc-wfs/start", new
        {
            DryRun = true
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("serviceUrl is required.");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/ogc-wfs/start")]
    public async Task Import_AllSelectedTypesSkipped_ReturnsUnprocessableEntity()
    {
        var service = Substitute.For<IOgcWfsImportService>();
        service.ImportFeaturesAsync(Arg.Any<OgcWfsImportRequest>(), Arg.Any<CancellationToken>())
            .Returns(BuildResult(new WfsResultSpec { Planned = 2, Skipped = 2 }));
        await using var fixture = new WebAppFixture().ReplaceService<IOgcWfsImportService>(service);
        await fixture.InitializeAsync();

        using var response = await fixture.Client.PostAsJsonAsync(
            "/api/v1/admin/import/ogc-wfs/start",
            new { ServiceUrl = "https://example.com/wfs", ApplyMode = true, TargetSchema = "honua_data" });

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/ogc-wfs/start")]
    public Task Start_WithRelativeMovedFromServiceUrl_ReturnsBadRequest()
        => AssertMoveRefusedAsync(new { ServiceUrl = "https://example.com/wfs", MovedFromServiceUrl = "old-address", OverwriteExisting = true, DryRun = true });

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/ogc-wfs/start")]
    public Task Start_WithMovedFromServiceUrlButNoOverwrite_ReturnsBadRequest()
        => AssertMoveRefusedAsync(
            new { ServiceUrl = "https://example.com/wfs", MovedFromServiceUrl = "https://old.example/wfs", OverwriteExisting = false, DryRun = true });

    private async Task AssertMoveRefusedAsync(object request)
    {
        using var response = await _client.PostAsJsonAsync("/api/v1/admin/import/ogc-wfs/start", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("movedFromServiceUrl");
    }

    [IntegrationTheory]
    [InlineData(ImportTableOwnershipException.Code)]
    [InlineData(WfsTargetTableTakenException.Code)]
    [InlineData(WfsPublishedContractException.Code)]
    [Endpoint("POST /api/v1/admin/import/ogc-wfs/start")]
    public async Task Import_PartialImportWithTargetConflict_ReturnsConflict(string errorCode)
    {
        var service = Substitute.For<IOgcWfsImportService>();
        service.ImportFeaturesAsync(Arg.Any<OgcWfsImportRequest>(), Arg.Any<CancellationToken>())
            .Returns(BuildResult(new WfsResultSpec
            {
                PartiallySucceeded = true,
                Planned = 2,
                Imported = 1,
                Skipped = 1,
                ErrorCode = errorCode,
            }));
        await using var fixture = new WebAppFixture().ReplaceService<IOgcWfsImportService>(service);
        await fixture.InitializeAsync();

        using var response = await fixture.Client.PostAsJsonAsync(
            "/api/v1/admin/import/ogc-wfs/start",
            new { ServiceUrl = "https://example.com/wfs", ApplyMode = true, OverwriteExisting = true, TargetSchema = "honua_data" });
        var payload = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, payload);
        payload.Should().Contain(errorCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/ogc-wfs/start")]
    public async Task Import_PublishedLayerNotRefreshed_ReturnsServerError()
    {
        var service = Substitute.For<IOgcWfsImportService>();
        service.ImportFeaturesAsync(Arg.Any<OgcWfsImportRequest>(), Arg.Any<CancellationToken>())
            .Returns(BuildResult(new WfsResultSpec { Planned = 1, Imported = 1, ErrorCode = ImportFailureCodes.PublishedLayerNotRefreshed }));
        await using var fixture = new WebAppFixture().ReplaceService<IOgcWfsImportService>(service);
        await fixture.InitializeAsync();

        using var response = await fixture.Client.PostAsJsonAsync(
            "/api/v1/admin/import/ogc-wfs/start",
            new { ServiceUrl = "https://example.com/wfs", ApplyMode = true, OverwriteExisting = true, TargetSchema = "honua_data" });

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError, await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/ogc-wfs/start")]
    public async Task ServerImporter_RefreshesTheLayersOfTheTableItReplaced()
        => (await RefreshRoadsAsync(() => [])).Should().BeTrue();

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/ogc-wfs/start")]
    public async Task ServerImporter_FailedRefresh_IsReportedToTheImport()
        => (await RefreshRoadsAsync(() => throw new InvalidOperationException("refresh failed"))).Should().BeFalse();

    private static async Task<bool> RefreshRoadsAsync(Func<IReadOnlyList<MaterializedFeatureRefreshResult>> refresh)
    {
        var publishing = Substitute.For<ILayerPublishingService>();
        publishing.RefreshMaterializedFeaturesForSourceTableAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => refresh());
        await using var fixture = new WebAppFixture().ReplaceService<ILayerPublishingService>(publishing);
        await fixture.InitializeAsync();
        using var scope = fixture.Services.CreateScope();
        var importer = (OgcWfsImportService)scope.ServiceProvider.GetRequiredService<IOgcWfsImportService>();

        var refreshed = await importer.RefreshPublishedLayers!(new("honua_data", "wfs_roads"));

        await publishing.Received(1).RefreshMaterializedFeaturesForSourceTableAsync(
            Arg.Any<string>(), "honua_data", "wfs_roads", Arg.Any<CancellationToken>());
        return refreshed;
    }

    private sealed record WfsResultSpec
    {
        public bool Success { get; init; }

        public bool PartiallySucceeded { get; init; }

        public int Planned { get; init; }

        public int Imported { get; init; }

        public int Skipped { get; init; }

        public string? ErrorCode { get; init; }
    }

    private static OgcWfsImportResult BuildResult(WfsResultSpec spec) => new()
    {
        Success = spec.Success,
        PartiallySucceeded = spec.PartiallySucceeded,
        SourceServiceUrl = "https://example.com/wfs",
        FeatureTypesPlanned = spec.Planned,
        FeatureTypesImported = spec.Imported,
        FeatureTypesSkipped = spec.Skipped,
        ErrorCode = spec.ErrorCode,
        ErrorMessage = spec.ErrorCode is null
            ? "No selected feature type was imported; see the per-feature-type warnings."
            : ImportTableOwnershipException.CreateSafeMessage("honua_data.roads"),
        Manifest = new MigrationManifestArtifact
        {
            SourceKind = "ogc-wfs",
            Source = new MigrationSourceIdentity { DisplayName = "WFS", BaseUrl = "https://example.com/wfs", ServiceType = "WFS" },
            Summary = new MigrationManifestSummary()
        },
        ParityEvidence = new MigrationParityEvidenceArtifact
        {
            SourceKind = "ogc-wfs",
            Source = new MigrationSourceIdentity { DisplayName = "WFS", BaseUrl = "https://example.com/wfs", ServiceType = "WFS" },
            OverallState = "fail",
            Summary = "WFS import incomplete.",
            CutoverReadiness = new MigrationCutoverReadinessSummary { State = "fail" }
        }
    };
}
