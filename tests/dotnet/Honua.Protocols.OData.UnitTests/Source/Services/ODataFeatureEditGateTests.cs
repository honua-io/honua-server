// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Honua.Tests.OwnerEdit;
using NSubstitute;

namespace Honua.Protocols.OData.UnitTests.Services;

public sealed class ODataFeatureEditGateTests
{
    private const int LayerId = 7;
    private const long ObjectId = 42;

    [UnitTest]
    public async Task Prepare_PutAfterPatch_JudgesReplacementWithoutThePatchValues()
    {
        var gate = await PrepareChangesetAsync(
            Patch(("status", "open")),
            Replacement(("name", "renamed")));

        gate.IsAllowed.Should().BeFalse();
        gate.ErrorMessage.Should().Contain("Status must be open");
    }

    [UnitTest]
    public async Task Prepare_PutAfterPatch_AllowsReplacementThatCarriesTheValue()
    {
        var gate = await PrepareChangesetAsync(
            Patch(("status", "open")),
            Replacement(("name", "renamed"), ("status", "open")));

        gate.IsAllowed.Should().BeTrue(gate.ErrorMessage);
    }

    [UnitTest]
    public async Task Prepare_EarlierPatch_IsJudgedWithoutLaterOperationValues()
    {
        var gate = await PrepareChangesetAsync(
            Patch(("name", "renamed")),
            Replacement(("name", "renamed"), ("status", "open")));

        gate.IsAllowed.Should().BeFalse();
        gate.ErrorMessage.Should().Contain("Status must be open");
    }

    private static Task<ODataFeatureEditGate.PreparedEdit> PrepareChangesetAsync(Feature first, Feature second)
        => ODataFeatureEditGate.PrepareAsync(
            new ODataFeatureEditGate.Target(LayerId, StatusOpenResource(), ClosedRowReader())
            {
                UpdatesAreCumulative = true,
            },
            new FeatureEditBatch { Updates = [first, second] },
            CancellationToken.None);

    private static Feature Patch(params (string Name, object? Value)[] attributes)
        => Replacement(attributes) with { PreserveOmittedMaskedAttributes = true };

    private static Feature Replacement(params (string Name, object? Value)[] attributes)
        => Feature.Create(
            ObjectId,
            null,
            attributes.ToImmutableDictionary(static entry => entry.Name, static entry => entry.Value));

    private static MetadataV2Object StatusOpenResource()
    {
        var resource = OwnerEditTestFixtures.CitiesResource(null);
        return resource with
        {
            SchemaFields =
            [
                .. resource.SchemaFields,
                new MetadataV2Field { Name = "status", Type = MetadataV2FieldType.String, Nullable = true, Editable = true },
            ],
            AttributeRules =
            [
                new MetadataV2AttributeRule
                {
                    Name = "status-open",
                    Type = MetadataV2AttributeRuleType.Constraint,
                    ScriptExpression = "$feature.status == 'open'",
                    ErrorMessage = "Status must be open.",
                    TriggeringEvents = ["update"],
                    IsEnabled = true,
                },
            ],
        };
    }

    private static IFeatureReader ClosedRowReader()
    {
        var reader = Substitute.For<IFeatureReader>();
        var stored = Feature.Create(
            ObjectId,
            null,
            ImmutableDictionary<string, object?>.Empty.Add("name", "visible").Add("status", "closed"));
        reader.QueryAsync(LayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [stored]));
        return reader;
    }
}
