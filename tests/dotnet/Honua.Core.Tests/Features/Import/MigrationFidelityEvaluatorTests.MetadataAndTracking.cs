// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class MigrationFidelityEvaluatorTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public void Evaluate_WhenDomainWasTruncated_IsBlockingIncomplete()
    {
        var input = FullyVerifiedInput() with
        {
            TruncatedMetadata =
            [
                new MigrationFidelityTruncatedMetadataInput
                {
                    Kind = "coded-value domain",
                    Subject = "landuse",
                    Name = "LandUseLookup",
                    Cap = GeoServicesFieldDomainParser.CodedValueDomainCap
                }
            ]
        };

        var evaluation = MigrationFidelityEvaluator.Evaluate(input);

        evaluation.Verdict.Should().Be(MigrationFidelityVerdicts.Incomplete);
        evaluation.IsBlocking.Should().BeTrue();
        var difference = evaluation.Differences
            .Should().ContainSingle(d => d.Code == MigrationFidelityDifferenceCodes.MetadataTruncated)
            .Subject;
        difference.Severity.Should().Be(MigrationFidelityDifferenceSeverities.Blocking);
        difference.Subject.Should().Be("landuse");
        difference.Summary.Should().Contain("LandUseLookup");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Evaluate_WhenSubtypesCannotBeRepresented_IsBlockingIncomplete()
    {
        var input = FullyVerifiedInput() with
        {
            UnsupportedMetadata = [new() { Kind = "subtypes", Subject = "Parcels", Detail = "type 'House' declares 2 editing templates" }]
        };

        var evaluation = MigrationFidelityEvaluator.Evaluate(input);

        evaluation.IsBlocking.Should().BeTrue();
        evaluation.Differences
            .Should().ContainSingle(difference => difference.Code == MigrationFidelityDifferenceCodes.MetadataUnsupported)
            .Which.Summary.Should().Contain("Parcels").And.Contain("House");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Evaluate_WhenEditorTrackingFieldIsMissing_IsBlockingIncomplete()
    {
        var input = FullyVerifiedInput() with
        {
            EditorTracking = new MigrationFidelityEditorTrackingInput
            {
                MissingFields = ["editorField (last_edited_user)"]
            }
        };

        var evaluation = MigrationFidelityEvaluator.Evaluate(input);

        evaluation.Verdict.Should().Be(MigrationFidelityVerdicts.Incomplete);
        evaluation.IsBlocking.Should().BeTrue();
        var difference = evaluation.Differences
            .Should().ContainSingle(d => d.Code == MigrationFidelityDifferenceCodes.EditorTrackingIncomplete)
            .Subject;
        difference.Severity.Should().Be(MigrationFidelityDifferenceSeverities.Blocking);
        difference.Summary.Should().Contain("last_edited_user");
    }
}
