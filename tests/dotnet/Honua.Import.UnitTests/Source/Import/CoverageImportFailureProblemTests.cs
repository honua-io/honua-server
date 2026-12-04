// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Migration.Domain;
using Honua.Migration;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Import;

public sealed class CoverageImportFailureProblemTests
{
    private const string Unavailable = CoverageImportFailureKinds.SourceUnavailable;
    private const string TimedOut = CoverageImportFailureKinds.SourceTimedOut;
    private const string Data = CoverageImportFailureKinds.UnimportableData;
    private const string Fault = CoverageImportFailureKinds.ServerFault;

    [UnitTheory]
    [InlineData(502, Unavailable)]
    [InlineData(502, Unavailable, TimedOut)]
    [InlineData(504, TimedOut, TimedOut)]
    [InlineData(500, Fault, Unavailable)]
    [InlineData(422, Data, Unavailable)]
    [InlineData(422, Data, Fault)]
    public void NothingImported_AnswersWithTheStatusOfTheFailureCause(int expectedStatus, params string[] failureKinds)
    {
        var records = failureKinds.Select((kind, index) => Failed($"coverage-{index}", kind)).ToArray();

        CoverageImportFailureProblem.StatusCodeFor(records).Should().Be(expectedStatus);
    }

    [UnitTest]
    public void RecordWithoutAFailureKind_CountsAsUnimportableData()
        => CoverageImportFailureProblem.StatusCodeFor([Failed("dem", null)]).Should().Be(422);

    private static OgcCoverageImportRecord Failed(string id, string? failureKind) => new()
    {
        SourceCoverageId = id,
        TargetCoverageName = id,
        OutputFormat = "image/tiff",
        Classification = "ready",
        Action = "failed",
        FailureKind = failureKind,
    };
}
