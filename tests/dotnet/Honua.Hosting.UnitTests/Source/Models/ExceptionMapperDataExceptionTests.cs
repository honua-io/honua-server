// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Infrastructure.Models;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Hosting.UnitTests.Source.Models;

public sealed class ExceptionMapperDataExceptionTests
{
    [UnitTest]
    public void Map_DivisionByZero_ReturnsBadRequestNamingTheCause()
    {
        var mapped = ExceptionMapper.Map(new SqlStateException("22012"));

        mapped.StatusCode.Should().Be(400);
        mapped.Detail.Should().StartWith("Division by zero");
        mapped.Detail.Should().NotContain("22012");
    }

    [UnitTest]
    public void Map_WrappedNumericOverflow_ReturnsBadRequest()
    {
        var wrapped = new InvalidOperationException("query failed", new SqlStateException("22003"));

        var mapped = ExceptionMapper.Map(wrapped);

        mapped.StatusCode.Should().Be(400);
        mapped.Detail.Should().Be("A value in the request is out of range or could not be converted.");
    }

    [UnitTest]
    public void IsDataException_OtherSqlStateClass_ReturnsFalse()
    {
        ExceptionMapper.IsDataException(new SqlStateException("23505")).Should().BeFalse();
        ExceptionMapper.Map(new SqlStateException("42P01")).StatusCode.Should().Be(500);
    }

    [UnitTest]
    public async Task Map_WrappedServiceUnavailableException_Returns503WithRetryHeaders()
    {
        var wrapped = new InvalidOperationException(
            "storage operation failed",
            new ServiceUnavailableException("Object storage is temporarily unavailable.", retryAfterSeconds: 7));

        var mapped = ExceptionMapper.Map(wrapped);
        mapped.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        ExceptionMapper.IsRetryableServiceUnavailable(wrapped).Should().BeTrue();
        ExceptionMapper.GetRetryAfterSeconds(wrapped).Should().Be(7);

        var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            Response = { Body = new MemoryStream() }
        };
        context.Request.Path = "/api/v1/tiles/pmtiles/demo";

        var result = StandardErrorHelpers.CreateFromException(context, wrapped);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers["Retry-After"].ToString().Should().Be("7");
        context.Response.Headers["Honua-Retryable"].ToString().Should().Be("true");
    }

    private sealed class SqlStateException(string sqlState) : DbException("database said no")
    {
        public override string SqlState { get; } = sqlState;
    }
}
