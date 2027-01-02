// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Geometry.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.IO;
using Npgsql;
using NSubstitute;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Protocols.OgcClassic.UnitTests.Wfs20;

public sealed partial class Wfs20TransactionRegressionTests
{
    private const string TwoLayerUpdateBody = """
        <wfs:Update typeName="cities:layer1">
          <wfs:Property><wfs:ValueReference>name</wfs:ValueReference><wfs:Value>a</wfs:Value></wfs:Property>
          <fes:Filter><fes:ResourceId rid="cities.layer1.1"/></fes:Filter>
        </wfs:Update>
        <wfs:Update typeName="cities:layer2">
          <wfs:Property><wfs:ValueReference>name</wfs:ValueReference><wfs:Value>b</wfs:Value></wfs:Property>
          <fes:Filter><fes:ResourceId rid="cities.layer2.2"/></fes:Filter>
        </wfs:Update>
        """;

    [UnitTest]
    public Task HandleTransactionAsync_InsertWithGmlPointProperty_PopulatesPrimaryGeometryField()
        => AssertGmlPointPropertyIsStoredAsync(CreateSpatialSingleLayerProvider());

    [UnitTest]
    public Task HandleTransactionAsync_GmlPointPropertyWithoutDeclaredGeometryField_StoresGeometry()
        => AssertGmlPointPropertyIsStoredAsync(CreateSpatialAttributeOnlyProvider());

    private static async Task AssertGmlPointPropertyIsStoredAsync(TestMetadataV2GraphProvider provider)
    {
        var reader = CreateFeatureReader(new Dictionary<(int, long), Feature>());
        FeatureEditBatch? captured = null;
        var writer = new OutboxCapableRecordingWriter((_, batch) =>
        {
            captured = batch;
            return FeatureEditResult.Success(1, 0, 0, [101L], [EditOperationResult.Success(101)]);
        });
        var handler = CreateLoggedHandler((provider, writer, reader), NullLogger<Wfs20Handler>.Instance);

        const string action = """
            <wfs:Insert xmlns:gml="http://www.opengis.net/gml/3.2">
              <cities:cities>
                <cities:name>spatial-row</cities:name>
                <gml:pointProperty>
                  <gml:Point srsName="urn:ogc:def:crs:EPSG::4326"><gml:pos>37.8 -122.4</gml:pos></gml:Point>
                </gml:pointProperty>
              </cities:cities>
            </wfs:Insert>
            """;

        var (status, response) = await ExecuteAsync(action, provider, handler);

        status.Should().Be(StatusCodes.Status200OK, response);
        captured.Should().NotBeNull();
        var wkb = captured!.Value.Operations.Single().Feature!.Value.Geometry;
        wkb.Should().NotBeNullOrEmpty();
        var geom = new WKBReader().Read(wkb);
        geom.Coordinate.X.Should().BeApproximately(-122.4, 1e-6);
        geom.Coordinate.Y.Should().BeApproximately(37.8, 1e-6);
    }

    [UnitTest]
    public async Task HandleTransactionAsync_InsertWithUnknownGmlProperty_ReturnsBadRequest()
    {
        var provider = CreateSpatialSingleLayerProvider();
        var reader = CreateFeatureReader(new Dictionary<(int, long), Feature>());
        var writer = new OutboxCapableRecordingWriter((_, _) => throw new InvalidOperationException("should not write"));
        var handler = CreateLoggedHandler((provider, writer, reader), NullLogger<Wfs20Handler>.Instance);

        const string action = """
            <wfs:Insert xmlns:gml="http://www.opengis.net/gml/3.2">
              <cities:cities>
                <cities:name>bad-gml</cities:name>
                <gml:unknownTypo>unexpected</gml:unknownTypo>
              </cities:cities>
            </wfs:Insert>
            """;

        var (status, response) = await ExecuteAsync(action, provider, handler);

        status.Should().Be(StatusCodes.Status400BadRequest, response);
        writer.ApplyCount.Should().Be(0);
    }

    [UnitTest]
    public async Task HandleTransactionAsync_InsertWithXsiNilOne_StoresNullForStringAndIntegerFields()
    {
        var provider = CreateSpatialSingleLayerProvider();
        var reader = CreateFeatureReader(new Dictionary<(int, long), Feature>());
        FeatureEditBatch? captured = null;
        var writer = new OutboxCapableRecordingWriter((_, batch) =>
        {
            captured = batch;
            return FeatureEditResult.Success(1, 0, 0, [101L], [EditOperationResult.Success(101)]);
        });
        var handler = CreateLoggedHandler((provider, writer, reader), NullLogger<Wfs20Handler>.Instance);

        const string action = """
            <wfs:Insert xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
              <cities:cities>
                <cities:name xsi:nil="1"/>
                <cities:population xsi:nil="1"/>
              </cities:cities>
            </wfs:Insert>
            """;

        var (status, response) = await ExecuteAsync(action, provider, handler);

        status.Should().Be(StatusCodes.Status200OK, response);
        captured.Should().NotBeNull();
        var attrs = captured!.Value.Operations.Single().Feature!.Value.Attributes;
        attrs["name"].Should().BeNull();
        attrs["population"].Should().BeNull();
    }

    [UnitTest]
    public async Task HandleTransactionAsync_MultiLayerDatabaseException_LogsCauseWithLayerIdAndReturns500()
    {
        var provider = CreateMultiLayerProvider();
        var reader = CreateFeatureReader(new Dictionary<(int, long), Feature>
        {
            [(1, 1)] = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "old1")),
            [(2, 2)] = Feature.Create(2, null, ImmutableDictionary<string, object?>.Empty.Add("name", "old2"))
        });
        var dbFailure = new IOException("connection reset by peer");
        var tx = new RecordingWriterTransaction(layerId => layerId == 1
            ? FeatureEditResult.Success(0, 1, 0, updateResults: [EditOperationResult.Success(1)])
            : throw dbFailure);
        var writer = new RecordingTransactionalWriter(tx);

        var logger = new RecordingLogger<Wfs20Handler>();
        var handler = CreateLoggedHandler((provider, writer, reader), logger);

        var (status, response) = await ExecuteAsync(TwoLayerUpdateBody, provider, handler);

        status.Should().Be(StatusCodes.Status500InternalServerError, response);
        response.Should().Contain("ExceptionReport");
        tx.RollbackCount.Should().Be(1);
        logger.Entries.Should().Contain(entry =>
            entry.Level == LogLevel.Error &&
            ReferenceEquals(entry.Exception, dbFailure) &&
            entry.Message.Contains('2', StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task HandleTransactionAsync_ClosedConnectionOnSecondLayer_Returns500()
    {
        var provider = CreateMultiLayerProvider();
        var reader = CreateFeatureReader(new Dictionary<(int, long), Feature>
        {
            [(1, 1)] = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "old1")),
            [(2, 2)] = Feature.Create(2, null, ImmutableDictionary<string, object?>.Empty.Add("name", "old2"))
        });
        var tx = new RecordingWriterTransaction(layerId => layerId == 1
            ? FeatureEditResult.Success(0, 1, 0, updateResults: [EditOperationResult.Success(1)])
            : throw new ObjectDisposedException("connection"));
        var handler = CreateLoggedHandler((provider, new RecordingTransactionalWriter(tx), reader), NullLogger<Wfs20Handler>.Instance);

        var (status, response) = await ExecuteAsync(TwoLayerUpdateBody, provider, handler);

        status.Should().Be(StatusCodes.Status500InternalServerError, response);
        tx.RollbackCount.Should().Be(1);
    }

    public static TheoryData<Exception> LostDatabaseFailures => new()
    {
        new PostgresException("connection failure", "FATAL", "FATAL", "08006"),
        new ServiceUnavailableException("No database connection can be opened."),
    };

    [UnitTheory]
    [MemberData(nameof(LostDatabaseFailures))]
    public async Task HandleTransactionAsync_DatabaseLostOnSecondLayer_IsRetryable(Exception lostDatabase)
    {
        var provider = CreateMultiLayerProvider();
        var reader = CreateFeatureReader(new Dictionary<(int, long), Feature>
        {
            [(1, 1)] = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "old1")),
            [(2, 2)] = Feature.Create(2, null, ImmutableDictionary<string, object?>.Empty.Add("name", "old2"))
        });
        var tx = new RecordingWriterTransaction(layerId => layerId == 1
            ? FeatureEditResult.Success(0, 1, 0, updateResults: [EditOperationResult.Success(1)])
            : throw lostDatabase);
        var handler = CreateLoggedHandler((provider, new RecordingTransactionalWriter(tx), reader), NullLogger<Wfs20Handler>.Instance);

        var (status, response) = await ExecuteAsync(TwoLayerUpdateBody, provider, handler);

        status.Should().Be(StatusCodes.Status503ServiceUnavailable, response);
        tx.RollbackCount.Should().Be(1);
    }

    private static Wfs20Handler CreateLoggedHandler(
        (IMetadataV2GraphProvider Provider, IFeatureWriter Writer, IFeatureReader Reader) deps,
        ILogger<Wfs20Handler> logger,
        FeatureMutationEventService? mutationEvents = null)
    {
        var coordinateTransform = Substitute.For<ICoordinateTransformService>();
        var queryServices = new Wfs20QueryServices(
            deps.Reader,
            deps.Provider,
            Substitute.For<IFilterExpressionService>(),
            new Wfs20QueryParameterAdapter(NullLogger<Wfs20QueryParameterAdapter>.Instance),
            new QueryProcessor(Substitute.For<IFilterExpressionTranslator>(), deps.Reader, NullLogger<QueryProcessor>.Instance, deps.Provider),
            Options.Create(new Wfs20Options()),
            Substitute.For<IConfiguration>());
        var geometryValidator = Substitute.For<IGeometryValidator>();
        geometryValidator.ValidateWkb(Arg.Any<byte[]?>()).Returns(GeometryValidationResult.Success());
        geometryValidator.ValidateCompleteAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(GeometryValidationResult.Success()));
        var editServices = new Wfs20EditServices(
            deps.Writer,
            new Wfs20EditParameterAdapter(NullLogger<Wfs20EditParameterAdapter>.Instance),
            new EditProcessor(NullLogger<EditProcessor>.Instance),
            new FeatureMutationValidator(geometryValidator),
            mutationEvents ?? new FeatureMutationEventService(Substitute.For<IFeatureChangeEventPublisher>()),
            Options.Create(new LimitsOptions()));
        var spatialServices = new Wfs20SpatialServices(
            new OgcFeaturesGeometryServices(
                Substitute.For<IGeometryService>(),
                coordinateTransform,
                Options.Create(new LimitsOptions())),
            coordinateTransform,
            Substitute.For<ICrsRegistry>());
        return new Wfs20Handler(logger, queryServices, new Lazy<Wfs20EditServices>(editServices), spatialServices);
    }

    private static TestMetadataV2GraphProvider CreateSpatialAttributeOnlyProvider()
        => new TestMetadataV2GraphBuilder()
            .AddResource("res-cities", "cities", MetadataV2ObjectType.FeatureDataset, fields: CreateCitiesResource().SchemaFields,
                spatial: new MetadataV2ObjectSpatial
                {
                    GeometryType = MetadataV2GeometryType.Point,
                    SpatialReference = new MetadataV2SpatialReference { Srid = 4326, Crs = "EPSG:4326", IsGeographic = true }
                })
            .AddStorageBinding("bind-cities", "res-cities", "test.layers.1", storageLayerId: 1)
            .AddService("svc-cities", "cities", protocols: [MetadataV2ServiceProtocols.Wfs20])
            .AddPublication("pub-cities", "svc-cities", "res-cities", layerIndex: 0, storageBindingId: "bind-cities",
                publicationType: MetadataV2LayerType.OgcCollection)
            .BuildProvider();

    private static TestMetadataV2GraphProvider CreateSpatialSingleLayerProvider()
        => BuildSingleLayerProvider(CreateResourceWithFields(
            "cities",
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, SemanticRoles = ["id.primary"] },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true, Editable = true },
            new MetadataV2Field { Name = "population", Type = MetadataV2FieldType.Integer, Nullable = true, Editable = true },
            new MetadataV2Field { Name = "geom", Type = MetadataV2FieldType.Geometry, Nullable = true, Editable = true }));
}
