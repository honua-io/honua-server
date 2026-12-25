// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Tiles.PMTiles;
using Honua.Infrastructure.Progress;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class AdminResponseContentTests
{
    private const string StoredLinkHost = "stored.example";
    private const string ProxyLink = "/api/v1/tiles/pmtiles/published-file";

    [IntegrationTheory]
    [InlineData(nameof(OperationType.PMTilesPublish))]
    [InlineData(nameof(OperationType.Export))]
    [InlineData(nameof(OperationType.Print))]
    [Endpoint("GET /api/v1/admin/operations/{operationId}")]
    [Endpoint("GET /api/v1/admin/operations/type/{operationType}")]
    [Endpoint("GET /api/v1/admin/operations/active")]
    public async Task OperationStatus_StoredFileLink_IsPartOfTheFullAdministratorView(string type)
    {
        var operation = OperationWithStoredLink(type);
        await StoreAsync(operation);
        using var key = await CreateKeyClientAsync("admin:read");

        foreach (var path in new[] { $"operations/{operation.OperationId}", $"operations/type/{type}", "operations/active" })
        {
            (await ReadAsync(_admin, path)).Should().Contain(operation.OperationId).And.Contain(StoredLinkHost, path);
            (await ReadAsync(key, path)).Should().Contain(operation.OperationId).And.NotContain(StoredLinkHost, path);
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/tile-operations/jobs/{jobId}")]
    public async Task TileJobStatus_ProxiedArchive_KeepsTheLinkThatAppliesTheCallersReadAccess()
    {
        var operation = TileOperation(PMTilesUrlStrategy.RangeProxy, ProxyLink);
        await StoreAsync(operation);
        using var key = await CreateKeyClientAsync("admin:read");

        foreach (var client in new[] { _admin, key })
        {
            (await ReadAsync(client, $"tile-operations/jobs/{operation.JobId}")).Should().Contain(ProxyLink);
        }
    }

    private Task StoreAsync<TProgress>(TProgress progress)
        where TProgress : class, IOperationProgress
        => _app.GetService<IUniversalProgressStore>().SetProgressAsync(progress.OperationId, progress);

    private static IOperationProgress OperationWithStoredLink(string type) => type switch
    {
        nameof(OperationType.Export) => new ExportProgress
        {
            JobId = $"export-{Guid.NewGuid():N}",
            Format = "csv",
            ServiceName = WebAppFixture.TestServiceId,
            ServiceLayerIndex = 0,
            Status = OperationStatus.Processing,
            StartedAt = DateTimeOffset.UtcNow,
            DownloadUrl = $"https://{StoredLinkHost}/export.csv",
        },
        nameof(OperationType.Print) => new PrintProgress
        {
            JobId = $"print-{Guid.NewGuid():N}",
            Format = "pdf",
            TemplateName = "letter",
            Status = OperationStatus.Processing,
            StartedAt = DateTimeOffset.UtcNow,
            DownloadUrl = $"https://{StoredLinkHost}/map.pdf",
        },
        _ => TileOperation(PMTilesUrlStrategy.PublicUrl, $"https://{StoredLinkHost}/published-file") with
        {
            DownloadUrl = $"https://{StoredLinkHost}/archive-file",
        },
    };

    private static TileOperationProgress TileOperation(PMTilesUrlStrategy strategy, string accessUrl)
        => TileOperationProgress.CreateInitial(
            $"publish-{Guid.NewGuid():N}", "publish", WebAppFixture.TestServiceId, 0, "WebMercatorQuad") with
        {
            Status = OperationStatus.Processing,
            PublishedArtifact = PublishedArchive(strategy) with { AccessUrl = accessUrl },
        };
}
