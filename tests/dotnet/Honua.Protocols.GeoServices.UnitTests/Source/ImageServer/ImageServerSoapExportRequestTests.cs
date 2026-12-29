// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Protocols.GeoServices.ImageServer;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

public sealed class ImageServerSoapExportRequestTests
{
    [UnitTheory]
    [InlineData("bsq")]
    [InlineData("tiff")]
    [InlineData("jpg")]
    public void CopyWithResponseFormat_WithPngOverride_IgnoresRequestedImageFormat(string imageFormat)
    {
        var request = new ExportImageRequest { Format = imageFormat, F = "json" };

        var copied = ImageServerSoapEndpoints.CopyWithResponseFormat(request, "image", "8BUI", "png");

        copied.Format.Should().Be("png");
        copied.F.Should().Be("image");
    }

    [UnitTest]
    public void CopyWithResponseFormat_KeepsTheRequestedNoDataInterpretation()
    {
        var operation = XElement.Parse("""
            <ExportImage>
              <ImageDescription>
                <Extent><XMin>-120</XMin><YMin>30</YMin><XMax>-119</XMax><YMax>31</YMax><SpatialReference><WKID>4326</WKID></SpatialReference></Extent>
                <Width>4</Width><Height>4</Height>
                <NoDataInterpretation>esriNoDataMatchAll</NoDataInterpretation>
              </ImageDescription>
              <ImageType><ImageFormat>esriImagePNG</ImageFormat></ImageType>
            </ExportImage>
            """);
        ImageServerSoapEndpoints.TryCreateExportRequest(operation, out var parsed, out _, out _, out var error)
            .Should().BeTrue(error);

        var copied = ImageServerSoapEndpoints.CopyWithResponseFormat(parsed, "image");

        copied.NoDataInterpretation.Should().Be("esriNoDataMatchAll");
        copied.F.Should().Be("image");
    }

    [UnitTest]
    public void TryCreateExportRequest_KeepsTheRenderingRule()
    {
        var (parsed, request, error) = ParseGetImage(
            "<RenderingRule><Function><FunctionName>Hillshade</FunctionName></Function><Arguments><Azimuth>90</Azimuth></Arguments></RenderingRule>");

        parsed.Should().BeTrue(error);
        using var rule = JsonDocument.Parse(request.RenderingRule!);
        rule.RootElement.GetProperty("rasterFunction").GetString().Should().Be("Hillshade");
        rule.RootElement.GetProperty("rasterFunctionArguments").TryGetProperty("Azimuth", out _).Should().BeTrue();
    }

    [UnitTest]
    public void TryCreateExportRequest_NilRenderingRule_LeavesTheRequestUnrendered()
    {
        var (parsed, request, error) = ParseGetImage("""<RenderingRule xsi:nil="true" />""");

        parsed.Should().BeTrue(error);
        request.RenderingRule.Should().BeNull();
    }

    [UnitTest]
    public void TryCreateExportRequest_RenderingRuleWithoutAFunctionName_IsRefused()
    {
        var (parsed, _, error) = ParseGetImage("<RenderingRule><Arguments /></RenderingRule>");

        parsed.Should().BeFalse();
        error.Should().Contain("function name");
    }

    [UnitTheory]
    [InlineData("""{"rasterFunction":"Slope"}""", 1)]
    [InlineData("""{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colormap":[[1,10,20,30]]}}""", 3)]
    [InlineData("""{"rasterFunction":"ExtractBand","rasterFunctionArguments":{"BandIds":[2]}}""", 1)]
    [InlineData("""{"rasterFunction":"Stretch","rasterFunctionArguments":{"StretchType":5}}""", 2)]
    public void ResolveGetImageBandCount_CountsTheRenderedBands(string renderingRule, int expected)
    {
        var document = JsonSerializer.Deserialize(renderingRule, ImageServerJsonContext.Default.RasterFunctionDocument)!;
        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);

        ImageServerSoapEndpoints.ResolveGetImageBandCount(mapping, bandIds: "0,1", serviceBandCount: 4).Should().Be(expected);
    }

    [UnitTheory]
    [InlineData("12,5")]
    [InlineData("1,000")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public void TryParseSoapDouble_DecimalCommaOrNonFinite_ReturnsFalse(string raw)
    {
        ImageServerSoapEndpoints.TryParseSoapDouble(raw, out _).Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("12.5", 12.5)]
    [InlineData("-120.25", -120.25)]
    public void TryParseSoapDouble_InvariantDecimal_ReturnsTrue(string raw, double expected)
    {
        ImageServerSoapEndpoints.TryParseSoapDouble(raw, out var value).Should().BeTrue();
        value.Should().Be(expected);
    }

    private static (bool Parsed, ExportImageRequest Request, string? Error) ParseGetImage(string renderingRule)
    {
        var operation = XElement.Parse($"""
            <GetImage xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
              <ImageDescription>
                <Extent><XMin>-120</XMin><YMin>30</YMin><XMax>-119</XMax><YMax>31</YMax></Extent>
                <Width>4</Width><Height>4</Height>
                {renderingRule}
              </ImageDescription>
            </GetImage>
            """);
        var parsed = ImageServerSoapEndpoints.TryCreateExportRequest(
            operation, out var request, out _, out _, out var error, requireImageType: false);
        return (parsed, request, error);
    }
}
