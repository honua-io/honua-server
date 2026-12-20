// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Styling.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Admin;

public sealed class EnumIsDefinedFollowupTests
{
    private sealed class FatalTestException(string message) : Exception(message);

    [UnitTheory]
    [InlineData("999")]
    [InlineData("-1")]
    [InlineData("0")]
    [InlineData("NotASeverity")]
    public async Task GetRecentExceptions_UndefinedSeverity_IgnoresFilterLikeUnknownName(string severity)
    {
        using var telemetry = CreateTelemetry();
        telemetry.RecordException(new InvalidOperationException("sample error"));
        var count = await InvokeGetRecentExceptionsCountAsync(telemetry, severity);

        count.Should().Be(1);
    }

    [UnitTheory]
    [InlineData("High")]
    [InlineData("high")]
    [InlineData("4")]
    public async Task GetRecentExceptions_DefinedSeverity_FiltersMatchingExceptions(string severity)
    {
        using var telemetry = CreateTelemetry();
        telemetry.RecordException(new ArgumentException("non-fatal"));
        telemetry.RecordException(new FatalTestException("critical"));

        var count = await InvokeGetRecentExceptionsCountAsync(telemetry, severity);

        count.Should().Be(1);
    }

    [UnitTheory]
    [InlineData("999")]
    [InlineData("-1")]
    [InlineData("NotARealClassificationMethod")]
    [InlineData("")]
    public void MapRequestToOptions_UndefinedPreferredMethod_IgnoresLikeUnknownName(string preferredMethod)
    {
        var options = InvokeMapRequestToOptions(new StyleSuggestionRequest { PreferredMethod = preferredMethod });

        options.PreferredMethod.Should().BeNull();
    }

    [UnitTheory]
    [InlineData("Quantile", ClassificationMethod.Quantile)]
    [InlineData("quantile", ClassificationMethod.Quantile)]
    [InlineData("2", ClassificationMethod.NaturalBreaks)]
    public void MapRequestToOptions_DefinedPreferredMethod_ParsesExpectedValue(
        string preferredMethod,
        ClassificationMethod expected)
    {
        var options = InvokeMapRequestToOptions(new StyleSuggestionRequest { PreferredMethod = preferredMethod });

        options.PreferredMethod.Should().Be(expected);
    }

    private static EnhancedExceptionTelemetry CreateTelemetry()
        => new(NullLogger<EnhancedExceptionTelemetry>.Instance, Options.Create(new ExceptionTelemetryOptions()));

    private static async Task<int> InvokeGetRecentExceptionsCountAsync(
        EnhancedExceptionTelemetry telemetry,
        string severity)
    {
        var services = new ServiceCollection().AddLogging().AddSingleton(telemetry).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Response.Body = new MemoryStream();

        var method = typeof(EnhancedPerformanceEndpoints).GetMethod(
            "GetRecentExceptions",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var result = (IResult)method.Invoke(null, [context, 100, severity])!;
        await result.ExecuteAsync(context);

        context.Response.Body.Position = 0;
        using var document = await JsonDocument.ParseAsync(context.Response.Body);
        return document.RootElement.GetProperty("totalCount").GetInt32();
    }

    private static StyleSuggestionOptions InvokeMapRequestToOptions(StyleSuggestionRequest request)
    {
        var method = typeof(AdminStyleSuggestionEndpoints).GetMethod(
            "MapRequestToOptions",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        return (StyleSuggestionOptions)method.Invoke(null, [request, HonuaEdition.Pro])!;
    }
}
