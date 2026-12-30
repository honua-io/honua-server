// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Hosting.UnitTests.Source.Models;

public sealed class ExceptionMapperServerErrorTests
{
    [UnitTheory]
    [InlineData("dependency")]
    [InlineData("filter")]
    [InlineData("query")]
    public void Map_ArgumentNullException_Returns500WithoutLeakingParamName(string paramName)
    {
        var exception = new ArgumentNullException(paramName, "Internal CQL filter helper received null.");

        var mapped = ExceptionMapper.Map(exception);

        mapped.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        mapped.Title.Should().Be("Internal Server Error");
        mapped.Detail.Should().Be("An unexpected error occurred while processing the request.");
    }

    [UnitTheory]
    [InlineData("index")]
    [InlineData("query")]
    [InlineData("bbox")]
    public void Map_ArgumentOutOfRangeException_Returns500WithoutLeakingDetails(string paramName)
    {
        var exception = new ArgumentOutOfRangeException(paramName, 99, "Internal bbox slice index out of range.");

        var mapped = ExceptionMapper.Map(exception);

        mapped.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        mapped.Title.Should().Be("Internal Server Error");
        mapped.Detail.Should().Be("An unexpected error occurred while processing the request.");
    }

    [UnitTest]
    public void MapAndCategorizer_BclNotFoundExceptions_Return500Not404()
    {
        Exception[] exceptions =
        [
            new FileNotFoundException("Missing projection grid on disk."),
            new DirectoryNotFoundException("Missing tile cache directory."),
            new KeyNotFoundException("Internal dictionary key missing."),
        ];

        foreach (var exception in exceptions)
        {
            ExceptionMapper.Map(exception).StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
            var category = ExceptionCategorizer.CategorizeException(exception);
            category.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
            category.IsFastPath.Should().BeFalse();
        }
    }

    [UnitTest]
    public void Map_ClientAndProtocolExceptions_PreserveExpected4xxStatusCodes()
    {
        ExceptionMapper.Map(new ValidationException("Field 'name' is required.")).StatusCode
            .Should().Be(StatusCodes.Status400BadRequest);
        ExceptionMapper.Map(new ArgumentException("Invalid query parameter")).StatusCode
            .Should().Be(StatusCodes.Status400BadRequest);
        ExceptionMapper.Map(new ResourceNotFoundException("Layer 7 not found")).StatusCode
            .Should().Be(StatusCodes.Status404NotFound);
        ExceptionMapper.Map(new ResourceAccessDeniedException()).StatusCode
            .Should().Be(StatusCodes.Status403Forbidden);
        ExceptionMapper.Map(new NotSupportedException("Bound writer does not support writes.")).StatusCode
            .Should().Be(StatusCodes.Status405MethodNotAllowed);
        ExceptionMapper.Map(new ResourceConflictException("Conflict")).StatusCode
            .Should().Be(StatusCodes.Status409Conflict);
    }

    [UnitTheory]
    [InlineData("argument-null", StatusCodes.Status500InternalServerError)]
    [InlineData("argument-out-of-range", StatusCodes.Status500InternalServerError)]
    public async Task GlobalExceptionMiddleware_ServerDefectExceptionTypes_Answer5xxAndLogUnhandledError(
        string kind,
        int expectedStatus)
    {
        var logger = Substitute.For<ILogger<GlobalExceptionMiddleware>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var middleware = new GlobalExceptionMiddleware(
            _ => throw CreateDefectException(kind),
            logger,
            CreateProductionEnvironment(),
            Options.Create(new LimitsOptions()));
        var context = CreateHttpContext("/api/v1/admin/layers");

        await middleware.InvokeAsync(context);

        context.Response.StatusCode.Should().Be(expectedStatus);
        using var body = await ReadJsonAsync(context);
        body.RootElement.GetProperty("status").GetInt32().Should().Be(expectedStatus);
        var logCalls = logger.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(ILogger.Log)).ToList();
        logCalls.Should().ContainSingle(c =>
            (LogLevel)c.GetArguments()[0]! == LogLevel.Error && ((EventId)c.GetArguments()[1]!).Id == 5005);
        logCalls.Should().NotContain(c => ((EventId)c.GetArguments()[1]!).Id == 5020);
    }

    private static Exception CreateDefectException(string kind) => kind switch
    {
        "argument-null" => new ArgumentNullException(nameof(kind)),
        _ => new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static IHostEnvironment CreateProductionEnvironment()
    {
        var env = Substitute.For<IHostEnvironment>();
        env.EnvironmentName.Returns(Environments.Production);
        return env;
    }

    private static DefaultHttpContext CreateHttpContext(string path)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider(),
        };
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        return JsonDocument.Parse(await reader.ReadToEndAsync());
    }
}
