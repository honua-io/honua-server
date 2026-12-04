// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Edit;

public sealed class FeatureAttributeValidatorKeyTests
{
    [UnitTheory]
    [InlineData(AttributeValidationProfile.Strict)]
    [InlineData(AttributeValidationProfile.GeoServices)]
    public void Insert_WithAValueForTheIntegerKey_DropsTheValue(AttributeValidationProfile profile)
    {
        var result = FeatureAttributeValidator.Validate(Resource(MetadataV2FieldType.BigInteger),
            new Dictionary<string, object?> { ["ID"] = 9006L, ["name"] = "intruder" }, new(profile));

        result.IsValid.Should().BeTrue(result.ErrorMessage);
        result.Value!.Should().ContainKey("name").And.NotContainKey("id");
    }

    [UnitTest]
    public void Insert_WithAValueForATextKey_KeepsTheValue()
    {
        var result = FeatureAttributeValidator.Validate(Resource(MetadataV2FieldType.String),
            new Dictionary<string, object?> { ["id"] = "parcel-7", ["name"] = "named" });

        result.IsValid.Should().BeTrue(result.ErrorMessage);
        result.Value!["id"].Should().Be("parcel-7");
    }

    private static MetadataV2Object Resource(MetadataV2FieldType keyType) => new()
    {
        SchemaFields =
        [
            new() { Name = "id", Type = keyType, Editable = false, Nullable = false, SemanticRoles = ["id.primary"] },
            new() { Name = "name", Type = MetadataV2FieldType.String, Editable = true, Nullable = true },
        ],
    };
}
