// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Migration.Domain;
using Honua.Migration;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Import;

public sealed class CoverageImportFailureProblemTests
{
    [UnitTheory]
    [InlineData(OgcCoverageFailureKinds.SourceUnavailable, OgcCoverageFailureKinds.SourceUnavailable, 502)]
    [InlineData(OgcCoverageFailureKinds.SourceUnavailable, OgcCoverageFailureKinds.SourceTimeout, 502)]
    [InlineData(OgcCoverageFailureKinds.SourceTimeout, OgcCoverageFailureKinds.SourceTimeout, 504)]
    [InlineData(OgcCoverageFailureKinds.SourceUnavailable, OgcCoverageFailureKinds.Data, 422)]
    public async Task WhenNothingImported_AnswersBySourceOrDataFailure(string firstKind, string secondKind, int status)
    {
        var (statusCode, problem) = await RenderAsync(Failed("a", firstKind), Failed("b", secondKind) with { Warnings = ["band 2 dropped"] });

        statusCode.Should().Be(status);
        problem.GetProperty("code").GetString().Should().Be(status switch
        {
            502 => "import.coverage_source_unavailable",
            504 => "import.coverage_source_timeout",
            _ => "import.coverage_failed",
        });
        var errors = problem.GetProperty("errors").EnumerateArray().ToArray();
        errors.Select(static error => error.GetProperty("path").GetString())
            .Should().Equal("/records/0", "/records/1", "/records/1/warnings/0");
        errors[2].GetProperty("message").GetString().Should().Be("band 2 dropped");
    }

    [UnitTest]
    public void WhenNothingImported_SomeCoverageImported_LeavesTheBatchResult()
    {
        CoverageImportFailureProblem.WhenNothingImported(new DefaultHttpContext(), [Failed("a", OgcCoverageFailureKinds.SourceTimeout), Failed("b", null) with { Action = "imported" }])
            .Should().BeNull();
    }

    private static OgcCoverageImportRecord Failed(string id, string? failureKind) => new()
    {
        SourceCoverageId = id,
        TargetCoverageName = id,
        OutputFormat = "image/tiff",
        Classification = "supported",
        Action = "failed",
        ErrorMessage = "failed",
        FailureKind = failureKind,
    };

    private static async Task<(int Status, JsonElement Problem)> RenderAsync(params OgcCoverageImportRecord[] records)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance).BuildServiceProvider(),
        };
        context.Response.Body = new MemoryStream();
        var result = CoverageImportFailureProblem.WhenNothingImported(context, records);
        result.Should().NotBeNull();
        await result!.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var document = await JsonDocument.ParseAsync(context.Response.Body);
        return (context.Response.StatusCode, document.RootElement.Clone());
    }
}
