// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private const string LongInteger = "123456789012345678901234";
    private const string LongDecimal = "0.123456789012345678901";
    private const string BeyondInt64 = "9223372036854775808";

    [IntegrationTheory]
    [InlineData(PartialEditRoute.UpdateFeatures)]
    [InlineData(PartialEditRoute.ApplyEdits)]
    [InlineData(PartialEditRoute.Grpc)]
    [Operation(Operations.Update)]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.Grpc)]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/updateFeatures")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task PartialEdit_OfOneField_LeavesTheOtherNumbersAsStored(PartialEditRoute route)
    {
        var copy = await PublishIdentityLayerAsync(IdentityLayerStorage.EditableCopy);
        var id = (await copy.ReadIdsOnlyAsync()).Should().ContainSingle().Subject;
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($$"""
            UPDATE "{{_fixture.CurrentSchema}}".features
            SET attributes = attributes || '{"pin":{{LongInteger}},"rate":{{LongDecimal}},"serial":{{BeyondInt64}}}'
            WHERE layer_id = {{copy.LayerId}};
            """);

        await RenameAsync(copy, id, route);

        (await copy.ReadPublicIdByNameAsync("renamed")).Should().Be(id);
        (await ReadStoredNumbersAsync(copy.LayerId)).Should().Be($"{LongInteger}|{LongDecimal}|{BeyondInt64}");
    }

    public enum PartialEditRoute { UpdateFeatures, ApplyEdits, Grpc }

    private async Task RenameAsync(IdentityLayerClient copy, long id, PartialEditRoute route)
    {
        var update = "[{\"attributes\":{\"" + copy.IdField + "\":" + id.ToString(CultureInfo.InvariantCulture) + ",\"name\":\"renamed\"}}]";
        switch (route)
        {
            case PartialEditRoute.UpdateFeatures:
                await copy.UpdateFeaturesAsync(update);
                break;
            case PartialEditRoute.ApplyEdits:
                await copy.UpdateThroughApplyEditsAsync(update);
                break;
            default:
                using (var grpc = LayerGrpcClient.Create(_fixture))
                {
                    await grpc.UpdateAsync(_serviceName, _layerIndex!.Value, new Proto.Feature
                    {
                        Id = id,
                        Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "renamed" } }
                    });
                }

                break;
        }
    }

    private async Task<string> ReadStoredNumbersAsync(int layerId)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT concat_ws('|', attributes->>'pin', attributes->>'rate', attributes->>'serial')
            FROM "{_fixture.CurrentSchema}".features WHERE layer_id = {layerId};
            """;
        return (string)(await command.ExecuteScalarAsync())!;
    }
}
