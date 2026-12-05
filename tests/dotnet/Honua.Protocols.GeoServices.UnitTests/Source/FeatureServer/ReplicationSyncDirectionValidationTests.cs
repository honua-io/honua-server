// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.TestKit.Attributes;

namespace Honua.Protocols.GeoServices.UnitTests.Source.FeatureServer;

public sealed class ReplicationSyncDirectionValidationTests
{
    [UnitTheory]
    [InlineData(null, "download")]
    [InlineData("", "download")]
    [InlineData("   ", "download")]
    [InlineData("download", "download")]
    [InlineData("DOWNLOAD", "download")]
    [InlineData(" upload ", "upload")]
    [InlineData("BiDirectional", "bidirectional")]
    public void NormalizeSyncDirection_ValidValues_ReturnsCanonicalDirection(string? input, string expected)
    {
        FeatureServerEndpoints.NormalizeSyncDirection(input).Should().Be(expected);
    }

    [UnitTheory]
    [InlineData("downlaod")]
    [InlineData("up")]
    [InlineData("both")]
    [InlineData("sync")]
    [InlineData("download,upload")]
    public void NormalizeSyncDirection_UnknownOrTypoValues_ReturnsNull(string input)
    {
        FeatureServerEndpoints.NormalizeSyncDirection(input).Should().BeNull();
    }
}
