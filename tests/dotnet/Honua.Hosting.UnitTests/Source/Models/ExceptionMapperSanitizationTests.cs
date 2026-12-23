// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Infrastructure.Models;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Hosting.UnitTests.Source.Models;

[SecurityTest]
public sealed class ExceptionMapperSanitizationTests
{
    [UnitTest]
    public void Map_CqlArgumentException_StripsSystemTypesExceptionWordAndCollapsesWhitespace()
    {
        var exception = new ArgumentException(
            "CQL parse failed: System.InvalidOperationException    unexpected   token   in   Exception   clause");

        var mapped = ExceptionMapper.Map(exception);

        mapped.StatusCode.Should().Be(400);
        mapped.Detail.Should().Be("Invalid CQL filter syntax: unexpected token in clause");
    }

    [UnitTest]
    public void Map_CqlArgumentExceptionWithOversizedDetail_TruncatesOutput()
    {
        var longToken = new string('a', 500);
        var exception = new ArgumentException($"CQL parse failed: {longToken}");

        var mapped = ExceptionMapper.Map(exception);

        mapped.StatusCode.Should().Be(400);
        mapped.Detail.Should().StartWith("Invalid CQL filter syntax: ");
        mapped.Detail.Should().EndWith("...");
        mapped.Detail.Length.Should().BeLessThanOrEqualTo(240);
    }

    [UnitTest]
    public void Map_ReadNamesNoPublishedLayer_AsksTheCallerToNameOne()
    {
        var mapped = ExceptionMapper.Map(new PublishedLayerNotNamedException("parcels"));

        mapped.StatusCode.Should().Be(400);
        mapped.Title.Should().Be("Layer Not Named");
    }

    [UnitTheory]
    [InlineData("/rest/services/test/FeatureServer/0/query", 200, "\"error\":{\"code\":400")]
    [InlineData("/ogc/features/collections/0/items", 400, "\"status\":400")]
    [InlineData("/api/v1.0/admin/anything", 400, "\"status\":400")]
    public async Task FormatError_ReadNamesNoPublishedLayer_UsesTheErrorShapeOfTheProtocol(
        string path,
        int expectedStatus,
        string expectedBody)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider(),
        };
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        var mapped = ExceptionMapper.Map(new PublishedLayerNotNamedException("parcels"));

        await StandardErrorResponseFormatter.FormatError(
            context, new StandardErrorResponse(mapped.StatusCode, mapped.Title, mapped.Detail)).ExecuteAsync(context);

        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        context.Response.StatusCode.Should().Be(expectedStatus);
        body.Should().Contain(expectedBody).And.Contain("parcels");
    }

    [UnitTest]
    public void GeneratedRegexes_EnforceFiniteMatchTimeout()
    {
        ExceptionMapper.SystemTypeNameRegex().MatchTimeout.Should().NotBe(Regex.InfiniteMatchTimeout);
        ExceptionMapper.SystemTypeNameRegex().MatchTimeout.Should().BeGreaterThan(TimeSpan.Zero);
        ExceptionMapper.WhitespaceRunRegex().MatchTimeout.Should().NotBe(Regex.InfiniteMatchTimeout);
        ExceptionMapper.WhitespaceRunRegex().MatchTimeout.Should().BeGreaterThan(TimeSpan.Zero);
    }
}
