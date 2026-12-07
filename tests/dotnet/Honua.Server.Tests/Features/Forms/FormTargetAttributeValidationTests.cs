// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Forms;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Server.Tests.Features.Forms;

public sealed class FormTargetAttributeValidationTests
{
    private const int LayerId = 3;

    [UnitTest]
    public async Task FindErrorAsync_ValueInsideTheFormsRangeButOutsideTheLayers_IsRefused()
    {
        var edit = UnifiedEditRequest.WithCreates([EditFeature.ForCreate(null, Attributes(("depth", 50d)))]);

        var error = await FormTargetAttributeValidation.FindErrorAsync(
            Substitute.For<IFeatureReader>(),
            new FormTargetEdit(Resource(), LayerId, edit),
            CancellationToken.None);

        error.Should().Contain("'depth'").And.Contain("outside the allowed range");
    }

    [UnitTest]
    public async Task FindErrorAsync_PartialUpdate_ChecksTheStoredRowsSubtypeDomain()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(LayerId, 7, Arg.Any<CancellationToken>())
            .Returns(Feature.Create(7, null, Attributes(("kind", 1L), ("material", "X"))));
        var edit = UnifiedEditRequest.WithUpdates(
            [EditFeature.ForUpdate(7, null, Attributes(("material", "Y")), EditUpdateMode.Partial)]);

        var error = await FormTargetAttributeValidation.FindErrorAsync(
            reader,
            new FormTargetEdit(Resource(), LayerId, edit),
            CancellationToken.None);

        error.Should().Contain("Subtype 'Main'");
    }

    [UnitTest]
    public async Task FindErrorAsync_PartialUpdate_AcceptsAValueTheStoredSubtypeAllowsButTheFieldDomainDoesNot()
    {
        var resource = Resource() with
        {
            SchemaFields =
            [
                new MetadataV2Field { Name = "kind", Type = MetadataV2FieldType.BigInteger, Editable = true },
                new MetadataV2Field
                {
                    Name = "material",
                    Type = MetadataV2FieldType.String,
                    Editable = true,
                    Domain = new MetadataV2FieldDomain
                    {
                        Type = "codedValue",
                        CodedValues = [new MetadataV2CodedValue { Code = JsonSerializer.SerializeToElement("Z"), Name = "Z" }],
                    },
                },
            ],
        };
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(LayerId, 7, Arg.Any<CancellationToken>())
            .Returns(Feature.Create(7, null, Attributes(("kind", 1L), ("material", "X"))));
        var edit = UnifiedEditRequest.WithUpdates(
            [EditFeature.ForUpdate(7, null, Attributes(("material", "X")), EditUpdateMode.Partial)]);

        var error = await FormTargetAttributeValidation.FindErrorAsync(reader, new FormTargetEdit(resource, LayerId, edit), CancellationToken.None);

        error.Should().BeNull();
    }

    [UnitTest]
    public async Task FindErrorAsync_ValuesWithinEveryRule_AreAccepted()
    {
        var edit = UnifiedEditRequest.WithCreates(
            [EditFeature.ForCreate(null, Attributes(("depth", 5d), ("kind", 1L), ("material", "X")))]);

        var error = await FormTargetAttributeValidation.FindErrorAsync(
            Substitute.For<IFeatureReader>(),
            new FormTargetEdit(Resource(), LayerId, edit),
            CancellationToken.None);

        error.Should().BeNull();
    }

    private static ImmutableDictionary<string, object?> Attributes(params (string Name, object? Value)[] values)
        => values.ToImmutableDictionary(static value => value.Name, static value => value.Value, StringComparer.OrdinalIgnoreCase);

    private static MetadataV2Object Resource() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "valves", Name = "valves" },
        SchemaFields =
        [
            new MetadataV2Field
            {
                Name = "depth",
                Type = MetadataV2FieldType.Double,
                Editable = true,
                Domain = new MetadataV2FieldDomain
                {
                    Type = "range",
                    Range = [JsonSerializer.SerializeToElement(0), JsonSerializer.SerializeToElement(10)],
                },
            },
            new MetadataV2Field { Name = "kind", Type = MetadataV2FieldType.BigInteger, Editable = true },
            new MetadataV2Field { Name = "material", Type = MetadataV2FieldType.String, Editable = true },
        ],
        Subtypes = MainMaterialSubtypes(),
    };

    private static MetadataV2Subtypes MainMaterialSubtypes() => new()
    {
        SubtypeField = "kind",
        Subtypes =
        [
            new MetadataV2Subtype
            {
                Code = JsonSerializer.SerializeToElement(1),
                Name = "Main",
                FieldOverrides = new Dictionary<string, MetadataV2SubtypeFieldOverride>(StringComparer.OrdinalIgnoreCase)
                {
                    ["material"] = new()
                    {
                        Domain = new MetadataV2FieldDomain
                        {
                            Type = "codedValue",
                            CodedValues = [new MetadataV2CodedValue { Code = JsonSerializer.SerializeToElement("X"), Name = "X" }],
                        },
                    },
                },
            },
        ],
    };
}
