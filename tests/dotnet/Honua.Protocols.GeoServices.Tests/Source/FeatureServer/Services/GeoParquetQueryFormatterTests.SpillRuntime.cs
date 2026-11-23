// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Apache.Arrow;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Infrastructure.Services;
using Honua.TestKit.Attributes;
using Honua.Tests.ParquetUnitSupport;
using static Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services.FormatterTestResources;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services;

public sealed partial class GeoParquetQueryFormatterTests
{
    public enum SpillStatus { Open = 0, Pending = 1 }

    [UnitTest]
    public async Task FormatAsGeoParquetStreamAsync_HilbertSpill_InfersRuntimeTypesInSortedOrder()
    {
        var small = Feature.Create(1, CreatePointWkb(9, 9), ImmutableDictionary<string, object?>.Empty.Add("extra", 1));
        var large = Feature.Create(2, CreatePointWkb(0, 0),
            ImmutableDictionary<string, object?>.Empty.Add("extra", 2147483648L));

        // One of the two source orders differs from the Hilbert order, so source-order
        // inference would pick the other column type for it.
        foreach (var features in new[] { ImmutableArray.Create(small, large), ImmutableArray.Create(large, small) })
        {
            var (spill, expected) = await ReadSpillAndMaterializedColumnAsync(features, "extra");
            spill.Should().Equal(expected);
        }
    }

    [UnitTest]
    public async Task FormatAsGeoParquetStreamAsync_HilbertSpill_KeepsUndeclaredEnumNameAndNumber()
    {
        var features = ImmutableArray.Create(
            Feature.Create(1, CreatePointWkb(1, 1), ImmutableDictionary<string, object?>.Empty
                .Add("status", "done").Add("code", 5)),
            Feature.Create(2, CreatePointWkb(2, 2), ImmutableDictionary<string, object?>.Empty
                .Add("status", SpillStatus.Pending).Add("code", SpillStatus.Pending)));

        var (status, expectedStatus) = await ReadSpillAndMaterializedColumnAsync(features, "status");
        expectedStatus.Should().Contain("String:Pending");
        status.Should().Equal(expectedStatus);

        var (code, expectedCode) = await ReadSpillAndMaterializedColumnAsync(features, "code");
        expectedCode.Should().Contain("Int32:1");
        code.Should().Equal(expectedCode);
    }

    private static async Task<(List<string> Spill, List<string> Materialized)> ReadSpillAndMaterializedColumnAsync(
        ImmutableArray<Feature> features, string column)
    {
        var resource = CreateResource();
        var options = new GeoParquetStreamEncodingOptions
        {
            ObjectIdFieldName = "objectid", ReturnGeometry = true, OutputSrid = 4326,
            EncodingLimits = new GeoParquetLimits { OrderByBboxHilbert = true },
        };
        var (spill, _) = await GeoParquetFeatureWriter.FormatAsGeoParquetStreamAsync(
            ToAsyncFeatures(features), resource, options);
        await using (spill)
        {
            var (expected, _) = GeoParquetFeatureWriter.FormatAsGeoParquetStream(
                QueryResult<Feature>.Create(features.Length, features), resource, options);
            await using (expected)
            {
                return (await ReadTypedColumnAsync(spill, column), await ReadTypedColumnAsync(expected, column));
            }
        }
    }

    private static async Task<List<string>> ReadTypedColumnAsync(Stream stream, string column)
    {
        using var reader = ArrowParquetTestReader.OpenLeavingStreamOpen(stream);
        using var batches = reader.GetRecordBatchReader();
        var values = new List<string>();
        while (await batches.ReadNextRecordBatchAsync() is { } batch)
        {
            using (batch)
            {
                var array = batch.Column(column);
                for (var index = 0; index < batch.Length; index++)
                {
                    values.Add($"{array.Data.DataType.Name}:{TypedValue(array, index)}");
                }
            }
        }
        return values;
    }

    private static string? TypedValue(IArrowArray array, int index) => array switch
    {
        Int32Array a => a.GetValue(index)?.ToString(CultureInfo.InvariantCulture),
        Int64Array a => a.GetValue(index)?.ToString(CultureInfo.InvariantCulture),
        StringArray a => a.GetString(index),
        _ => throw new InvalidOperationException($"Unexpected column type {array.Data.DataType.Name}."),
    };
}
