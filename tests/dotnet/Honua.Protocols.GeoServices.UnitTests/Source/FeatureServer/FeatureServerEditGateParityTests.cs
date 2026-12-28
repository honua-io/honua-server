// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Collaboration.FeatureLocks;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Geometry.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Validation;
using Honua.Plugins.Abstractions;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed class FeatureServerEditGateParityTests
{
    [UnitTest]
    public async Task ProcessEditOperations_Add_AppliesCalculationRuleAndValidatesContingentValuesThroughFeatureEditGate()
    {
        var resource = GovernedResource(
            attributeRules:
            [
                new MetadataV2AttributeRule
                {
                    Name = "calc-size",
                    Type = MetadataV2AttributeRuleType.Calculation,
                    FieldName = "size",
                    ScriptExpression = "'S'",
                    TriggeringEvents = ["insert"],
                    IsEnabled = true
                }
            ],
            contingentGroups: [RedSmallOnlyContingentGroup()]);
        var handler = CreateHandler(Substitute.For<IFeatureReader>(), Substitute.For<IFilterExpressionService>());

        var context = await handler.ProcessEditOperationsAsync(
            new ApplyEditsRequest
            {
                Adds =
                [
                    new GeoServicesFeature
                    {
                        Attributes = new Dictionary<string, object?>
                        {
                            ["name"] = "valid-after-calc",
                            ["color"] = "red"
                        }
                    }
                ]
            },
            new FeatureServerEditsHandler.EditTarget { Resource = resource, StorageLayerId = 7 },
            CancellationToken.None);

        context.HasValidationErrors.Should().BeFalse();
        context.CreateFeatures.Should().ContainSingle().Which.Attributes["size"].Should().Be("S");
    }

    [UnitTest]
    public async Task ProcessEditOperations_Add_RejectsContingentValueViolationThroughFeatureEditGate()
    {
        var resource = GovernedResource(contingentGroups: [RedSmallOnlyContingentGroup()]);
        var handler = CreateHandler(Substitute.For<IFeatureReader>(), Substitute.For<IFilterExpressionService>());

        var context = await handler.ProcessEditOperationsAsync(
            new ApplyEditsRequest
            {
                Adds =
                [
                    new GeoServicesFeature
                    {
                        Attributes = new Dictionary<string, object?>
                        {
                            ["name"] = "bad-combo",
                            ["color"] = "red",
                            ["size"] = "L"
                        }
                    }
                ]
            },
            new FeatureServerEditsHandler.EditTarget { Resource = resource, StorageLayerId = 7 },
            CancellationToken.None);

        context.HasValidationErrors.Should().BeTrue();
        context.CreateFeatures.Should().BeEmpty();
        context.AddResults![0]!.Error!.Code.Should().Be(GeoServicesEditErrorCodes.ValidationFailed);
        context.AddResults[0]!.Error!.Description.Should().Contain("colorSize");
    }

    [UnitTest]
    public async Task ProcessEditOperations_Add_RejectsAValueOutsideTheRowsSubtypeDomain()
    {
        var resource = GovernedResource() with { Subtypes = RedSmallOnlySubtypes() };
        var handler = CreateHandler(Substitute.For<IFeatureReader>(), Substitute.For<IFilterExpressionService>());

        var context = await handler.ProcessEditOperationsAsync(
            new ApplyEditsRequest
            {
                Adds =
                [
                    new GeoServicesFeature
                    {
                        Attributes = new Dictionary<string, object?> { ["name"] = "large", ["color"] = "red", ["size"] = "L" }
                    }
                ]
            },
            new FeatureServerEditsHandler.EditTarget { Resource = resource, StorageLayerId = 7 },
            CancellationToken.None);

        context.HasValidationErrors.Should().BeTrue();
        context.CreateFeatures.Should().BeEmpty();
        context.AddResults![0]!.Error!.Description.Should().Contain("Subtype 'Red'");
    }

    public enum StoredColorVisibility { Visible, Masked }
    public enum SubtypeUpdateOutcome { Accepted, Rejected }

    public sealed record PartialUpdateSubtypeCase
    {
        public string? StoredColor { get; init; }
        public required string Size { get; init; }
        public StoredColorVisibility ColorVisibility { get; init; } = StoredColorVisibility.Visible;
        public required SubtypeUpdateOutcome Outcome { get; init; }
    }

    public static TheoryData<PartialUpdateSubtypeCase> PartialUpdateSubtypeCases => new()
    {
        new() { StoredColor = "red", Size = "S", Outcome = SubtypeUpdateOutcome.Accepted },
        new() { StoredColor = "red", Size = "S", ColorVisibility = StoredColorVisibility.Masked, Outcome = SubtypeUpdateOutcome.Rejected },
        new() { StoredColor = "red", Size = "L", Outcome = SubtypeUpdateOutcome.Rejected },
        new() { StoredColor = "red", Size = "L", ColorVisibility = StoredColorVisibility.Masked, Outcome = SubtypeUpdateOutcome.Rejected },
        new() { StoredColor = "red", Size = "M", ColorVisibility = StoredColorVisibility.Masked, Outcome = SubtypeUpdateOutcome.Rejected },
        new() { StoredColor = "blue", Size = "S", Outcome = SubtypeUpdateOutcome.Rejected },
        new() { StoredColor = null, Size = "S", Outcome = SubtypeUpdateOutcome.Rejected },
        new() { StoredColor = "blue", Size = "L", Outcome = SubtypeUpdateOutcome.Accepted },
    };

    [UnitTheory]
    [MemberData(nameof(PartialUpdateSubtypeCases))]
    public async Task ProcessEditOperations_PartialUpdate_UsesTheStoredRowsSubtypeDomain(PartialUpdateSubtypeCase scenario)
    {
        var resource = CreatePartialUpdateSubtypeResource();
        var stored = Feature.Create(
            11,
            null,
            ImmutableDictionary<string, object?>.Empty.Add("objectid", 11L).Add("color", scenario.StoredColor));
        if (scenario.ColorVisibility == StoredColorVisibility.Masked)
        {
            stored = stored with { Attributes = stored.Attributes.Remove("color"), EditValidationAttributes = stored.Attributes };
        }

        var handler = CreateHandler(StoredRowReader(stored), ObjectIdFilters());
        var context = await handler.ProcessEditOperationsAsync(
            new ApplyEditsRequest
            {
                Updates =
                [
                    new GeoServicesFeature { Attributes = new Dictionary<string, object?> { ["objectid"] = 11L, ["size"] = scenario.Size } }
                ]
            },
            new FeatureServerEditsHandler.EditTarget { Resource = resource, StorageLayerId = 7 },
            CancellationToken.None);

        var accepted = scenario.Outcome == SubtypeUpdateOutcome.Accepted;
        context.HasValidationErrors.Should().Be(!accepted);
        context.UpdateFeatures.Should().HaveCount(accepted ? 1 : 0);
        if (scenario.ColorVisibility == StoredColorVisibility.Masked && !accepted)
        {
            context.UpdateResults![0]!.Error!.Description.Should().NotContainEquivalentOf("red");
        }
    }

    private static MetadataV2Object CreatePartialUpdateSubtypeResource()
    {
        var governed = GovernedResource();
        var largeOnly = new MetadataV2FieldDomain
        {
            Type = "codedValue",
            CodedValues = [new MetadataV2CodedValue { Code = JsonElement.Parse("\"L\""), Name = "Large" }]
        };
        var subtypes = RedSmallOnlySubtypes();
        return governed with
        {
            SchemaFields = [.. governed.SchemaFields.Select(field => field.Name == "size" ? field with { Domain = largeOnly } : field)],
            Subtypes = subtypes with
            {
                Subtypes = [.. subtypes.Subtypes, new MetadataV2Subtype { Code = JsonElement.Parse("\"blue\""), Name = "Blue" }]
            }
        };
    }

    [UnitTheory]
    [InlineData("S")]
    [InlineData("L")]
    public async Task ProcessEditOperations_MaskedStoredValueOutsideItsDomain_IsNotNamedInTheRefusal(string size)
    {
        var governed = GovernedResource();
        var red = RedSmallOnlySubtypes().Subtypes[0];
        var salaryRange = new MetadataV2FieldDomain { Type = "range", Range = [JsonElement.Parse("0"), JsonElement.Parse("100")] };
        var resource = governed with
        {
            SchemaFields = [.. governed.SchemaFields, new MetadataV2Field { Name = "salary", Type = MetadataV2FieldType.Integer, Editable = true }],
            Subtypes = new MetadataV2Subtypes
            {
                SubtypeField = "color",
                Subtypes =
                [
                    red with
                    {
                        FieldOverrides = new Dictionary<string, MetadataV2SubtypeFieldOverride>
                        {
                            ["salary"] = new() { Domain = salaryRange },
                            ["size"] = red.FieldOverrides["size"]
                        }
                    }
                ]
            }
        };
        var visible = ImmutableDictionary<string, object?>.Empty.Add("objectid", 11L).Add("color", "red");
        var stored = Feature.Create(11, null, visible) with { EditValidationAttributes = visible.Add("salary", 250L) };
        var handler = CreateHandler(StoredRowReader(stored), ObjectIdFilters());

        var context = await handler.ProcessEditOperationsAsync(
            new ApplyEditsRequest
            {
                Updates = [new GeoServicesFeature { Attributes = new Dictionary<string, object?> { ["objectid"] = 11L, ["size"] = size } }]
            },
            new FeatureServerEditsHandler.EditTarget { Resource = resource, StorageLayerId = 7 },
            CancellationToken.None);

        context.UpdateResults![0]!.Error!.Description.Should().NotContain("250").And.NotContain("salary");
    }

    [UnitTheory]
    [InlineData("alice", "size", GeoServicesEditErrorCodes.NotPermitted)]
    [InlineData("alice", "name", GeoServicesEditErrorCodes.NotPermitted)]
    [InlineData("bob", "size", GeoServicesEditErrorCodes.ValidationFailed)]
    public async Task ProcessEditOperations_UpdateOfAnOwnedRow_AnswersOwnershipBeforeValues(string caller, string field, int expectedCode)
    {
        var stored = Feature.Create(
            11,
            null,
            ImmutableDictionary<string, object?>.Empty.Add("objectid", 11L).Add("owner", "bob").Add("color", "red").Add("size", "S"));
        var handler = CreateHandler(StoredRowReader(stored), ObjectIdFilters());

        var context = await handler.ProcessEditOperationsAsync(
            new ApplyEditsRequest
            {
                Updates = [new GeoServicesFeature { Attributes = new Dictionary<string, object?> { ["objectid"] = 11L, [field] = "XL" } }]
            },
            new FeatureServerEditsHandler.EditTarget
            {
                Resource = OwnedResourceWhoseHiddenSubtypeIsRecalculated(),
                StorageLayerId = 7,
                Principal = new EditPrincipal(caller, IsAuthenticated: true, IsAdmin: false),
            },
            CancellationToken.None);

        context.UpdateFeatures.Should().BeEmpty();
        context.UpdateResults![0]!.Error!.Code.Should().Be(expectedCode);
    }

    private static MetadataV2Object OwnedResourceWhoseHiddenSubtypeIsRecalculated()
    {
        var resource = CreatePartialUpdateSubtypeResource();
        return resource with
        {
            SchemaFields =
            [
                .. resource.SchemaFields.Select(static field => field.Name == "color" ? field with { Hidden = true } : field),
                new MetadataV2Field { Name = "owner", Type = MetadataV2FieldType.String },
            ],
            OwnerEditPolicy = new MetadataV2OwnerEditPolicy { Enabled = true, OwnerField = "owner" },
            AttributeRules =
            [
                new MetadataV2AttributeRule
                {
                    Name = "calc-color",
                    Type = MetadataV2AttributeRuleType.Calculation,
                    FieldName = "color",
                    ScriptExpression = "'blue'",
                    TriggeringEvents = ["update"],
                    IsEnabled = true
                }
            ],
        };
    }

    private static MetadataV2Subtypes RedSmallOnlySubtypes()
        => new()
        {
            SubtypeField = "color",
            Subtypes =
            [
                new MetadataV2Subtype
                {
                    Code = JsonElement.Parse("\"red\""),
                    Name = "Red",
                    FieldOverrides = new Dictionary<string, MetadataV2SubtypeFieldOverride>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["size"] = new()
                        {
                            Domain = new MetadataV2FieldDomain
                            {
                                Type = "codedValue",
                                CodedValues = [new MetadataV2CodedValue { Code = JsonElement.Parse("\"S\""), Name = "Small" }]
                            }
                        }
                    }
                }
            ]
        };

    [UnitTest]
    public async Task ProcessEditOperations_Delete_RejectsDeleteConstraintRuleThroughFeatureEditGate()
    {
        var resource = GovernedResource(attributeRules:
        [
            new MetadataV2AttributeRule
            {
                Name = "protect-locked",
                Type = MetadataV2AttributeRuleType.Constraint,
                ScriptExpression = "$feature.name != 'locked'",
                ErrorMessage = "Locked features cannot be deleted.",
                TriggeringEvents = ["delete"],
                IsEnabled = true
            }
        ]);
        var stored = Feature.Create(
            11,
            null,
            ImmutableDictionary<string, object?>.Empty.Add("objectid", 11L).Add("name", "locked"));
        var reader = StoredRowReader(stored);
        var handler = CreateHandler(reader, ObjectIdFilters());

        var context = await handler.ProcessEditOperationsAsync(
            new ApplyEditsRequest { Deletes = [11L] },
            new FeatureServerEditsHandler.EditTarget { Resource = resource, StorageLayerId = 7 },
            CancellationToken.None);

        context.HasValidationErrors.Should().BeTrue();
        context.DeleteIds.Should().BeEmpty();
        context.DeleteResults![0]!.Error!.Code.Should().Be(GeoServicesEditErrorCodes.ValidationFailed);
        context.DeleteResults[0]!.Error!.Description.Should().Contain("Locked features cannot be deleted.");
    }

    [UnitTest]
    public async Task ProcessEditOperations_DeleteAllowedByRule_GuardsTheWriteOnTheValidatedRow()
    {
        var resource = GovernedResource(attributeRules: [ProtectLockedRule()]);
        var stored = Feature.Create(
            11,
            null,
            ImmutableDictionary<string, object?>.Empty.Add("objectid", 11L).Add("name", "open"));
        var handler = CreateHandler(StoredRowReader(stored), ObjectIdFilters());

        var context = await handler.ProcessEditOperationsAsync(
            new ApplyEditsRequest { Deletes = [11L] },
            new FeatureServerEditsHandler.EditTarget { Resource = resource, StorageLayerId = 7 },
            CancellationToken.None);

        context.HasValidationErrors.Should().BeFalse();
        context.DeleteIds.Should().Equal(11L);
        context.DeleteRulePreconditions[11].ExpectedStateToken.Should().Be(FeatureStateToken.FromReadSnapshot(stored));
    }

    [UnitTest]
    public async Task ProcessEditOperations_NamedVersionDelete_JudgesTheRowResolvedInThatVersion()
    {
        var resource = GovernedResource(attributeRules: [ProtectLockedRule()]);
        var versionRow = Feature.Create(
            11,
            null,
            ImmutableDictionary<string, object?>.Empty.Add("objectid", 11L).Add("name", "locked"));
        var reader = StoredRowReader(versionRow);
        var handler = CreateHandler(reader, ObjectIdFilters());

        var context = await handler.ProcessEditOperationsAsync(
            new ApplyEditsRequest { Deletes = [11L] },
            new FeatureServerEditsHandler.EditTarget
            {
                Resource = resource,
                StorageLayerId = 7,
                VersionContext = new VersionContext { VersionId = Guid.NewGuid(), VersionName = "editor.branch" }
            },
            CancellationToken.None);

        context.DeleteIds.Should().BeEmpty();
        context.DeleteResults![0]!.Error!.Description.Should().Contain("Locked features cannot be deleted.");
        await reader.DidNotReceiveWithAnyArgs().GetAsync(default, default, default);
    }

    [UnitTest]
    public async Task ProcessEditOperations_PartialUpdateWithMaskedField_RejectsConstraintViolationAgainstStoredValue()
    {
        var context = await RunMaskedColorSizeUpdateAsync(GovernedResource(attributeRules: [RedRequiresSmallRule()]), "L");

        context.HasValidationErrors.Should().BeTrue();
        context.UpdateFeatures.Should().BeEmpty();
        context.UpdateResults![0]!.Error!.Code.Should().Be(GeoServicesEditErrorCodes.ValidationFailed);
        context.UpdateResults[0]!.Error!.Description.Should().Contain("Red items must stay small.");
    }

    [UnitTest]
    public async Task ProcessEditOperations_PartialUpdateWithMaskedField_AllowsCompliantConstraintAgainstStoredValue()
    {
        var context = await RunMaskedColorSizeUpdateAsync(GovernedResource(attributeRules: [RedRequiresSmallRule()]), "S");

        context.HasValidationErrors.Should().BeFalse();
        context.UpdateFeatures.Should().ContainSingle();
    }

    [UnitTest]
    public async Task ProcessEditOperations_PartialUpdateWithMaskedField_EvaluatesCalculationRuleUsingStoredValue()
    {
        var resource = GovernedResource(attributeRules:
        [
            new MetadataV2AttributeRule
            {
                Name = "tag-from-color",
                Type = MetadataV2AttributeRuleType.Calculation,
                FieldName = "name",
                ScriptExpression = "$feature.color",
                TriggeringEvents = ["update"],
                IsEnabled = true
            }
        ]);
        var context = await RunMaskedColorSizeUpdateAsync(resource, "M");

        context.HasValidationErrors.Should().BeFalse();
        var updated = context.UpdateFeatures.Should().ContainSingle().Subject;
        updated.Attributes["name"].Should().Be("red");
        updated.Attributes.Should().NotContainKey("color");
    }

    [UnitTest]
    public async Task ProcessEditOperations_PartialUpdateWithMaskedField_RejectsContingentValueViolationAgainstStoredValue()
    {
        var context = await RunMaskedColorSizeUpdateAsync(GovernedResource(contingentGroups: [RedSmallOnlyContingentGroup()]), "L");

        context.HasValidationErrors.Should().BeTrue();
        context.UpdateFeatures.Should().BeEmpty();
        context.UpdateResults![0]!.Error!.Code.Should().Be(GeoServicesEditErrorCodes.ValidationFailed);
        context.UpdateResults[0]!.Error!.Description.Should().Contain("colorSize");
    }

    [UnitTest]
    public async Task ProcessEditOperations_PartialUpdateWithMaskedField_AllowsCompliantContingentValueAgainstStoredValue()
    {
        var context = await RunMaskedColorSizeUpdateAsync(GovernedResource(contingentGroups: [RedSmallOnlyContingentGroup()]), "S");

        context.HasValidationErrors.Should().BeFalse();
        context.UpdateFeatures.Should().ContainSingle();
    }

    private static MetadataV2AttributeRule RedRequiresSmallRule()
        => new()
        {
            Name = "red-requires-small",
            Type = MetadataV2AttributeRuleType.Constraint,
            ScriptExpression = "$feature.color != 'red' || $feature.size == 'S'",
            ErrorMessage = "Red items must stay small.",
            TriggeringEvents = ["update"],
            IsEnabled = true
        };

    private static Task<FeatureServerEditsHandler.EditOperationContext> RunMaskedColorSizeUpdateAsync(
        MetadataV2Object resource, string updatedSize)
    {
        var full = ImmutableDictionary<string, object?>.Empty
            .Add("objectid", 11L)
            .Add("name", "shirt")
            .Add("color", "red")
            .Add("size", "S");
        var stored = Feature.Create(11, null, full.Remove("color")) with { EditValidationAttributes = full };
        var handler = CreateHandler(StoredRowReader(stored), ObjectIdFilters());
        return handler.ProcessEditOperationsAsync(
            new ApplyEditsRequest
            {
                Updates = [new GeoServicesFeature { Attributes = new Dictionary<string, object?> { ["objectid"] = 11L, ["size"] = updatedSize } }]
            },
            new FeatureServerEditsHandler.EditTarget { Resource = resource, StorageLayerId = 7 },
            CancellationToken.None);
    }

    [UnitTest]
    public async Task ProcessEditOperations_PartialUpdateWithMaskedSubtypeAndCalculatedField_RedactsDomainViolation()
    {
        var resource = CreatePartialUpdateSubtypeResource() with
        {
            AttributeRules =
            [
                new MetadataV2AttributeRule
                {
                    Name = "calc-size-invalid",
                    Type = MetadataV2AttributeRuleType.Calculation,
                    FieldName = "size",
                    ScriptExpression = "'M'",
                    TriggeringEvents = ["update"],
                    IsEnabled = true
                }
            ]
        };
        var full = ImmutableDictionary<string, object?>.Empty
            .Add("objectid", 11L)
            .Add("name", "before")
            .Add("color", "blue")
            .Add("size", "L");
        var stored = Feature.Create(11, null, full.Remove("color")) with { EditValidationAttributes = full };
        var handler = CreateHandler(StoredRowReader(stored), ObjectIdFilters());

        var context = await handler.ProcessEditOperationsAsync(
            new ApplyEditsRequest
            {
                Updates = [new GeoServicesFeature { Attributes = new Dictionary<string, object?> { ["objectid"] = 11L, ["name"] = "after" } }]
            },
            new FeatureServerEditsHandler.EditTarget { Resource = resource, StorageLayerId = 7 },
            CancellationToken.None);

        context.HasValidationErrors.Should().BeTrue();
        context.UpdateFeatures.Should().BeEmpty();
        context.UpdateResults![0]!.Error!.Description.Should().Be(FeatureEditGate.UnreadableDomainMessage);
    }

    [UnitTest]
    public async Task ProcessEditOperations_BatchUpdatesAndDeletesSameFeatureWithAttributeRules_RejectsBoth()
    {
        var resource = GovernedResource(attributeRules: [ProtectLockedRule()]);
        var stored = Feature.Create(
            11,
            null,
            ImmutableDictionary<string, object?>.Empty.Add("objectid", 11L).Add("name", "open"));
        var handler = CreateHandler(StoredRowReader(stored), ObjectIdFilters());

        var context = await handler.ProcessEditOperationsAsync(
            new ApplyEditsRequest
            {
                Updates = [new GeoServicesFeature { Attributes = new Dictionary<string, object?> { ["objectid"] = 11L, ["name"] = "locked" } }],
                Deletes = [11L]
            },
            new FeatureServerEditsHandler.EditTarget { Resource = resource, StorageLayerId = 7 },
            CancellationToken.None);

        context.HasValidationErrors.Should().BeTrue();
        context.UpdateFeatures.Should().BeEmpty();
        context.UpdateWriteFeatures.Should().BeEmpty();
        context.DeleteIds.Should().BeEmpty();
        context.UpdateResults![0]!.Error!.Code.Should().Be(GeoServicesEditErrorCodes.ValidationFailed);
        context.UpdateResults[0]!.Error!.Description.Should().Contain("update and delete the same feature");
        context.DeleteResults![0]!.Error!.Code.Should().Be(GeoServicesEditErrorCodes.ValidationFailed);
        context.DeleteResults[0]!.Error!.Description.Should().Contain("update and delete the same feature");
    }

    private static MetadataV2AttributeRule ProtectLockedRule()
        => new()
        {
            Name = "protect-locked",
            Type = MetadataV2AttributeRuleType.Constraint,
            ScriptExpression = "$feature.name != 'locked'",
            ErrorMessage = "Locked features cannot be deleted.",
            TriggeringEvents = ["delete"],
            IsEnabled = true
        };

    [UnitTheory]
    [InlineData("GEOGCS[\"WGS 84\",DATUM[\"WGS_1984\",SPHEROID[\"WGS 84\",6378137,298.257223563]]]", null)]
    [InlineData(null, "GEOGCRS[\"WGS 84\",DATUM[\"World Geodetic System 1984\"]]")]
    public async Task ProcessEditOperations_AddWithWktOnlySpatialReference_RefusesEditInsteadOfUsingLayerSrid(
        string? wkt,
        string? wkt2)
    {
        var resource = GovernedResource() with
        {
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = MetadataV2GeometryType.Point,
                PrimaryGeometryField = "geom"
            }
        };
        var handler = CreateHandler(Substitute.For<IFeatureReader>(), Substitute.For<IFilterExpressionService>());

        var context = await handler.ProcessEditOperationsAsync(
            CreateWktOnlyPointAddRequest(wkt, wkt2),
            new FeatureServerEditsHandler.EditTarget { Resource = resource, StorageLayerId = 7 },
            CancellationToken.None);

        context.HasValidationErrors.Should().BeTrue();
        context.CreateFeatures.Should().BeEmpty();
        var addResult = context.AddResults.Should().ContainSingle().Subject!;
        addResult.Success.Should().BeFalse();
        addResult.Error!.Code.Should().Be(GeoServicesEditErrorCodes.ValidationFailed);
        addResult.Error.Description.Should().ContainEquivalentOf("wkid");
    }

    private static ApplyEditsRequest CreateWktOnlyPointAddRequest(string? wkt, string? wkt2)
        => new()
        {
            Adds =
            [
                new GeoServicesFeature
                {
                    Geometry = new GeoServicesGeometry
                    {
                        X = 1.0,
                        Y = 2.0,
                        SpatialReference = new GeoServicesSpatialReference { Wkt = wkt, Wkt2 = wkt2 }
                    },
                    Attributes = new Dictionary<string, object?> { ["name"] = "wkt-only" }
                }
            ]
        };

    private static IFeatureReader StoredRowReader(Feature stored)
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [stored]));
        reader.GetAsync(Arg.Any<int>(), stored.Id, Arg.Any<CancellationToken>())
            .Returns(stored);
        return reader;
    }

    private static IFilterExpressionService ObjectIdFilters()
    {
        var filters = Substitute.For<IFilterExpressionService>();
        filters.Translate(Arg.Any<FilterExpression?>(), Arg.Any<MetadataV2Object>())
            .Returns(FilterTranslationResult.Success(null, new SqlFragment("objectid = @p", new object?[] { 11L })));
        return filters;
    }

    private static MetadataV2Object GovernedResource(
        IReadOnlyList<MetadataV2AttributeRule>? attributeRules = null,
        IReadOnlyList<MetadataV2ContingentValueGroup>? contingentGroups = null)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Name = "parcels" },
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Editable = true },
                new MetadataV2Field { Name = "color", Type = MetadataV2FieldType.String, Editable = true },
                new MetadataV2Field { Name = "size", Type = MetadataV2FieldType.String, Editable = true }
            ],
            AttributeRules = attributeRules ?? [],
            ContingentValueGroups = contingentGroups ?? []
        };

    private static MetadataV2ContingentValueGroup RedSmallOnlyContingentGroup()
        => new()
        {
            Name = "colorSize",
            Restrictive = true,
            Fields = ["color", "size"],
            ContingentValues =
            [
                new MetadataV2ContingentValue
                {
                    Id = 1,
                    Values = new Dictionary<string, MetadataV2ContingentFieldValue>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["color"] = new() { Type = "code", Code = JsonElement.Parse("\"red\"") },
                        ["size"] = new() { Type = "code", Code = JsonElement.Parse("\"S\"") }
                    }
                }
            ]
        };

    private static FeatureServerEditsHandler CreateHandler(IFeatureReader reader, IFilterExpressionService filters)
    {
        var geometryValidator = new GeometryValidator(
            Options.Create(new LimitsOptions()),
            Substitute.For<IGeometryTopologyValidator>(),
            NullLogger<GeometryValidator>.Instance);
        var geometryServices = new FeatureServerGeometryServices(geometryValidator);
        return new FeatureServerEditsHandler(
            new FeatureServerEditsDependencies(
                Substitute.For<IResourceValidator>(),
                Substitute.For<IFeatureWriter>(),
                reader,
                geometryServices,
                Substitute.For<IEditParameterAdapter<GeoServicesEditRequest>>(),
                Substitute.For<IEditProcessor>(),
                new FeatureMutationValidator(geometryValidator),
                filters,
                Substitute.For<IHttpContextAccessor>(),
                new FeatureMutationEventService(Substitute.For<IFeatureChangeEventPublisher>()),
                Substitute.For<IPluginEditPipeline>(),
                Substitute.For<IApplyEditsIdempotencyStore>(),
                Substitute.For<IFeatureEditGuard>(),
                Substitute.For<IFeatureLockService>()),
            NullLogger<FeatureServerEditsHandler>.Instance);
    }
}
