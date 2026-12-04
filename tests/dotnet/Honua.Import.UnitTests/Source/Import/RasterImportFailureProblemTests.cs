// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Import.RasterImport;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Import;

public sealed class RasterImportFailureProblemTests
{
    [UnitTest]
    public async Task FailedRaster_KeepsItsWarningsInTheProblem()
    {
        var result = RasterImportResult.CreateFailure(
            7, "dem", SupportedRasterFormat.GeoTiff, "The raster has no bands.", warnings: ["The file declares no coordinate system."]);
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        await using var body = new MemoryStream();
        context.Response.Body = body;

        await RasterImportFailureProblem.Create(context, result).ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status422UnprocessableEntity);
        using var problem = JsonDocument.Parse(body.ToArray());
        problem.RootElement.GetProperty("detail").GetString().Should().Be("The raster has no bands.");
        var warning = problem.RootElement.GetProperty("errors").EnumerateArray().Should().ContainSingle().Subject;
        warning.GetProperty("message").GetString().Should().Be("The file declares no coordinate system.");
    }
}
