// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class FeatureServerReplicaMaskedFieldTests : IAsyncLifetime
{
    private const string MaskedField = "notes";
    private const string UnknownField = "no_such_field";

    private readonly SwitchableFieldMaskSource _maskSource = new();
    private readonly WebAppFixture _fixture;

    public FeatureServerReplicaMaskedFieldTests()
    {
        _fixture = new WebAppFixture()
            .UsePrivateDatabase()
            .WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IFieldMaskSource>(_maskSource);
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _fixture.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId, capabilities: ["Query", "Sync"]);
        _fixture.UpdateV2ResourceSchemaField(0, new MetadataV2Field
        {
            Name = MaskedField,
            Type = MetadataV2FieldType.String,
            Nullable = true
        });

        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            VALUES (0, NULL, '{"name":"replica-mask-test","notes":"secret"}');
            """;
        await command.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.CreateReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    public async Task CreateReplica_LayerQueriesWhereNamingMaskedField_ReadsAsUnknownFieldAndDoesNotRegister()
    {
        _maskSource.SetMasked(MaskedField);
        var replicaStore = _fixture.GetService<IReplicaStore>();
        var before = await replicaStore.ListByServiceAsync(WebAppFixture.TestServiceId);

        using var masked = await PostJsonAsync("createReplica", new
        {
            replicaName = "masked-scope-test",
            layers = "0",
            syncModel = "perReplica",
            layerQueries = WhereScope(MaskedField),
            f = "json"
        });
        using var unknown = await PostJsonAsync("createReplica", new
        {
            replicaName = "unknown-scope-test",
            layers = "0",
            syncModel = "perReplica",
            layerQueries = WhereScope(UnknownField),
            f = "json"
        });

        await AssertSameGeoServicesFieldErrorAsync(masked, unknown);
        var after = await replicaStore.ListByServiceAsync(WebAppFixture.TestServiceId);
        after.Should().HaveCount(before.Count, "a rejected createReplica must not persist a replica");
    }

    [IntegrationTest]
    [Operation(Operations.ExtractChanges)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/extractChanges")]
    public async Task ExtractChanges_LayerQueriesWhereNamingMaskedField_ReadsAsUnknownField()
    {
        _maskSource.SetMasked(MaskedField);

        using var masked = await PostJsonAsync("extractChanges", new
        {
            layers = "0",
            layerQueries = WhereScope(MaskedField),
            f = "json"
        });
        using var unknown = await PostJsonAsync("extractChanges", new
        {
            layers = "0",
            layerQueries = WhereScope(UnknownField),
            f = "json"
        });

        await AssertSameGeoServicesFieldErrorAsync(masked, unknown);
    }

    [IntegrationTest]
    [Operation(Operations.CreateReplica, Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_StoredScopeFieldMaskedAfterCreation_RejectsAsBadRequest()
    {
        _maskSource.Clear();

        using var createdResponse = await PostJsonAsync("createReplica", new
        {
            replicaName = "masked-after-create",
            layers = "0",
            syncModel = "perReplica",
            layerQueries = WhereScope(MaskedField),
            f = "json"
        });
        var createdBody = await createdResponse.Content.ReadAsStringAsync();
        createdResponse.StatusCode.Should().Be(HttpStatusCode.OK, createdBody);
        using var createdJson = JsonDocument.Parse(createdBody);
        var replicaId = createdJson.RootElement.GetProperty("replicaID").GetString()!;

        // Now mask the field referenced by the stored replica scope.
        _maskSource.SetMasked(MaskedField);

        using var syncResponse = await PostJsonAsync("synchronizeReplica", new
        {
            replicaID = replicaId,
            syncDirection = "download",
            f = "json"
        });
        var syncBody = await syncResponse.Content.ReadAsStringAsync();

        using var syncJson = JsonDocument.Parse(syncBody);
        syncJson.RootElement.TryGetProperty("error", out _).Should().BeTrue(syncBody);
        syncJson.RootElement.GetProperty("error").GetProperty("code").GetInt32()
            .Should().Be((int)HttpStatusCode.BadRequest, syncBody);
        syncBody.Should().Contain(MaskedField);
    }

    [IntegrationTest]
    [Operation(Operations.CreateReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    public async Task CreateReplica_RefusedLayerWithLayerQueries_ReturnsForbidden()
    {
        _maskSource.Refuse();

        using var response = await PostJsonAsync("createReplica", new
        {
            replicaName = "refused-scope-test",
            layers = "0",
            syncModel = "perReplica",
            layerQueries = """{"0":{"queryOption":"useFilter","where":"1=1"}}""",
            f = "json"
        });

        await AssertForbiddenAsync(response);
    }

    [IntegrationTest]
    [Operation(Operations.ExtractChanges)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/extractChanges")]
    public async Task ExtractChanges_RefusedLayer_ReturnsForbidden()
    {
        _maskSource.Refuse();

        using var response = await PostJsonAsync("extractChanges", new
        {
            layers = "0",
            layerQueries = """{"0":{"queryOption":"useFilter","where":"1=1"}}""",
            f = "json"
        });

        await AssertForbiddenAsync(response);
    }

    private static string WhereScope(string field)
        => JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["0"] = new { queryOption = "useFilter", where = $"{field} = 'secret'" }
        });

    private Task<HttpResponseMessage> PostJsonAsync(string operation, object payload)
    {
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        return _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{operation}",
            content);
    }

    private static async Task AssertSameGeoServicesFieldErrorAsync(
        HttpResponseMessage masked,
        HttpResponseMessage unknown)
    {
        var maskedBody = await masked.Content.ReadAsStringAsync();
        var unknownBody = await unknown.Content.ReadAsStringAsync();

        masked.StatusCode.Should().Be(unknown.StatusCode, $"masked={maskedBody} unknown={unknownBody}");
        using var maskedJson = JsonDocument.Parse(maskedBody);
        using var unknownJson = JsonDocument.Parse(unknownBody);
        var maskedError = maskedJson.RootElement.GetProperty("error");
        var unknownError = unknownJson.RootElement.GetProperty("error");

        maskedError.GetProperty("code").GetInt32()
            .Should().Be((int)HttpStatusCode.BadRequest, $"masked={maskedBody}");
        maskedError.GetProperty("code").GetInt32()
            .Should().Be(unknownError.GetProperty("code").GetInt32(), $"masked={maskedBody} unknown={unknownBody}");
        maskedError.GetProperty("message").GetString()!
            .Should().Be(
                unknownError.GetProperty("message").GetString()!
                    .Replace(UnknownField, MaskedField, StringComparison.OrdinalIgnoreCase),
                $"masked={maskedBody} unknown={unknownBody}");
        maskedError.GetProperty("details")[0].GetString()!
            .Should().Be(
                unknownError.GetProperty("details")[0].GetString()!
                    .Replace(UnknownField, MaskedField, StringComparison.OrdinalIgnoreCase),
                $"masked={maskedBody} unknown={unknownBody}");
    }

    private static async Task AssertForbiddenAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        if (json.RootElement.TryGetProperty("error", out var error))
        {
            error.GetProperty("code").GetInt32().Should().Be((int)HttpStatusCode.Forbidden, body);
        }
        else
        {
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
        }
    }

    private sealed class SwitchableFieldMaskSource : IFieldMaskSource
    {
        private ImmutableArray<string> _masked = ImmutableArray<string>.Empty;
        private bool _refuse;

        public void Clear()
        {
            _refuse = false;
            _masked = ImmutableArray<string>.Empty;
        }

        public void SetMasked(params string[] fields)
        {
            _refuse = false;
            _masked = [.. fields];
        }

        public void Refuse() => _refuse = true;

        public Task<ImmutableArray<string>> ResolveAsync(
            MetadataV2Object resource,
            CancellationToken cancellationToken = default)
        {
            if (_refuse)
            {
                throw new ResourceAccessDeniedException();
            }

            return Task.FromResult(_masked);
        }
    }
}
