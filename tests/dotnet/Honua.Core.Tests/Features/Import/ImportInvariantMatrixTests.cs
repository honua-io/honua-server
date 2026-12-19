// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;

namespace Honua.Core.Tests.Features.Import;

[Protocol(ProtocolNames.TestQuality)]
public sealed class ImportInvariantMatrixTests
{
    private const string CsvHeader = "name,lon,lat\n";
    private const string CsvRow = "Café Peña,-157.8,21.3\n";
    private const string ExpectedName = "Café Peña";

    [UnitTheory]
    [InlineData("utf-8-bom", 65001)]
    [InlineData("utf-16le-bom", 1200)]
    [InlineData("utf-16be-bom", 1201)]
    [InlineData("utf-32le-bom", 12000)]
    [InlineData("utf-32be-bom", 12001)]
    [Operation(Operations.Import)]
    public async Task CsvEncodingMatrix_ByteOrderMarkedUnicode_DecodesWithoutCorruption(string label, int codePage)
    {
        var encoding = CreateBomEncoding(codePage);
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(CsvHeader + CsvRow)).ToArray();

        await using var stream = new MemoryStream(bytes);
        var diagnostics = new CsvGeometryDiagnostics();
        var features = await ReadAllCsvAsync(stream, diagnostics, options: null);

        features.Should().ContainSingle(label);
        features[0].Attributes["name"].Should().Be(ExpectedName, label);
        diagnostics.FallbackEncodingName.Should().BeNull(label);
    }

    [UnitTheory]
    [InlineData("utf-16", 1200)]
    [InlineData("utf-16be", 1201)]
    [InlineData("utf-32", 12000)]
    [InlineData("utf-32be", 12001)]
    [Operation(Operations.Import)]
    public async Task CsvEncodingMatrix_ExplicitUnicodeWithoutBom_DecodesRequestedEncoding(string encodingName, int codePage)
    {
        var encoding = CreateBomEncoding(codePage);
        var bytes = encoding.GetBytes(CsvHeader + CsvRow);

        await using var stream = new MemoryStream(bytes);
        var diagnostics = new CsvGeometryDiagnostics();
        var features = await ReadAllCsvAsync(stream, diagnostics, new CsvImportOptions { Encoding = encodingName });

        features.Should().ContainSingle(encodingName);
        features[0].Attributes["name"].Should().Be(ExpectedName, encodingName);
        diagnostics.FallbackEncodingName.Should().BeNull(encodingName);
    }

    [UnitTheory]
    [InlineData(65001, new byte[] { 0xFF, 0xFE })]
    [InlineData(1200, new byte[] { 0x00, 0xD8 })]
    [InlineData(1201, new byte[] { 0xD8, 0x00 })]
    [InlineData(12000, new byte[] { 0x00, 0xD8, 0x00, 0x00 })]
    [InlineData(12001, new byte[] { 0x00, 0x00, 0xD8, 0x00 })]
    [Operation(Operations.Import)]
    public async Task CsvEncodingMatrix_BomWithInvalidBytes_FailsStrictlyInsteadOfReplacingWithUfffd(
        int codePage,
        byte[] invalidBytes)
    {
        var encoding = CreateBomEncoding(codePage);
        var bytes = encoding.GetPreamble()
            .Concat(encoding.GetBytes(CsvHeader))
            .Concat(invalidBytes)
            .Concat(encoding.GetBytes(",-157.8,21.3\n"))
            .ToArray();

        await using var stream = new MemoryStream(bytes);
        var act = () => ReadAllCsvAsync(stream, new CsvGeometryDiagnostics(), options: null);

        (await act.Should().ThrowAsync<InvalidDataException>()).WithMessage("*not valid*");
    }

    [UnitTheory]
    [InlineData("id")]
    [InlineData("ID")]
    [InlineData("geometry")]
    [InlineData("GEOMETRY")]
    [InlineData("properties")]
    [InlineData("created_at")]
    [InlineData("xmin")]
    [InlineData("xmax")]
    [InlineData("cmin")]
    [InlineData("cmax")]
    [InlineData("ctid")]
    [InlineData("tableoid")]
    [Operation(Operations.Import)]
    public void ReservedNamesMatrix_SystemAndTableColumns_AreReserved(string columnName)
    {
        ImportTypedColumnInference.IsReservedName(columnName).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("objectid")]
    [InlineData("geom")]
    [Operation(Operations.Import)]
    public void ReservedNamesMatrix_OrdinaryFeatureColumns_AreNotReserved(string columnName)
    {
        ImportTypedColumnInference.IsReservedName(columnName).Should().BeFalse();
    }

    public sealed record ColumnCollisionCase
    {
        public required string First { get; init; }
        public required string Second { get; init; }
        public required string ExpectedFirst { get; init; }
        public required string ExpectedSecond { get; init; }
        public required int ExpectedRenamedCount { get; init; }
    }

    public static TheoryData<ColumnCollisionCase> ColumnCollisionCases =>
    [
        new() { First = "Foo", Second = "foo", ExpectedFirst = "Foo", ExpectedSecond = "foo_2", ExpectedRenamedCount = 1 },
        new() { First = "Site Address", Second = "site_address", ExpectedFirst = "site_address_2", ExpectedSecond = "site_address", ExpectedRenamedCount = 1 },
        new() { First = "SITE ADDRESS", Second = "Site Address", ExpectedFirst = "site_address", ExpectedSecond = "site_address_2", ExpectedRenamedCount = 2 }
    ];

    [UnitTheory]
    [MemberData(nameof(ColumnCollisionCases))]
    [Operation(Operations.Import)]
    public async Task ColumnNamesMatrix_CaseAndDerivedCollisions_PreserveEveryFieldSeparately(
        ColumnCollisionCase testCase)
    {
        var point = new GeometryFactory(new PrecisionModel(), 4326).CreatePoint(new Coordinate(1, 2));
        var feature = new Feature(point, new AttributesTable { { testCase.First, "a" }, { testCase.Second, "b" } });
        var names = new ImportColumnNames();

        var published = new List<IFeature>();
        await foreach (var item in names.Publish(Async(feature)))
        {
            published.Add(item);
        }

        published.Should().ContainSingle();
        published[0].Attributes.GetNames().Should().Equal(testCase.ExpectedFirst, testCase.ExpectedSecond);
        published[0].Attributes[testCase.ExpectedFirst].Should().Be("a");
        published[0].Attributes[testCase.ExpectedSecond].Should().Be("b");
        names.RenamedProperties.Should().HaveCount(testCase.ExpectedRenamedCount);
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void ColumnNamesMatrix_WideBigintCombinedWithDouble_StaysTextToAvoidPrecisionLoss()
    {
        var inference = new ImportTypedColumnInference();
        inference.Observe("amount", (1L << 53) + 1);
        inference.Observe("amount", 1.5d);

        inference.Resolve().Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new ImportTypedColumn { Name = "amount", PostgresType = "text" });
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void ColumnNamesMatrix_ZonelessTimestampAndLeadingZeroCode_ReportWarningAndPreserveLeadingZeros()
    {
        var inference = new ImportTypedColumnInference(preserveStringScalars: false, inferTemporalStrings: true);
        inference.Observe("zip", "00210");
        inference.Observe("zip", "02134");
        inference.Observe("observed_at", "2024-03-15T08:30:00");

        var resolved = inference.Resolve();
        resolved.Should().Contain(c => c.Name == "zip" && c.PostgresType == "text");
        resolved.Should().Contain(c => c.Name == "observed_at" && c.PostgresType == "timestamp with time zone");
        inference.ValueWarnings(resolved).Should().ContainSingle()
            .Which.Should().Contain("observed_at").And.Contain("without a time zone");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task ColumnNamesMatrix_UpsertKeyRetainsSourceSpellingWhenCaseColliding()
    {
        var point = new GeometryFactory(new PrecisionModel(), 4326).CreatePoint(new Coordinate(1, 2));
        var feature = new Feature(point, new AttributesTable { { "ParcelId", "1" }, { "parcelid", "2" } });
        var names = new ImportColumnNames(["parcelid"]);

        var published = new List<IFeature>();
        await foreach (var item in names.Publish(Async(feature)))
        {
            published.Add(item);
        }

        published[0].Attributes.GetNames().Should().Equal("parcelid_2", "parcelid");
        published[0].Attributes["parcelid_2"].Should().Be("1");
        published[0].Attributes["parcelid"].Should().Be("2");
    }

    private static Encoding CreateBomEncoding(int codePage) => codePage switch
    {
        65001 => new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
        1200 => new UnicodeEncoding(bigEndian: false, byteOrderMark: true),
        1201 => new UnicodeEncoding(bigEndian: true, byteOrderMark: true),
        12000 => new UTF32Encoding(bigEndian: false, byteOrderMark: true),
        12001 => new UTF32Encoding(bigEndian: true, byteOrderMark: true),
        _ => throw new ArgumentOutOfRangeException(nameof(codePage))
    };

    private static async Task<List<IFeature>> ReadAllCsvAsync(
        Stream stream,
        CsvGeometryDiagnostics diagnostics,
        CsvImportOptions? options)
    {
        var features = new List<IFeature>();
        await foreach (var feature in CsvFormatReader.ReadStreamingAsync(
            stream, delimiterOverride: null, diagnostics, options, CancellationToken.None))
        {
            features.Add(feature);
        }

        return features;
    }

    private static async IAsyncEnumerable<IFeature> Async(IFeature feature)
    {
        await Task.CompletedTask;
        yield return feature;
    }
}
