// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class OgcWfsImportServiceTests
{
    [Theory]
    [InlineData("xsd:long", "42", "bigint", "42")]
    [InlineData("xsd:long", "9007199254740993", "bigint", "9007199254740993")]
    [InlineData("xsd:long", "9223372036854775807", "bigint", "9223372036854775807")]
    [InlineData("xsd:long", "-9223372036854775808", "bigint", "-9223372036854775808")]
    [InlineData("xsd:long", "\"9007199254740993\"", "bigint", "9007199254740993")]
    [InlineData("xsd:long", "42.0", "bigint", "42")]
    [InlineData("long", "42", "bigint", "42")]
    [InlineData("xs:long", "42", "bigint", "42")]
    [InlineData("xsd:int", "-2147483648", "bigint", "-2147483648")]
    [InlineData("xsd:integer", "9007199254740993", "bigint", "9007199254740993")]
    [InlineData("xsd:nonNegativeInteger", "9007199254740993", "bigint", "9007199254740993")]
    [InlineData("xsd:unsignedInt", "4294967295", "bigint", "4294967295")]
    [InlineData("xsd:unsignedLong", "9223372036854775807", "bigint", "9223372036854775807")]
    [InlineData("xsd:short", "-32768", "integer", "-32768")]
    [InlineData("xsd:unsignedShort", "65535", "integer", "65535")]
    [InlineData("xsd:byte", "-128", "integer", "-128")]
    [InlineData("xsd:unsignedByte", "255", "integer", "255")]
    [InlineData("xsd:decimal", "12.50", "numeric", "12.50")]
    [InlineData("xsd:decimal", "0", "numeric", "0")]
    [InlineData("xsd:decimal", "12345678901234567890.123456789012345", "numeric", "12345678901234567890.123456789012345")]
    [InlineData("xsd:double", "0.1", "double precision", "0.1")]
    [InlineData("xsd:double", "42", "double precision", "42")]
    [InlineData("xsd:double", "\"-INF\"", "double precision", "-Infinity")]
    [InlineData("xsd:float", "1.5", "double precision", "1.5")]
    [InlineData("xsd:boolean", "true", "boolean", "true")]
    [InlineData("xsd:boolean", "false", "boolean", "false")]
    [InlineData("xsd:boolean", "\"1\"", "boolean", "true")]
    [InlineData("xsd:boolean", "\" true \"", "boolean", "true")]
    [InlineData("xsd:double", "\" INF \"", "double precision", "Infinity")]
    [InlineData("xsd:date", "\"2024-02-29\"", "date", "2024-02-29")]
    [InlineData("xsd:date", "\"2024-02-29Z\"", "date", "2024-02-29")]
    [InlineData("xsd:date", "\"2024-02-29-10:00\"", "date", "2024-02-29")]
    [InlineData("xsd:date", "\"2024-02-29T00:00:00Z\"", "date", "2024-02-29")]
    [InlineData("xsd:dateTime", "\"2024-02-29T10:30:00.123Z\"", "timestamp with time zone", "2024-02-29 10:30:00.123+00")]
    [InlineData("xsd:dateTime", "\"2024-02-29T10:30:00+02:00\"", "timestamp with time zone", "2024-02-29 08:30:00+00")]
    [InlineData("xsd:dateTime", "\"2024-02-29T10:30:00\"", "timestamp with time zone", "2024-02-29 10:30:00+00")]
    [InlineData("xsd:time", "\"10:30:15\"", "time without time zone", "10:30:15")]
    [InlineData("xsd:time", "\"10:30:15.25Z\"", "time without time zone", "10:30:15.25")]
    [InlineData("xsd:anyURI", "\"https://example.com/a?b=c\"", "text", "https://example.com/a?b=c")]
    [InlineData("xsd:string", "\"Honolulu\"", "text", "Honolulu")]
    [InlineData("xsd:string", "42", "text", "42")]
    [InlineData("xsd:string", "true", "text", "true")]
    [InlineData("xsd:gYear", "\"2024\"", "text", "2024")]
    [InlineData("unknown", "12.5", "text", "12.5")]
    [InlineData("demo:interestLevelType", "\"high\"", "text", "high")]
    public async Task ImportFeaturesAsync_FieldValue_IsStoredExactly(
        string xsdType, string sourceJson, string expectedColumnType, string expectedValue)
    {
        await using var target = await ImportSingleFieldAsync(xsdType, sourceJson, "null");

        target.Result.Success.Should().BeTrue(string.Join("; ", target.Result.FeatureTypes.SelectMany(type => type.Warnings)));
        (await ReadColumnTypesAsync(target.Schema, "wfs_cities"))["reading"].Should().Be(expectedColumnType);
        (await ReadReadingsAsync(target.Schema)).Should().Equal(expectedValue, null);
    }

    [Theory]
    [InlineData("xsd:long", "42.5")]
    [InlineData("xsd:long", "1e-100")]
    [InlineData("xsd:long", "42.00000000000000000000000000000000001")]
    [InlineData("xsd:long", "9223372036854775808")]
    [InlineData("xsd:int", "9223372036854775808")]
    [InlineData("xsd:unsignedLong", "18446744073709551615")]
    [InlineData("xsd:short", "2147483648")]
    [InlineData("xsd:long", "true")]
    [InlineData("xsd:decimal", "\"twelve\"")]
    [InlineData("xsd:double", "\"twelve\"")]
    [InlineData("xsd:double", "1e999")]
    [InlineData("xsd:boolean", "2")]
    [InlineData("xsd:date", "\"2024-02-30\"")]
    [InlineData("xsd:date", "\"2024-02-29T10:30:00Z\"")]
    [InlineData("xsd:date", "\"00:00:00\"")]
    [InlineData("xsd:date", "\"2024-02\"")]
    [InlineData("xsd:dateTime", "\"yesterday\"")]
    [InlineData("xsd:dateTime", "\"10:30:00\"")]
    [InlineData("xsd:time", "\"2024-02-29\"")]
    [InlineData("xsd:time", "\"25:00:00\"")]
    public async Task ImportFeaturesAsync_FieldValueOutsideItsType_IsRefusedAndNotStored(string xsdType, string sourceJson)
    {
        await using var target = await ImportSingleFieldAsync(xsdType, sourceJson);

        target.Result.Success.Should().BeFalse();
        target.Result.FeaturesFailed.Should().Be(1);
        target.Result.FeatureTypes.Should().ContainSingle()
            .Which.Classification.Should().Be(MigrationFidelityAutomationStatuses.ManualReview);
        (await TableExistsAsync(target.Schema, "wfs_cities")).Should().BeFalse();
    }

    private async Task<SingleFieldImport> ImportSingleFieldAsync(string xsdType, params string[] sourceValues)
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("wfs_values");
        var inventory = BuildPointInventory();
        inventory = inventory with
        {
            Resources = [inventory.Resources[0] with { Fields = [new MigrationInventoryField { Name = "reading", FieldType = xsdType }] }]
        };
        var features = sourceValues.Select(value =>
            $$$"""{"type":"Feature","properties":{"reading":{{{value}}}},"geometry":{"type":"Point","coordinates":[-157.85,21.3]}}""");
        using var client = new HttpClient(new FakeWfsHandler(
            $$"""{"type":"FeatureCollection","numberMatched":{{sourceValues.Length}},"features":[{{string.Join(',', features)}}]}"""));

        var result = await CreateService(client, inventory, targetSchema: schema).ImportFeaturesAsync(new OgcWfsImportRequest
        {
            ServiceUrl = DefaultServiceUrl,
            TargetSchema = schema,
            ApplyMode = true,
            AllowUnsafeLocalUrls = true
        });
        return new SingleFieldImport(schema, result, name => fixture.DropSchemaAsync(name));
    }

    private async Task<string?[]> ReadReadingsAsync(string schema)
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SET LOCAL TIME ZONE 'UTC'; SELECT reading::text FROM {QuoteIdentifier(schema)}.wfs_cities ORDER BY honua_objectid";
        await using var transaction = await connection.BeginTransactionAsync();
        command.Transaction = transaction;
        await using var reader = await command.ExecuteReaderAsync();
        var readings = new List<string?>();
        while (await reader.ReadAsync())
        {
            readings.Add(await reader.IsDBNullAsync(0) ? null : reader.GetString(0));
        }

        return [.. readings];
    }

    private sealed record SingleFieldImport(string Schema, OgcWfsImportResult Result, Func<string, Task> DropSchema) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await DropSchema(Schema);
    }
}
