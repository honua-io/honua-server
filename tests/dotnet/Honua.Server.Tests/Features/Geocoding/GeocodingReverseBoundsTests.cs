// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Geocoding.Features.Geocoding.Abstractions;
using Honua.Server.Features.Geocoding;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geocoding;

public sealed class GeocodingReverseBoundsTests
{
    [Theory]
    [global::Xunit.Trait("Tier", "Fast")]
    [InlineData("181,0")]
    [InlineData("-181,0")]
    [InlineData("0,91")]
    [InlineData("0,-91")]
    public async Task HandleReverseGeocodeAsync_OutOfRangeWgs84Location_ReturnsBadRequest(string location)
    {
        var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var handler = new GeocodingHandler(
            Substitute.For<IGeocodeCoordinatorService>(),
            Substitute.For<IGeocodeProviderRegistry>(),
            Options.Create(new GeocodingOptions()),
            NullLogger<GeocodingLogCategory>.Instance);
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/rest/services/GeocodeServer/reverseGeocode";
        context.Request.QueryString = new QueryString($"?location={Uri.EscapeDataString(location)}&f=json");
        context.Response.Body = new MemoryStream();

        var result = await handler.HandleReverseGeocodeAsync(context, locatorName: null, CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        body.Should().Contain("\"code\":400");
        body.Should().Contain("longitude");
    }
}
