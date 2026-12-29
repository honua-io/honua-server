// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Services;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

public sealed class OgcWave4HardeningTests
{
    [UnitTest]
    public void ConvertGeoJsonToSimpleGeometry_ClockwisePolygon_NormalizesExteriorRingToCcw()
    {
        var sut = CreateGeometryServices();
        const string cwPolygon = """{"type":"Polygon","coordinates":[[[0,0],[0,10],[10,10],[10,0],[0,0]]]}""";

        var result = sut.ConvertGeoJsonToSimpleGeometry(cwPolygon, AxisOrder.EastNorth);

        result.Should().NotBeNull();
        var reader = new GeoJsonReader();
        var polygon = reader.Read<Polygon>($"{{\"type\":\"Polygon\",\"coordinates\":{result!.CoordinatesJson}}}");
        Orientation.IsCCW(polygon.ExteriorRing.CoordinateSequence).Should().BeTrue();
    }

    [UnitTest]
    public void ConvertGeoJsonToSimpleGeometry_OverflowingNumber_ReturnsNullInsteadOfThrowing()
    {
        var sut = CreateGeometryServices();

        var result = sut.ConvertGeoJsonToSimpleGeometry(
            """{"type":"Point","coordinates":[1e400,0]}""",
            AxisOrder.EastNorth);

        result.Should().BeNull();
    }

    [UnitTheory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    public void OgcFeatureIdentifierResolver_NonFiniteDoublePublicId_ProducesNoLiteralMatch(string idLiteral)
    {
        var resource = new MetadataV2Object
        {
            SchemaFields =
            [
                new MetadataV2Field
                {
                    Name = "score_id",
                    Type = MetadataV2FieldType.Double,
                    SemanticRoles = ["id.primary"]
                }
            ]
        };

        var translator = Substitute.For<IFilterExpressionTranslator>();

        var ok = OgcFeatureIdentifierResolver.TryCreateIdsFilter(
            idLiteral, resource, translator, out var objectIds, out var sqlFilter, out var error);

        ok.Should().BeTrue();
        error.Should().BeNull();
        objectIds.Should().BeNull();
        sqlFilter.Should().NotBeNull();
        sqlFilter!.Sql.Should().Be("FALSE");
        translator.DidNotReceiveWithAnyArgs().Translate(default!, default!);
    }

    [UnitTest]
    public void FeatureIdConverter_NonFiniteDoubleWrite_DoesNotThrow()
    {
        var feature = new GeoJsonFeature { Id = double.NaN };

        var json = JsonSerializer.Serialize(feature);

        json.Should().Contain("\"NaN\"");
    }

    [UnitTest]
    public async Task MapDeleteFailure_UnexpectedProviderError_DoesNotLeakRawErrorMessage()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Response.Body = new MemoryStream();
        var deleteResult = EditOperationResult.Failure("Npgsql.PostgresException: relation honua.secret_tbl violates constraint", 500);

        var result = OgcFeaturesCrudHandler.MapDeleteFailure(context, deleteResult, "42");
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        body.Should().NotContain("secret_tbl");
        body.Should().NotContain("PostgresException");
    }

    private static OgcFeaturesGeometryServices CreateGeometryServices()
    {
        var options = Options.Create(new LimitsOptions());
        var geometryService = new Honua.Infrastructure.Services.GeometryService(options);
        return new OgcFeaturesGeometryServices(
            geometryService,
            Substitute.For<ICoordinateTransformService>(),
            options);
    }
}
