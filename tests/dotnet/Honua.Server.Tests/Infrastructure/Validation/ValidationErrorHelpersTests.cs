// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Infrastructure.Validation;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Infrastructure.Validation;

public class ValidationErrorHelpersTests
{
    [Fact]
    public async Task CreateUnsupportedMediaType_WithTypesAndMessage_CreatesCorrectResponse()
    {
        // Arrange
        const string receivedType = "text/xml";
        var allowedTypes = new HashSet<string> { "application/json", "application/xml" };
        var context = CreateContext("/test");

        // Act
        var result = ValidationErrorHelpers.CreateUnsupportedMediaType(context, receivedType, allowedTypes);
        await result.ExecuteAsync(context);

        // Assert
        context.Response.StatusCode.Should().Be(StatusCodes.Status415UnsupportedMediaType);
        context.Response.Body.Position = 0;
        using var document = await JsonDocument.ParseAsync(context.Response.Body);
        var root = document.RootElement;
        root.GetProperty("title").GetString().Should().Be("Unsupported Media Type");
        root.GetProperty("detail").GetString().Should()
            .Contain(receivedType)
            .And.Contain("application/json")
            .And.Contain("application/xml");
    }

    [Fact]
    public async Task CreateUnsupportedMediaType_WithGeoServicesContext_ReturnsGeoServicesEnvelope()
    {
        var context = CreateContext("/rest/services/0/FeatureServer/0/applyEdits");
        var result = ValidationErrorHelpers.CreateUnsupportedMediaType(
            context,
            "text/plain",
            new HashSet<string> { "application/json", "application/x-www-form-urlencoded" });

        await result.ExecuteAsync(context);

        // GeoServices errors are transported as HTTP 200;
        // the error is signalled exclusively through the JSON body envelope.
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;

        using var document = await JsonDocument.ParseAsync(context.Response.Body);
        document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().BeGreaterThan(0);
        document.RootElement.GetProperty("error").GetProperty("message").GetString().Should().Be("Unsupported Media Type");
    }

    private static DefaultHttpContext CreateContext(string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.RequestServices = new ServiceCollection()
            .AddLogging()
            .AddOptions()
            .BuildServiceProvider();
        context.Response.Body = new MemoryStream();
        return context;
    }
}
