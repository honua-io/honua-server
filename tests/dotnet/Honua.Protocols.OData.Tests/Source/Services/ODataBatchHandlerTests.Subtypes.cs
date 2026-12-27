// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.OData.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.OData.Services;

public sealed partial class ODataBatchHandlerTests
{
    [UnitTheory]
    [InlineData("After", 200)]
    [InlineData("Elsewhere", 400)]
    public async Task ProcessBatchAsync_PatchOmittingTheSubtypeField_IsJudgedByTheStoredSubtypesDomain(string name, int expectedStatus)
    {
        var (reader, writer, _, _, _) = CreateTrackedStores();
        var stored = Feature.Create(42, null, ImmutableDictionary<string, object?>.Empty.Add("name", "Before").Add("kind", 2L));
        reader.GetAsync(1, 42, Arg.Any<CancellationToken>()).Returns(Task.FromResult<Feature?>(stored));
        reader.QueryAsync(1, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(QueryResult<Feature>.Create(1, ImmutableArray.Create(stored))));
        var context = CreateContext(reader, writer, SubtypedCities(), "alice", EditorRoles, ["editor"]);

        var response = await CreateSut(reader, writer).ProcessBatchAsync(
            context,
            new ODataBatchRequest { Requests = [NamePatch("patch", 42, name)] },
            "https://example.test",
            CancellationToken.None);

        response.Responses.Should().ContainSingle().Which.Status.Should().Be(expectedStatus);
    }

    private static TestMetadataV2GraphProvider SubtypedCities()
        => new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-layer-1",
                "cities",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
                    new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Domain = MetadataV2FieldDomainFixtures.CodedValue("Elsewhere") },
                    new MetadataV2Field { Name = "kind", Type = MetadataV2FieldType.Integer }
                ])
            .WithSubtypes("res-layer-1", new MetadataV2Subtypes
            {
                SubtypeField = "kind",
                Subtypes =
                [
                    new MetadataV2Subtype
                    {
                        Code = JsonElement.Parse("2"),
                        Name = "Town",
                        FieldOverrides = new Dictionary<string, MetadataV2SubtypeFieldOverride>
                        {
                            ["name"] = new() { Domain = MetadataV2FieldDomainFixtures.CodedValue("After") }
                        }
                    }
                ]
            })
            .AddService("svc-cities", "cities", protocols: ["OData"])
            .AddPublication("svc-cities-layer-1", "svc-cities", "res-layer-1", layerIndex: 1, publicationType: MetadataV2LayerType.ODataEntitySet)
            .BuildProvider();
}
