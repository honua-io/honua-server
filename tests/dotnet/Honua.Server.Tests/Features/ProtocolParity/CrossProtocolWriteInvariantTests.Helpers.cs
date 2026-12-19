// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using FluentAssertions;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.ProtocolParity;

public sealed partial class CrossProtocolWriteInvariantTests
{
    private sealed record ProbeLayer(
        string TableName,
        string ServiceName,
        int ServiceLayerIndex,
        int StorageLayerId,
        string LayerName,
        string WfsTypeName,
        string IdField);

    private sealed record ProbeLayerOptions
    {
        public bool AddRejectConstraint { get; init; }
        public bool EnableAttachments { get; init; }
    }

    private sealed record ProbeMaskScope(AsyncServiceScope Scope, Guid PolicyId) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>().DeletePolicyAsync(PolicyId);
            await Scope.DisposeAsync();
        }
    }

    private async Task<ProbeLayer> PublishProbeLayerAsync(string[] capabilities, ProbeLayerOptions? options = null)
    {
        var opts = options ?? new ProbeLayerOptions();
        var runId = Guid.NewGuid().ToString("N")[..8];
        var tableName = $"probe_write_{runId}";
        var serviceName = $"probe_write_{runId}";
        await CreateSeedTableAsync(tableName);
        var connectionId = await fixture.Host.GetTestSecureConnectionIdAsync()
            ?? throw new InvalidOperationException("No test secure connection.");
        var summary = await PublishLayerAsync(connectionId, new ProbePublishSpec(tableName, serviceName, capabilities)
        {
            EnableAttachments = opts.EnableAttachments
        });
        var serviceLayerIndex = summary.ServiceLayerIndex ?? 0;
        if (opts.AddRejectConstraint)
        {
            await InstallRejectTriggerAsync(summary.StorageLayerId);
        }

        return new ProbeLayer(
            tableName,
            serviceName,
            serviceLayerIndex,
            summary.StorageLayerId,
            $"Probe {tableName}",
            await FindWfsTypeNameAsync(summary.StorageLayerId),
            await FindObjectIdFieldAsync(serviceName, serviceLayerIndex));
    }

    private sealed record ProbePublishSpec(string TableName, string ServiceName, string[] Capabilities)
    {
        public bool EnableAttachments { get; init; }
    }

    private async Task CreateSeedTableAsync(string tableName)
    {
        await fixture.Host.Postgres.ExecuteDdlUnderLockAsync($"""
            CREATE EXTENSION IF NOT EXISTS postgis;
            CREATE TABLE public.{tableName} (
                id integer PRIMARY KEY,
                name text,
                secret_code text,
                owner text,
                note text,
                geom geometry(Point, 4326) NOT NULL
            );
            INSERT INTO public.{tableName} (id, name, secret_code, owner, note, geom)
            VALUES (1, 'seed-initial', '{SecretValue}', 'alice', 'ok', ST_SetSRID(ST_MakePoint(1.0, 2.0), 4326));
            """);
    }

    private async Task<PublishedLayerSummary> PublishLayerAsync(Guid connectionId, ProbePublishSpec spec)
    {
        var request = new PublishLayerRequest
        {
            Schema = "public",
            Table = spec.TableName,
            LayerName = $"Probe {spec.TableName}",
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            PrimaryKey = "id",
            Fields = ["id", "name", "secret_code", "owner", "note"],
            ServiceName = spec.ServiceName,
            Enabled = true,
            CreateEditableCopy = true,
            SupportsAttachments = spec.EnableAttachments,
            Capabilities = spec.Capabilities,
        };
        using var response = await fixture.Client.PostAsJsonAsync(
            $"/api/v1/admin/connections/{connectionId}/layers", request, JsonOptions);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, payload);
        return JsonSerializer.Deserialize<ApiResponse<PublishedLayerSummary>>(payload, JsonOptions)!.Data!;
    }

    private string FeaturesTable => fixture.Host.CurrentSchema is { Length: > 0 } schema ? $"{schema}.features" : "features";

    private async Task InstallRejectTriggerAsync(int storageLayerId)
    {
        var schema = fixture.Host.CurrentSchema is { Length: > 0 } current ? current : "public";
        var triggerName = $"trg_probe_reject_{storageLayerId}";
        var fnName = $"{schema}.fn_probe_reject_{storageLayerId}";
        await fixture.Host.Postgres.ExecuteDdlUnderLockAsync($"""
            CREATE OR REPLACE FUNCTION {fnName}() RETURNS trigger AS $$
            BEGIN
                IF NEW.layer_id = {storageLayerId} AND NEW.attributes->>'note' = '{RejectedNote}' THEN
                    RAISE EXCEPTION 'rejected note value' USING ERRCODE = 'check_violation';
                END IF;
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;
            CREATE TRIGGER {triggerName}
                BEFORE UPDATE ON {FeaturesTable}
                FOR EACH ROW
                EXECUTE FUNCTION {fnName}();
            """);
    }

    private async Task<long> InsertRowAsync(ProbeLayer layer, string name, string secretCode)
    {
        await using var conn = new NpgsqlConnection(fixture.Host.Postgres.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO {FeaturesTable} (layer_id, geometry, attributes)
            VALUES (@layerId, ST_SetSRID(ST_MakePoint(1.0, 2.0), 4326), @attrs::jsonb)
            RETURNING objectid
            """;
        cmd.Parameters.AddWithValue("layerId", layer.StorageLayerId);
        cmd.Parameters.AddWithValue("attrs", JsonSerializer.Serialize(new
        {
            name,
            secret_code = secretCode,
            owner = "alice",
            note = "ok"
        }));
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task<long> CountByNameAsync(ProbeLayer layer, string name)
    {
        await using var conn = new NpgsqlConnection(fixture.Host.Postgres.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT count(*) FROM {FeaturesTable} WHERE layer_id = @layerId AND attributes->>'name' = @name";
        cmd.Parameters.AddWithValue("layerId", layer.StorageLayerId);
        cmd.Parameters.AddWithValue("name", name);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task<string?> ReadStoredSecretAsync(ProbeLayer layer, long objectId)
    {
        await using var conn = new NpgsqlConnection(fixture.Host.Postgres.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT attributes->>'secret_code' FROM {FeaturesTable} WHERE layer_id = @layerId AND objectid = @id";
        cmd.Parameters.AddWithValue("layerId", layer.StorageLayerId);
        cmd.Parameters.AddWithValue("id", objectId);
        var result = await cmd.ExecuteScalarAsync();
        return result is DBNull ? null : (string?)result;
    }

    private async Task<ProbeMaskScope> MaskFieldAsync(ProbeLayer layer, string fieldName)
    {
        var scope = fixture.Host.Services.CreateAsyncScope();
        var policyId = Guid.NewGuid();
        await scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>().CreatePolicyAsync(new FieldMaskPolicy
        {
            PolicyId = policyId,
            Role = "*",
            Service = "*",
            Layer = layer.LayerName,
            Attribute = fieldName
        });
        return new ProbeMaskScope(scope, policyId);
    }

    private async Task AssertFeatureServerRollbackAsync(ProbeLayer layer, long targetId, string namePrefix)
    {
        var request = $"/rest/services/{layer.ServiceName}/FeatureServer/{layer.ServiceLayerIndex}/applyEdits";
        await SendFeatureServerBatchAsync(request, (layer.IdField, targetId), ($"{namePrefix}-rb", "true"));
        (await CountByNameAsync(layer, $"{namePrefix}-rb")).Should().Be(0, "FeatureServer rollbackOnFailure=true must roll back");

        await SendFeatureServerBatchAsync(request, (layer.IdField, targetId), ($"{namePrefix}-no", "false"));
        (await CountByNameAsync(layer, $"{namePrefix}-no")).Should().Be(1, "FeatureServer rollbackOnFailure=false must commit valid add");
    }

    private async Task SendFeatureServerBatchAsync(
        string request,
        (string IdField, long TargetId) target,
        (string AddName, string Rollback) spec)
    {
        var add = new JsonObject
        {
            ["geometry"] = new JsonObject { ["x"] = 3.0, ["y"] = 4.0, ["spatialReference"] = new JsonObject { ["wkid"] = 4326 } },
            ["attributes"] = new JsonObject { ["name"] = spec.AddName, ["note"] = "ok" }
        };
        var update = new JsonObject
        {
            ["attributes"] = new JsonObject { [target.IdField] = target.TargetId, ["note"] = RejectedNote }
        };
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["rollbackOnFailure"] = spec.Rollback,
            ["adds"] = new JsonArray(add).ToJsonString(),
            ["updates"] = new JsonArray(update).ToJsonString()
        });
        using var resp = await fixture.Client.PostAsync(request, form);
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task AssertWfsRollbackAsync(ProbeLayer layer, long targetId, string namePrefix)
    {
        var type = await ReadWfsTypeAsync(layer);
        var rid = $"{layer.WfsTypeName.Replace(':', '.')}.{targetId}";
        var rb = await SendWfsBatchAsync(type, (rid, $"{namePrefix}-rb"), "true");
        rb.Status.Should().BeGreaterThanOrEqualTo(400);
        (await CountByNameAsync(layer, $"{namePrefix}-rb")).Should().Be(0);

        var partial = await SendWfsBatchAsync(type, (rid, $"{namePrefix}-no"), "false");
        partial.Status.Should().Be(200);
        (await CountByNameAsync(layer, $"{namePrefix}-no")).Should().Be(1);
    }

    private sealed record WfsTypeInfo(string Namespace, string LocalName, string GeometryProperty);

    private async Task<WfsTypeInfo> ReadWfsTypeAsync(ProbeLayer layer)
    {
        var schema = XDocument.Parse(await fixture.Client.GetStringAsync(
            $"/wfs?SERVICE=WFS&REQUEST=DescribeFeatureType&VERSION=2.0.0&TYPENAMES={Uri.EscapeDataString(layer.WfsTypeName)}"));
        XNamespace xsd = "http://www.w3.org/2001/XMLSchema";
        var geom = schema.Descendants(xsd + "element")
            .Single(el => ((string?)el.Attribute("type"))?.StartsWith("gml:", StringComparison.Ordinal) == true)
            .Attribute("name")!.Value;
        return new WfsTypeInfo(schema.Root!.Attribute("targetNamespace")!.Value, layer.WfsTypeName[(layer.WfsTypeName.IndexOf(':') + 1)..], geom);
    }

    private async Task<(int Status, string Body)> SendWfsBatchAsync(
        WfsTypeInfo type,
        (string Rid, string AddName) spec,
        string rollback)
    {
        var xml = $$"""
            <wfs:Transaction service="WFS" version="2.0.0" rollbackOnFailure="{{rollback}}"
              xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:fes="http://www.opengis.net/fes/2.0"
              xmlns:gml="http://www.opengis.net/gml/3.2" xmlns:pt="{{type.Namespace}}">
              <wfs:Insert><pt:{{type.LocalName}}><pt:name>{{spec.AddName}}</pt:name><pt:note>ok</pt:note>
                <pt:{{type.GeometryProperty}}><gml:Point srsName="urn:ogc:def:crs:EPSG::4326"><gml:pos>4 3</gml:pos></gml:Point></pt:{{type.GeometryProperty}}>
              </pt:{{type.LocalName}}></wfs:Insert>
              <wfs:Update typeName="pt:{{type.LocalName}}">
                <wfs:Property><wfs:ValueReference>note</wfs:ValueReference><wfs:Value>{{RejectedNote}}</wfs:Value></wfs:Property>
                <fes:Filter><fes:ResourceId rid="{{spec.Rid}}" /></fes:Filter>
              </wfs:Update>
            </wfs:Transaction>
            """;
        using var content = new StringContent(xml, Encoding.UTF8, "application/xml");
        using var resp = await fixture.Client.PostAsync("/wfs", content);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    private async Task AssertOgcBatchRollbackAsync(ProbeLayer layer, long targetId, string namePrefix)
    {
        var batch = new
        {
            operations = new object[]
            {
                new { id = "c1", type = "CREATE", feature = new { type = "Feature", geometry = GeoPoint(3, 4), properties = new { name = namePrefix, note = "ok" } } },
                new { id = "u1", type = "UPDATE", featureId = targetId.ToString(CultureInfo.InvariantCulture), feature = new { type = "Feature", geometry = GeoPoint(3, 4), properties = new { name = "seed", note = RejectedNote } } }
            }
        };
        using var batchContent = JsonContent(batch);
        using var resp = await fixture.Client.PostAsync($"/ogc/features/collections/{layer.StorageLayerId}/items/batch", batchContent);
        ((int)resp.StatusCode).Should().BeGreaterThanOrEqualTo(400);
        (await CountByNameAsync(layer, namePrefix)).Should().Be(0);
    }

    private async Task AssertGrpcRollbackAsync(ProbeLayer layer, long targetId, string namePrefix)
    {
        using var channel = CreateGrpcChannel();
        var client = new Proto.FeatureService.FeatureServiceClient(channel);
        var headers = GrpcHeaders();

        var rbReq = BuildGrpcMixedRequest(layer, targetId, ($"{namePrefix}-rb", true));
        var rbResp = await client.ApplyEditsAsync(rbReq, headers);
        rbResp.UpdateResults[0].Success.Should().BeFalse();
        (await CountByNameAsync(layer, $"{namePrefix}-rb")).Should().Be(0);

        var partialReq = BuildGrpcMixedRequest(layer, targetId, ($"{namePrefix}-no", false));
        var partialResp = await client.ApplyEditsAsync(partialReq, headers);
        partialResp.AddResults[0].Success.Should().BeTrue();
        partialResp.UpdateResults[0].Success.Should().BeFalse();
        (await CountByNameAsync(layer, $"{namePrefix}-no")).Should().Be(1);
    }

    private static Proto.ApplyEditsRequest BuildGrpcMixedRequest(ProbeLayer layer, long targetId, (string AddName, bool Rollback) spec)
        => new()
        {
            ServiceId = layer.ServiceName,
            LayerId = layer.ServiceLayerIndex,
            RollbackOnFailure = spec.Rollback,
            Adds =
            {
                new Proto.Feature
                {
                    Geometry = new Proto.Geometry { Point = new Proto.PointGeometry { X = 3, Y = 4 } },
                    Attributes = { ["name"] = new Proto.AttributeValue { StringValue = spec.AddName }, ["note"] = new Proto.AttributeValue { StringValue = "ok" } }
                }
            },
            Updates =
            {
                new Proto.Feature
                {
                    Id = targetId,
                    Attributes = { ["note"] = new Proto.AttributeValue { StringValue = RejectedNote } }
                }
            }
        };

    private async Task UpdateWithoutSecretAsync(ProbeLayer layer, long rowId)
    {
        using var ogcPutBody = GeoJsonContent(new { type = "Feature", geometry = GeoPoint(1, 2), properties = new { name = "ogc-put" } });
        using var ogcPut = await fixture.Client.PutAsync($"/ogc/features/collections/{layer.StorageLayerId}/items/{rowId}", ogcPutBody);
        ogcPut.StatusCode.Should().Be(HttpStatusCode.OK, await ogcPut.Content.ReadAsStringAsync());

        using var ogcPatchBody = MergePatchContent(new { properties = new { name = "ogc-patch" } });
        using var ogcPatch = await fixture.Client.PatchAsync($"/ogc/features/collections/{layer.StorageLayerId}/items/{rowId}", ogcPatchBody);
        ogcPatch.StatusCode.Should().Be(HttpStatusCode.OK, await ogcPatch.Content.ReadAsStringAsync());

        using var odataPatchBody = JsonContent(new { Attributes = new { name = "odata-patch" } });
        using var odataPatch = await fixture.Client.PatchAsync($"/odata/Features({layer.StorageLayerId},{rowId})", odataPatchBody);
        odataPatch.StatusCode.Should().Be(HttpStatusCode.OK, await odataPatch.Content.ReadAsStringAsync());

        using var odataPutBody = JsonContent(new { Geometry = GeoPoint(1, 2), Attributes = new { name = "odata-put" } });
        using var odataPut = await fixture.Client.PutAsync($"/odata/Features({layer.StorageLayerId},{rowId})", odataPutBody);
        odataPut.StatusCode.Should().Be(HttpStatusCode.OK, await odataPut.Content.ReadAsStringAsync());

        var type = await ReadWfsTypeAsync(layer);
        var rid = $"{layer.WfsTypeName.Replace(':', '.')}.{rowId}";
        var wfs = await SendWfsUpdateNameAsync(type, rid, "wfs-update");
        wfs.Status.Should().Be(200, wfs.Body);

        await SendGeoServicesUpdateAsync(layer, rowId, new JsonObject { [layer.IdField] = rowId, ["name"] = "fs" });
        await SendGrpcUpdateAsync(layer, rowId, new Dictionary<string, string> { ["name"] = "grpc" });
    }

    private async Task ClearOgcPropertiesAsync(ProbeLayer layer, long rowId)
    {
        using var body = MergePatchContent(new { properties = (object?)null });
        using var resp = await fixture.Client.PatchAsync($"/ogc/features/collections/{layer.StorageLayerId}/items/{rowId}", body);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
    }

    private static object BuildODataAtomicRollbackBody(int storageLayerId, long targetId, string createdName)
        => new
        {
            requests = new object[]
            {
                new
                {
                    id = "c1",
                    method = "POST",
                    url = $"Layers({storageLayerId})/Features",
                    atomicityGroup = "g1",
                    headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" },
                    body = new { Geometry = GeoPoint(10, 20), Attributes = new { name = createdName, note = "ok" } }
                },
                new
                {
                    id = "u1",
                    method = "PATCH",
                    url = $"Features(LayerId={storageLayerId},ObjectId={targetId})",
                    atomicityGroup = "g1",
                    headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" },
                    body = new { Attributes = new { note = RejectedNote } }
                }
            }
        };

    private async Task<(int Status, string Body)> AttemptSecretOverwriteAsync(ProbeLayer layer, long rowId, string protocol)
    {
        const string tampered = "TAMPERED-VALUE";
        var rid = $"{layer.WfsTypeName.Replace(':', '.')}.{rowId}";
        return protocol switch
        {
            "ogc-put" => await SendGeoJsonPutAsync($"/ogc/features/collections/{layer.StorageLayerId}/items/{rowId}",
                new { type = "Feature", geometry = GeoPoint(1, 2), properties = new { name = "x", secret_code = tampered } }),
            "ogc-patch" => await SendMergePatchAsync($"/ogc/features/collections/{layer.StorageLayerId}/items/{rowId}",
                new { properties = new { secret_code = tampered } }),
            "odata-patch" => await SendJsonPatchAsync($"/odata/Features({layer.StorageLayerId},{rowId})",
                new { Attributes = new { secret_code = tampered } }),
            "odata-put" => await SendJsonPutAsync($"/odata/Features({layer.StorageLayerId},{rowId})",
                new { Geometry = GeoPoint(1, 2), Attributes = new { name = "x", secret_code = tampered } }),
            "wfs-update" => await SendWfsUpdateSecretAsync(await ReadWfsTypeAsync(layer), rid, tampered),
            "wfs-replace" => await SendWfsReplaceSecretAsync(await ReadWfsTypeAsync(layer), rid, tampered),
            "geoservices" => await SendGeoServicesUpdateAsync(layer, rowId, new JsonObject { [layer.IdField] = rowId, ["secret_code"] = tampered }),
            "grpc" => await SendGrpcUpdateAsync(layer, rowId, new Dictionary<string, string> { ["secret_code"] = tampered }),
            _ => throw new ArgumentOutOfRangeException(nameof(protocol), protocol, null)
        };
    }

    private async Task<(int Status, string Body)> SendGeoJsonPutAsync(string url, object payload)
    {
        using var body = GeoJsonContent(payload);
        using var resp = await fixture.Client.PutAsync(url, body);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    private async Task<(int Status, string Body)> SendMergePatchAsync(string url, object payload)
    {
        using var body = MergePatchContent(payload);
        using var resp = await fixture.Client.PatchAsync(url, body);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    private async Task<(int Status, string Body)> SendJsonPatchAsync(string url, object payload)
    {
        using var body = JsonContent(payload);
        using var resp = await fixture.Client.PatchAsync(url, body);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    private async Task<(int Status, string Body)> SendJsonPutAsync(string url, object payload)
    {
        using var body = JsonContent(payload);
        using var resp = await fixture.Client.PutAsync(url, body);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    private async Task AssertUpdateOnlyCapabilitiesAsync(ProbeLayer layer, long rowId)
    {
        using var ogcCreateBody = GeoJsonContent(new { type = "Feature", geometry = GeoPoint(1, 2), properties = new { name = "x" } });
        using var ogcCreate = await fixture.Client.PostAsync($"/ogc/features/collections/{layer.StorageLayerId}/items", ogcCreateBody);
        ((int)ogcCreate.StatusCode).Should().BeInRange(400, 499);
        using var ogcDelete = await fixture.Client.DeleteAsync($"/ogc/features/collections/{layer.StorageLayerId}/items/{rowId}");
        ((int)ogcDelete.StatusCode).Should().BeInRange(400, 499);
        using var odataCreateBody = JsonContent(new { Geometry = GeoPoint(1, 2), Attributes = new { name = "x" } });
        using var odataCreate = await fixture.Client.PostAsync($"/odata/Layers({layer.StorageLayerId})/Features", odataCreateBody);
        ((int)odataCreate.StatusCode).Should().BeInRange(400, 499);
        using var odataDelete = await fixture.Client.DeleteAsync($"/odata/Features({layer.StorageLayerId},{rowId})");
        ((int)odataDelete.StatusCode).Should().BeInRange(400, 499);
        await AssertGeoServicesDeleteDeniedAsync(layer, rowId);
        await AssertGrpcDeleteDeniedAsync(layer, rowId);
        await AssertWfsUpdateOnlyAsync(layer, rowId);
    }

    private async Task AssertGeoServicesDeleteDeniedAsync(ProbeLayer layer, long rowId)
    {
        using var fsForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["deletes"] = rowId.ToString(CultureInfo.InvariantCulture)
        });
        using var fsResp = await fixture.Client.PostAsync(
            $"/rest/services/{layer.ServiceName}/FeatureServer/{layer.ServiceLayerIndex}/applyEdits", fsForm);
        var fsBody = await fsResp.Content.ReadAsStringAsync();
        using var fsDoc = JsonDocument.Parse(fsBody);
        fsDoc.RootElement.TryGetProperty("error", out var fsError).Should().BeTrue(fsBody);
        fsError.GetProperty("code").GetInt32().Should().BeInRange(400, 499);
    }

    private async Task AssertGrpcDeleteDeniedAsync(ProbeLayer layer, long rowId)
    {
        using var grpcChannel = CreateGrpcChannel();
        var grpcClient = new Proto.FeatureService.FeatureServiceClient(grpcChannel);
        Func<Task> grpcDelete = async () => await grpcClient.ApplyEditsAsync(
            new Proto.ApplyEditsRequest { ServiceId = layer.ServiceName, LayerId = layer.ServiceLayerIndex, Deletes = { rowId } },
            GrpcHeaders());
        await grpcDelete.Should().ThrowAsync<RpcException>();
    }

    private async Task AssertWfsUpdateOnlyAsync(ProbeLayer layer, long rowId)
    {
        var wfsType = await ReadWfsTypeAsync(layer);
        var rid = $"{layer.WfsTypeName.Replace(':', '.')}.{rowId}";
        var wfsDelete = $$"""
            <wfs:Transaction service="WFS" version="2.0.0"
              xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:fes="http://www.opengis.net/fes/2.0">
              <wfs:Delete typeName="{{layer.WfsTypeName}}"><fes:Filter><fes:ResourceId rid="{{rid}}" /></fes:Filter></wfs:Delete>
            </wfs:Transaction>
            """;
        using var wfsDelContent = new StringContent(wfsDelete, Encoding.UTF8, "application/xml");
        using var wfsDelResp = await fixture.Client.PostAsync("/wfs", wfsDelContent);
        ((int)wfsDelResp.StatusCode).Should().BeInRange(400, 499);
        var wfsUpdate = await SendWfsUpdateNameAsync(wfsType, rid, "allowed-update");
        wfsUpdate.Status.Should().Be(200, wfsUpdate.Body);
    }

    private async Task<long> UploadAttachmentAsync(ProbeLayer layer, long featureId, string text)
    {
        using var form = new MultipartFormDataContent();
        using var file = new ByteArrayContent(Encoding.UTF8.GetBytes(text));
        file.Headers.ContentType = MediaTypeHeaderValue.Parse("text/plain");
        form.Add(file, "attachment", "probe.txt");
        using var resp = await fixture.Client.PostAsync(
            $"/rest/services/{layer.ServiceName}/FeatureServer/{layer.ServiceLayerIndex}/{featureId}/addAttachment", form);
        var body = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("addAttachmentResult").GetProperty("objectId").GetInt64();
    }

    private async Task<(int Status, string Body)> SendWfsUpdateNameAsync(WfsTypeInfo type, string rid, string name)
        => await SendWfsSinglePropertyUpdateAsync(type, rid, ("name", name));

    private async Task<(int Status, string Body)> SendWfsUpdateSecretAsync(WfsTypeInfo type, string rid, string value)
        => await SendWfsSinglePropertyUpdateAsync(type, rid, ("secret_code", value));

    private async Task<(int Status, string Body)> SendWfsSinglePropertyUpdateAsync(WfsTypeInfo type, string rid, (string Name, string Value) prop)
    {
        var xml = $$"""
            <wfs:Transaction service="WFS" version="2.0.0"
              xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:fes="http://www.opengis.net/fes/2.0"
              xmlns:pt="{{type.Namespace}}">
              <wfs:Update typeName="pt:{{type.LocalName}}">
                <wfs:Property><wfs:ValueReference>{{prop.Name}}</wfs:ValueReference><wfs:Value>{{prop.Value}}</wfs:Value></wfs:Property>
                <fes:Filter><fes:ResourceId rid="{{rid}}" /></fes:Filter>
              </wfs:Update>
            </wfs:Transaction>
            """;
        using var content = new StringContent(xml, Encoding.UTF8, "application/xml");
        using var resp = await fixture.Client.PostAsync("/wfs", content);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    private async Task<(int Status, string Body)> SendWfsReplaceSecretAsync(WfsTypeInfo type, string rid, string value)
    {
        var xml = $$"""
            <wfs:Transaction service="WFS" version="2.0.0"
              xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:fes="http://www.opengis.net/fes/2.0"
              xmlns:gml="http://www.opengis.net/gml/3.2" xmlns:pt="{{type.Namespace}}">
              <wfs:Replace>
                <pt:{{type.LocalName}}><pt:name>r</pt:name><pt:secret_code>{{value}}</pt:secret_code>
                  <pt:{{type.GeometryProperty}}><gml:Point srsName="urn:ogc:def:crs:EPSG::4326"><gml:pos>2 1</gml:pos></gml:Point></pt:{{type.GeometryProperty}}>
                </pt:{{type.LocalName}}>
                <fes:Filter><fes:ResourceId rid="{{rid}}" /></fes:Filter>
              </wfs:Replace>
            </wfs:Transaction>
            """;
        using var content = new StringContent(xml, Encoding.UTF8, "application/xml");
        using var resp = await fixture.Client.PostAsync("/wfs", content);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    private async Task<(int Status, string Body)> SendGeoServicesUpdateAsync(ProbeLayer layer, long rowId, JsonObject attributes)
    {
        var feature = new JsonObject { ["attributes"] = attributes };
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["rollbackOnFailure"] = "true",
            ["updates"] = new JsonArray(feature).ToJsonString()
        });
        using var resp = await fixture.Client.PostAsync(
            $"/rest/services/{layer.ServiceName}/FeatureServer/{layer.ServiceLayerIndex}/applyEdits", form);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    private async Task<(int Status, string Body)> SendGrpcUpdateAsync(ProbeLayer layer, long rowId, Dictionary<string, string> attributes)
    {
        using var channel = CreateGrpcChannel();
        var client = new Proto.FeatureService.FeatureServiceClient(channel);
        var feature = new Proto.Feature { Id = rowId };
        foreach (var (k, v) in attributes)
        {
            feature.Attributes[k] = new Proto.AttributeValue { StringValue = v };
        }

        try
        {
            var resp = await client.ApplyEditsAsync(
                new Proto.ApplyEditsRequest { ServiceId = layer.ServiceName, LayerId = layer.ServiceLayerIndex, RollbackOnFailure = true, Updates = { feature } },
                GrpcHeaders());
            return (200, resp.ToString());
        }
        catch (RpcException ex)
        {
            return ((int)ex.StatusCode, ex.Status.Detail);
        }
    }

    private GrpcChannel CreateGrpcChannel()
        => GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, fixture.Host.CreateHandler())
        });

    private Metadata GrpcHeaders()
    {
        var headers = new Metadata { { "X-API-Key", WebAppFixture.SharedAdminPassword } };
        if (fixture.Host.CurrentSchema is not null)
        {
            headers.Add("X-Honua-Test-Schema", fixture.Host.CurrentSchema);
        }

        return headers;
    }

    private async Task<string> FindObjectIdFieldAsync(string serviceName, int serviceLayerIndex)
    {
        using var info = JsonDocument.Parse(await fixture.Client.GetStringAsync(
            $"/rest/services/{serviceName}/FeatureServer/{serviceLayerIndex}?f=json"));
        return info.RootElement.GetProperty("objectIdField").GetString()!;
    }

    private async Task<string> FindWfsTypeNameAsync(int storageLayerId)
    {
        using var col = JsonDocument.Parse(await fixture.Client.GetStringAsync($"/ogc/features/collections/{storageLayerId}?f=json"));
        var title = col.RootElement.GetProperty("title").GetString();
        var caps = XDocument.Parse(await fixture.Client.GetStringAsync("/wfs?service=WFS&version=2.0.0&request=GetCapabilities"));
        return caps.Descendants()
            .Where(static el => el.Name.LocalName == "FeatureType")
            .Where(ft => ft.Elements().Any(c => c.Name.LocalName == "Title" && c.Value == title))
            .Select(static ft => ft.Elements().First(static c => c.Name.LocalName == "Name").Value)
            .Single();
    }

    private static object GeoPoint(double x, double y) => new { type = "Point", coordinates = new[] { x, y } };

    private static StringContent JsonContent(object body)
        => new(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");

    private static StringContent GeoJsonContent(object body)
        => new(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/geo+json");

    private static StringContent MergePatchContent(object body)
        => new(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/merge-patch+json");
}
