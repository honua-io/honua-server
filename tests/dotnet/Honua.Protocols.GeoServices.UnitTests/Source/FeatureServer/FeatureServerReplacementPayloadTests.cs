// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Protocols.GeoServices.Tests.Source.FeatureServer;

[Protocol(ProtocolNames.FeatureServer)]
public sealed class FeatureServerReplacementPayloadTests
{
    [UnitTest]
    [Operation(Operations.Update)]
    public void CreatePartialUpdateWritePayload_Replacement_LeavesUnchangedReadOnlyFieldsToTheWriter()
    {
        var resource = new MetadataV2Object
        {
            SchemaFields =
            [
                new() { Name = "name", Type = MetadataV2FieldType.String },
                new() { Name = "pin", Type = MetadataV2FieldType.Decimal, Editable = false },
            ],
        };
        var stored = Feature.Create(7, null, ImmutableDictionary<string, object?>.Empty.Add("name", "before").Add("pin", 1.2345678901234569E+23));
        var replacement = stored with { Attributes = stored.Attributes.SetItem("name", "after") };

        var payload = FeatureServerEditsHandler.CreatePartialUpdateWritePayload(
            replacement, stored, new GeoServicesFeature { Attributes = [], ReplaceAttributes = true }, requestHasGeometry: false, resource);

        payload.Attributes.Should().ContainSingle().Which.Should().Be(KeyValuePair.Create<string, object?>("name", "after"));
    }
}
