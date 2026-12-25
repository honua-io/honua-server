// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Admin;

namespace Honua.Db.Postgres.Tests.Features.Import;

[Trait("Tier", "Fast")]
public sealed class PublishedFieldSettingsTests
{
    private static readonly MetadataV2FieldDomain TextDomain = Domain("Owners", JsonSerializer.SerializeToElement("A"));
    private static readonly MetadataV2FieldDomain NumberDomain = Domain("Owners", JsonSerializer.SerializeToElement(1));

    [Fact]
    public void CarryToRebuilt_FieldSurvives_KeepsItsSettingsAndTakesTheSourcesStructure()
    {
        var published = Published("owner") with
        {
            Alias = "Owner",
            Domain = TextDomain,
            Hidden = true,
            Description = "Registered owner",
            EditableValue = false,
            SemanticRoles = ["label"],
            Length = 10
        };

        var carried = Saved(published).CarryToRebuilt([published], [Published("owner") with { Length = 80, Nullable = true }]);

        carried.Fields.Should().ContainSingle().Which.Should().BeEquivalentTo(published with { Length = 80, Nullable = true });
        carried.Updates.Should().Equal(new LayerFieldConfigurationUpdate("owner", "Owner", TextDomain, true));
        carried.Removed.Should().BeEmpty();
        carried.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void CarryToRebuilt_FieldRespelledInAnotherLetterCase_KeepsItsSettings()
    {
        var published = Published("Owner") with { Hidden = true };

        var carried = new PublishedFieldSettings().CarryToRebuilt([published], [Published("OWNER")]);

        carried.Fields.Should().ContainSingle().Which.Should().BeEquivalentTo(Published("OWNER") with { Hidden = true });
        carried.Updates.Should().ContainSingle().Which.Hidden.Should().BeTrue();
        carried.Removed.Should().BeEmpty();
    }

    [Fact]
    public void CarryToRebuilt_FieldDroppedAndRestored_KeepsItsSettings()
    {
        var published = Published("owner") with { Alias = "Owner", Hidden = true };

        var dropped = Saved(published).CarryToRebuilt([published], [Published("status")]);
        var restored = new PublishedFieldSettings { Removed = dropped.Removed }
            .CarryToRebuilt(dropped.Fields, [Published("status"), Published("Owner")]);

        dropped.Fields.Select(field => field.Name).Should().Equal("status");
        restored.Fields[1].Should().Match<MetadataV2Field>(field => field.Name == "Owner" && field.Alias == "Owner" && field.Hidden);
        restored.Fields[0].Hidden.Should().BeFalse();
        restored.Removed.Should().BeEmpty();
    }

    [Fact]
    public void CarryToRebuilt_FieldChangesType_KeepsItsSettingsAndReportsADomainThatNoLongerFits()
    {
        var published = Published("owner") with { Alias = "Owner", Domain = TextDomain, Hidden = true };

        var carried = Saved(published).CarryToRebuilt([published], [Published("owner") with { Type = MetadataV2FieldType.Integer }]);

        carried.Fields.Should().ContainSingle().Which.Should().Match<MetadataV2Field>(field =>
            field.Type == MetadataV2FieldType.Integer && field.Hidden && field.Alias == "Owner" && field.Domain == null);
        carried.Warnings.Should().ContainSingle().Which.Should().Contain("'owner'");
    }

    [Fact]
    public void CarryToRebuilt_NumberFieldWidens_KeepsItsDomain()
    {
        var published = Published("owner") with { Type = MetadataV2FieldType.Integer, Domain = NumberDomain };

        var carried = Saved(published).CarryToRebuilt([published], [Published("owner") with { Type = MetadataV2FieldType.Double }]);

        carried.Fields.Single().Domain.Should().BeSameAs(NumberDomain);
        carried.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void CarryToRebuilt_DomainWasOnlyPublished_FollowsTheSource()
    {
        var published = Published("owner") with { Domain = TextDomain };
        var newDomain = Domain("Owners", JsonSerializer.SerializeToElement("B"));

        var carried = new PublishedFieldSettings().CarryToRebuilt([published], [Published("owner") with { Domain = newDomain }]);

        carried.Fields.Single().Domain.Should().BeSameAs(newDomain);
        carried.Updates.Should().BeEmpty();
    }

    [Fact]
    public void CarryToRebuilt_AliasSavedBesideAPublishedDomain_DomainFollowsTheSource()
    {
        var published = Published("owner") with { Alias = "Owner", Domain = TextDomain, Hidden = true };
        var settings = new PublishedFieldSettings { Stored = [new LayerFieldConfiguration("owner", "Owner", null, true)] };

        var carried = settings.CarryToRebuilt([published], [Published("owner")]);

        carried.Fields.Single().Should().Match<MetadataV2Field>(field => field.Hidden && field.Alias == "Owner" && field.Domain == null);
        carried.Warnings.Should().ContainSingle().Which.Should().Contain("'owner'");
    }

    [Fact]
    public void CarryToRebuilt_OneOfTwoColumnsThatDifferByLetterCaseIsDropped_KeepsItsSettingsForItsReturn()
    {
        var dropped = Published("Owner") with { Hidden = true };
        var kept = Published("owner");

        var carried = new PublishedFieldSettings().CarryToRebuilt([dropped, kept], [Published("owner")]);

        carried.Fields.Single().Hidden.Should().BeFalse();
        carried.Removed.Should().ContainSingle().Which.Should().BeEquivalentTo(dropped);
    }

    [Fact]
    public void CarryToRebuilt_AnotherColumnTakesThePublicName_DoesNotTakeTheSettings()
    {
        var published = Published("owner_phone") with { SourceColumn = "owner phone", Hidden = true };

        var carried = new PublishedFieldSettings().CarryToRebuilt(
            [published], [Published("owner_phone"), Published("owner_phone_1") with { SourceColumn = "owner phone" }]);

        carried.Fields.Select(field => field.Hidden).Should().Equal(false, true);
    }

    [Fact]
    public void CarryToReturning_FieldsStillPublished_AreLeftAsTheyAre()
    {
        var published = Published("owner") with { Hidden = true };
        var retyped = published with { Type = MetadataV2FieldType.Integer };

        var carried = new PublishedFieldSettings().CarryToReturning([published], [retyped, Published("zoning")]);

        carried.Fields[0].Should().BeSameAs(retyped);
        carried.Fields[1].Hidden.Should().BeFalse();
        carried.Updates.Should().BeEmpty();
    }

    private static PublishedFieldSettings Saved(MetadataV2Field field)
        => new() { Stored = [new LayerFieldConfiguration(field.Name, field.Alias, field.Domain, field.Hidden)] };

    private static MetadataV2Field Published(string name)
        => new() { Name = name, Title = name, Alias = name, Type = MetadataV2FieldType.String };

    private static MetadataV2FieldDomain Domain(string name, JsonElement code)
        => new() { Name = name, Type = "codedValue", CodedValues = [new MetadataV2CodedValue { Name = "First", Code = code }] };
}
