// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_ShapefileDateField_BecomesACalendarDateColumn()
    {
        var shapefile = CreateShapefileZip([new Feature(
            new Point(-122.4, 37.8), new AttributesTable { { "name", "parcel" }, { "recorded", new DateTime(2024, 3, 15) } })]);

        var imported = await ImportAsync(new ImportSource("recorded_parcels", "parcels.zip", shapefile), 4326);

        imported.Result.TypedColumns.Should().ContainSingle(column => column.Name == "recorded")
            .Which.PostgresType.Should().Be("date");
        PublishFieldTypePolicy.MapPostgresType("date").Should().Be(MetadataV2FieldType.Date,
            "a date column is published as a date-only field");
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT recorded::text, properties ->> 'recorded' FROM \"{imported.Schema}\".\"{imported.Table}\"";
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetString(0).Should().Be("2024-03-15");
        reader.GetString(1).Should().Be("2024-03-15");
    }
}
