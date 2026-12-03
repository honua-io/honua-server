// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Helpers;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using NSubstitute;

namespace Honua.Server.Tests.Infrastructure.Helpers;

public sealed class BaseUrlResolverTests
{
    [UnitTest]
    public void ToAbsoluteUrl_RootedPath_ResolvesAgainstRequestBase()
    {
        var context = CreateHttpContext();

        var result = BaseUrlResolver.ToAbsoluteUrl(context, "/temp/image.png");

        result.Should().Be("http://localhost/temp/image.png");
    }

    [UnitTest]
    public void ToAbsoluteUrl_AbsoluteHttpsUrl_PreservesUrl()
    {
        var context = CreateHttpContext();

        var result = BaseUrlResolver.ToAbsoluteUrl(context, "https://cdn.example.test/image.png");

        result.Should().Be("https://cdn.example.test/image.png");
    }

    private static DefaultHttpContext CreateHttpContext()
    {
        var configuration = Substitute.For<IConfiguration>();
        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(IConfiguration)).Returns(configuration);
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("localhost");
        return context;
    }
}
