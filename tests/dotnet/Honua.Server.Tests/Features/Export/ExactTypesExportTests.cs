// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Io.Export;
using Honua.Io.Export.Writers;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Export;

public sealed class ExactTypesExportTests
{
    [UnitTheory]
    [InlineData(MetadataV2FieldType.Decimal, nameof(ExportFieldType.Double))]
    [InlineData(MetadataV2FieldType.TimestampOffset, nameof(ExportFieldType.DateTime))]
    public void MapFieldType_ExactTypes_UseDoubleAndDateTime(MetadataV2FieldType type, string expected)
    {
        Invoke(typeof(ExportEndpoints), "MapFieldType", type)!.ToString().Should().Be(expected);
    }

    [UnitTest]
    public void GeoPackage_DecimalTextInDoubleColumn_StoresInvariantDouble()
    {
        NormalizeSqliteValue("-12.50", ExportFieldType.Double)
            .Should().Be(-12.5d);
        NormalizeSqliteValue(3.25d, ExportFieldType.Double)
            .Should().Be(3.25d);
    }

    [UnitTest]
    public void Shapefile_DecimalTextInDoubleColumn_StoresInvariantDouble()
    {
        var amount = new ExportField("amount", ExportFieldType.Double, true);
        var row = new ShapefileDbfRowWriter([amount], new Dictionary<string, string> { ["amount"] = "amount" });

        row.ToDbfValue(amount, "1234.5").Should().Be(1234.5d);
    }

    [UnitTheory]
    [InlineData('\u0000')]
    [InlineData('\uD800')]
    public void Shapefile_TextWithNulOrUnpairedSurrogate_StoresTheReplacementCharacter(char unencodable)
    {
        var name = new ExportField("name", ExportFieldType.String, true);
        var row = new ShapefileDbfRowWriter([name], new Dictionary<string, string> { ["name"] = "name" });

        row.ToDbfValue(name, $"a{unencodable}b").Should().Be("a\uFFFDb");
    }

    [UnitTheory]
    [InlineData('\u0000')]
    [InlineData('\uD800')]
    public void GeoPackage_TextWithNulOrUnpairedSurrogate_StoresTheReplacementCharacter(char unencodable)
    {
        NormalizeSqliteValue($"a{unencodable}b", ExportFieldType.String)
            .Should().Be("a\uFFFDb");
    }

    private static object? NormalizeSqliteValue(object value, ExportFieldType type)
    {
        var method = typeof(GeoPackageExportWriter).GetMethod("NormalizeSqliteValue", BindingFlags.NonPublic | BindingFlags.Static)!;
        var outOfRange = Activator.CreateInstance(method.GetParameters()[2].ParameterType, nonPublic: true);
        return method.Invoke(null, [value, new ExportField("value", type, true), outOfRange]);
    }

    private static object? Invoke(Type type, string method, params object?[] arguments)
        => type.GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, arguments);
}
