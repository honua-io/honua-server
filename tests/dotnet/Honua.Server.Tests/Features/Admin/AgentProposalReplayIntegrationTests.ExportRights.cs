// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Admin.Exports;
using Honua.Server.Features.Admin.Services;
using Honua.Server.Features.Admin.TileOperations;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class AgentProposalReplayIntegrationTests
{
    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/exports")]
    public async Task Export_RequesterThatLostAccessToTheLayerBeforeTheJobRuns_Fails()
    {
        var exportId = NewExportId();
        await using var scope = _fixture.Services.CreateAsyncScope();
        var key = await scope.ServiceProvider.GetRequiredService<IAdminApiKeyStore>().CreateAsync(
            exportId, ReaderAgent, DateTimeOffset.UtcNow.AddHours(1), "test", CancellationToken.None);
        _layerAccess.IsRefused = static _ => true;

        await _fixture.Services.GetRequiredService<ITileCacheJobService>().SubmitAsync(
            new TileOperationSubmission(LayerExport(exportId), exportId)
            {
                Requester = JobSecurityContextCapture.Capture(ApiKeyAuthenticationHandler.CreatePrincipal(key.Record)!, new RbacOptions())
            });

        (await WaitForExportAsync(exportId)).Should().Contain(ExportRequester.AccessLost);
    }

    private static TileOperationStartRequest LayerExport(string exportId) => new()
    {
        Operation = TileCacheExecutionSpecBuilder.ExportOperation,
        ExportId = exportId,
        ServiceId = WebAppFixture.TestServiceId,
        LayerId = WebAppFixture.TestLayerId,
        TileMatrixSetId = "WebMercatorQuad",
        MinZoom = 0,
        MaxZoom = 1,
    };
}
