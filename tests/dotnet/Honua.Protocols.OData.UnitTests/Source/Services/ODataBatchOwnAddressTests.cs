// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;

namespace Honua.Protocols.OData.UnitTests.Services;

public sealed class ODataBatchOwnAddressTests
{
    private const string PublicBaseUrl = "https://maps.example.com/gis";

    [UnitTheory]
    [InlineData("https://maps.example.com/gis/odata/Features(0,1)?$select=name", "/odata/Features(0,1)?$select=name")]
    [InlineData("HTTPS://MAPS.EXAMPLE.COM:443/gis/odata/Layers", "/odata/Layers")]
    [InlineData("http://internal:8080/honua/odata/Features", "/odata/Features")]
    [InlineData("/gis/odata/Features(0,1)", "/odata/Features(0,1)")]
    [InlineData("/honua/odata/Features(0,1)", "/odata/Features(0,1)")]
    public void ToLocalUrl_OwnAddress_IsReducedToTheLocalPath(string url, string expected)
        => CreateAddress().ToLocalUrl(url).Should().Be(expected);

    [UnitTheory]
    [InlineData("https://other.example.com/gis/odata/Features(0,1)")]
    [InlineData("https://maps.example.com.other.example/gis/odata/Features(0,1)")]
    [InlineData("https://maps.example.com@other.example/gis/odata/Features(0,1)")]
    [InlineData("http://maps.example.com/gis/odata/Features(0,1)")]
    [InlineData("https://maps.example.com:8443/gis/odata/Features(0,1)")]
    [InlineData("https://maps.example.com/odata/Features(0,1)")]
    [InlineData("https://maps.example.com/gis/admin/Features(0,1)")]
    [InlineData("//maps.example.com/gis/odata/Features(0,1)")]
    [InlineData("ftp://maps.example.com/gis/odata/Features(0,1)")]
    [InlineData("Features(0,1)")]
    [InlineData("$1")]
    public void ToLocalUrl_AnythingElse_StaysAsSent(string url)
        => CreateAddress().ToLocalUrl(url).Should().Be(url);

    private static ODataBatchOwnAddress CreateAddress()
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("internal", 8080);
        context.Request.PathBase = "/honua";
        return new ODataBatchOwnAddress(context.Request, PublicBaseUrl);
    }
}
