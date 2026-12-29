// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using FluentAssertions;
using Honua.Protocols.GeoServices;
using Honua.Protocols.GeoServices.MapServer;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Primitives;

namespace Honua.Server.Tests.Features.Protocols.GeoServices;

[Protocol(TestProtocols.MapServer)]
public sealed class ExportTilesRequestParserTests
{
    [UnitTest]
    [Operation(Operations.Export)]
    public void ValidateExportBy_AcceptsLevelIdAndEmpty_RejectsUnsupportedValues()
    {
        ExportTilesRequestParser.ValidateExportBy(null).Should().BeNull();
        ExportTilesRequestParser.ValidateExportBy(" ").Should().BeNull();
        ExportTilesRequestParser.ValidateExportBy("levelId").Should().BeNull();
        ExportTilesRequestParser.ValidateExportBy("LEVELID").Should().BeNull();
        ExportTilesRequestParser.ValidateExportBy("tpkx").Should().Contain("exportBy");
    }

    [Theory]
    [global::Xunit.Trait("Tier", "Fast")]
    [InlineData("tpkx")]
    [InlineData("compact")]
    [InlineData("compactv2")]
    [Operation(Operations.Export)]
    public void ResolveExportTilesPackage_EstimateMode_AcceptsCompactFormats(string format)
    {
        var result = ExportTilesRequestParser.ResolveExportTilesPackage(
            tilePackageValue: null,
            storageFormatValue: format,
            ExportTilesFormatMode.Estimate);

        result.Error.Should().BeNull();
        result.TilePackage.Should().BeTrue();
        result.StorageFormat.Should().Be(format);
        result.ContentType.Should().Be("application/octet-stream");
    }

    [Theory]
    [global::Xunit.Trait("Tier", "Fast")]
    [InlineData("tpkx")]
    [InlineData("compact")]
    [InlineData("compactv2")]
    [Operation(Operations.Export)]
    public void ResolveExportTilesPackage_ExportMode_RejectsCompactFormats(string format)
    {
        var result = ExportTilesRequestParser.ResolveExportTilesPackage(
            tilePackageValue: null,
            storageFormatValue: format,
            ExportTilesFormatMode.Export);

        result.Error.Should().Contain("not supported");
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public void IsCompactV2Requested_DoesNotReadExportByAsStorageFormat()
    {
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["exportBy"] = "compactv2"
        };

        var method = typeof(MapServerEndpoints).GetMethod(
            "IsCompactV2Requested",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        ((bool)method.Invoke(null, [values])!).Should().BeFalse();
    }
}
