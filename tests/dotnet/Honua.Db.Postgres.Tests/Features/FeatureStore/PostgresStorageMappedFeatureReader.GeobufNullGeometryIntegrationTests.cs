// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFeatureReaderEncodedFormatsIntegrationTests
{
    [IntegrationTest]
    public async Task QueryGeobufAsync_FirstRowWithoutGeometryOnAZLayer_KeepsEveryRowAndZ()
    {
        await _fixture.ExecuteAsync($"""
            ALTER TABLE {_schema}.cities ALTER COLUMN geom TYPE geometry(PointZ, 4326) USING ST_Force3D(geom, 10);
            UPDATE {_schema}.cities SET geom = NULL WHERE objectid = 1;
            """);
        var reader = CreateReader(display: new MetadataV2ObjectDisplay { HasZ = true });

        var payload = await reader.QueryGeobufAsync(1, new FeatureQuery { OrderBy = [OrderByClause.Asc("objectid")] });

        var encoded = GeobufSummary.Read(payload!);
        encoded.FeatureCount.Should().Be(2, "the row without a geometry is kept");
        encoded.Dimensions.Should().Be(3, "the leading row without a geometry must not drop Z from the rows after it");
    }

    [IntegrationTest]
    public async Task QueryGeobufAsync_FirstRowWithoutGeometryOnA2DLayer_KeepsEveryRowIn2D()
    {
        await _fixture.ExecuteAsync($"UPDATE {_schema}.cities SET geom = NULL WHERE objectid = 1;");
        var reader = CreateReader();

        var payload = await reader.QueryGeobufAsync(1, new FeatureQuery { OrderBy = [OrderByClause.Asc("objectid")] });

        var encoded = GeobufSummary.Read(payload!);
        encoded.FeatureCount.Should().Be(2, "the row without a geometry is kept");
        encoded.Dimensions.Should().Be(2);
    }

    // Reads the Geobuf Data message: field 2 is the coordinate dimensions (2 when absent) and field 4 the
    // feature collection, whose repeated field 1 holds the features.
    private sealed record GeobufSummary(int Dimensions, int FeatureCount)
    {
        private const int DimensionsField = 2;
        private const int FeatureCollectionField = 4;
        private const int FeaturesField = 1;

        public static GeobufSummary Read(byte[] data)
        {
            var dimensions = 2;
            var features = 0;
            foreach (var (field, value, payload) in Fields(data))
            {
                if (field == DimensionsField)
                {
                    dimensions = (int)value;
                }
                else if (field == FeatureCollectionField)
                {
                    features = Fields(payload!).Count(entry => entry.Field == FeaturesField);
                }
            }

            return new GeobufSummary(dimensions, features);
        }

        private static List<(int Field, ulong Value, byte[]? Payload)> Fields(byte[] data)
        {
            var fields = new List<(int, ulong, byte[]?)>();
            var position = 0;
            while (position < data.Length)
            {
                var key = ReadVarint(data, ref position);
                var field = (int)(key >> 3);
                switch ((int)(key & 7))
                {
                    case 0:
                        fields.Add((field, ReadVarint(data, ref position), null));
                        break;
                    case 2:
                        var length = (int)ReadVarint(data, ref position);
                        fields.Add((field, 0, data[position..(position + length)]));
                        position += length;
                        break;
                    case 1:
                        position += 8;
                        break;
                    case 5:
                        position += 4;
                        break;
                    default:
                        throw new InvalidDataException($"Unexpected protobuf wire type in field {field}.");
                }
            }

            return fields;
        }

        private static ulong ReadVarint(byte[] data, ref int position)
        {
            ulong value = 0;
            for (var shift = 0; ; shift += 7)
            {
                var next = data[position++];
                value |= (ulong)(next & 0x7F) << shift;
                if ((next & 0x80) == 0)
                {
                    return value;
                }
            }
        }
    }
}
