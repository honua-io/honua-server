// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.ProtocolParity;

public sealed class ParityMatrixTests
{
    [UnitTest]
    public void Matrix_EveryKnownMismatchOwnsACaseAndRunsAsASkippedRowNamingItsIssue()
    {
        var matrix = ProtocolReadParityTests.Matrix.ToArray();
        var skipReasons = typeof(ProtocolReadParityTests)
            .GetMethod(nameof(ProtocolReadParityTests.Read_SameLogicalQueryOnEveryProtocol_MatchesTheSeededRows))!
            .GetCustomAttributes(typeof(MemberDataAttribute), inherit: false)
            .Cast<MemberDataAttribute>()
            .Select(static data => data.Skip)
            .OfType<string>()
            .ToArray();

        matrix.Should().OnlyHaveUniqueItems();
        matrix.Length.Should().Be(ProtocolReadParityTests.Surfaces.Sum(surface => ParityQueries.All.Count(surface.Serves)) * ParityLayers.All.Count);
        ParityKnownMismatches.All.Where(mismatch =>
            !matrix.Any(parityCase => ParityKnownMismatches.IssueFor(parityCase) == mismatch.Issue)).Should().BeEmpty();
        ParityKnownMismatches.All.Where(mismatch =>
            skipReasons.Count(reason => reason.Contains($"#{mismatch.Issue}:", StringComparison.Ordinal)) != 1).Should().BeEmpty();
    }
}
