// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Tiles;
using Honua.Server.Features.Protocols.Cog;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Cog;

[Protocol(TestProtocols.Cog)]
public sealed class CogUnsupportedProblemWriterTests
{
    [UnitTest]
    public async Task CreateAsync_WithNativeGeoprocessingWorker_OffersGdalPromotion()
    {
        using var problem = await WriteUnsupportedCrsAsync(RuntimeProfiles.Native);

        problem.RootElement.GetProperty("promotion").GetProperty("processId").GetString()
            .Should().Be(CogSupportMatrix.DefaultPromotionProcessId);
    }

    [UnitTest]
    public async Task CreateAsync_WithManagedWorkerOnly_OmitsGdalPromotion()
    {
        using var problem = await WriteUnsupportedCrsAsync(RuntimeProfiles.Managed);

        problem.RootElement.GetProperty("status").GetInt32().Should().Be(StatusCodes.Status422UnprocessableEntity);
        problem.RootElement.TryGetProperty("promotion", out _).Should().BeFalse();
    }

    private static Task<JsonDocument> WriteUnsupportedCrsAsync(string runtimeProfile)
    {
        var workloads = Substitute.For<IExecutionJobDefinitionRegistry>();
        workloads.ListAsync(Arg.Any<CancellationToken>()).Returns(
        [
            new ExecutionJobDefinition
            {
                WorkloadId = "geoprocessing",
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "aws-batch",
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadName = "geoprocessing",
                RuntimeProfile = runtimeProfile,
            },
        ]);
        var writer = new CogUnsupportedProblemWriter(new NativeGeoprocessingWorkers(new RuntimeProfileAvailability(workloads)));
        return WriteAsync(writer, CogSupportMatrix.UnregisteredTileMatrixSet("Unknown", new TileMatrixSetRegistry(Options.Create(new TileMatrixSetDefinitionOptions()))));
    }

    private static async Task<JsonDocument> WriteAsync(CogUnsupportedProblemWriter writer, CogSupportEvaluation evaluation)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
        };
        context.Response.Body = new MemoryStream();

        var result = await writer.CreateAsync(context, evaluation, StatusCodes.Status422UnprocessableEntity);
        await result.ExecuteAsync(context);

        context.Response.Body.Position = 0;
        return await JsonDocument.ParseAsync(context.Response.Body);
    }
}
