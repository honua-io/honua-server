// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

[Collection("Database")]
[Protocol(TestProtocols.Grpc)]
public sealed class GrpcEditorTrackingIntegrationTests : IAsyncLifetime
{
    private readonly TrackingTimeProvider _clock = new();
    private readonly WebAppFixture _fixture;

    public GrpcEditorTrackingIntegrationTests()
    {
        _fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Community)
            .ConfigureWebHost(builder => builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<TimeProvider>(_clock);
                services.AddAuthentication()
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
                services.PostConfigureAll<AuthenticationOptions>(options =>
                {
                    options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                    options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                    options.DefaultScheme = TestAuthHandler.SchemeName;
                });
            }));
    }

    private GrpcChannel? _channel;
    private Proto.FeatureService.FeatureServiceClient? _client;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        await _fixture.UpdateV2ResourceAsync(WebAppFixture.TestLayerId, resource => resource with
        {
            Editing = (resource.Editing ?? new MetadataV2ObjectEditing()) with
            {
                CreatorField = "creator", CreatedAtField = "created",
                EditorField = "editor", UpdatedAtField = "updated"
            },
            SchemaFields = [.. resource.SchemaFields,
                new MetadataV2Field { Name = "creator", Type = MetadataV2FieldType.String, Editable = false },
                new MetadataV2Field { Name = "editor", Type = MetadataV2FieldType.String, Editable = false },
                new MetadataV2Field { Name = "created", Type = MetadataV2FieldType.DateTime, Editable = false },
                new MetadataV2Field { Name = "updated", Type = MetadataV2FieldType.DateTime, Editable = false }]
        });
        _channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, _fixture.CreateHandler())
        });
        _client = new Proto.FeatureService.FeatureServiceClient(_channel);
    }

    public async Task DisposeAsync()
    {
        _channel?.Dispose();
        await _fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyEdits")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    public async Task ApplyEdits_EchoedTrackingFields_StoresServerIdentityAndPreservesCreation()
    {
        var createdAt = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var add = NewRequest();
        add.Adds.Add(ClientFeature());
        var added = await _client!.ApplyEditsAsync(add, Headers("alice"));
        var objectId = added.AddResults.Should().ContainSingle().Which.ObjectId;
        added.AddResults[0].Success.Should().BeTrue();
        var original = await StoredAttributesAsync(objectId);
        original.GetProperty("creator").GetString().Should().Be("alice");
        original.GetProperty("editor").GetString().Should().Be("alice");
        var created = original.GetProperty("created").GetInt64();
        created.Should().Be(createdAt);
        original.GetProperty("updated").GetInt64().Should().Be(created);

        _clock.UtcNow = _clock.UtcNow.AddMinutes(10);
        var update = NewRequest();
        var feature = ClientFeature();
        feature.Id = objectId;
        update.Updates.Add(feature);
        var updated = await _client.ApplyEditsAsync(update, Headers("bob"));
        updated.UpdateResults.Should().ContainSingle().Which.Success.Should().BeTrue();
        var stored = await StoredAttributesAsync(objectId);
        stored.GetProperty("creator").GetString().Should().Be("alice");
        stored.GetProperty("created").GetInt64().Should().Be(created);
        stored.GetProperty("editor").GetString().Should().Be("bob");
        stored.GetProperty("updated").GetInt64().Should().Be(_clock.GetUtcNow().ToUnixTimeMilliseconds());
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyEdits")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    public async Task ApplyEdits_MissingTrackingFields_StampsAllFields()
    {
        var request = NewRequest();
        request.Adds.Add(new Proto.Feature
        {
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "server stamped" } }
        });
        var response = await _client!.ApplyEditsAsync(request, Headers("alice"));
        var result = response.AddResults.Should().ContainSingle().Which;
        result.Success.Should().BeTrue();
        var stored = await StoredAttributesAsync(result.ObjectId);
        stored.GetProperty("creator").GetString().Should().Be("alice");
        stored.GetProperty("editor").GetString().Should().Be("alice");
        stored.GetProperty("created").GetInt64().Should().Be(_clock.GetUtcNow().ToUnixTimeMilliseconds());
        stored.GetProperty("updated").GetInt64().Should().Be(_clock.GetUtcNow().ToUnixTimeMilliseconds());
    }

    private static Proto.Feature ClientFeature() => new()
    {
        Attributes =
        {
            ["name"] = new Proto.AttributeValue { StringValue = "tracking test" },
            ["CREATOR"] = new Proto.AttributeValue { StringValue = "client supplied" },
            ["EDITOR"] = new Proto.AttributeValue { StringValue = "client supplied" },
            ["CREATED"] = new Proto.AttributeValue { DatetimeValue = 1 },
            ["UPDATED"] = new Proto.AttributeValue { DatetimeValue = 1 }
        }
    };

    private static Proto.ApplyEditsRequest NewRequest() => new()
    {
        ServiceId = WebAppFixture.TestServiceId, LayerId = WebAppFixture.TestLayerId
    };

    private Metadata Headers(string user) => new()
    {
        { "X-Honua-Test-Schema", _fixture.CurrentSchema! },
        { TestAuthHandler.UserHeader, user },
        { TestAuthHandler.RolesHeader, $"data-editor:{WebAppFixture.TestServiceId}" }
    };

    private sealed class TrackingTimeProvider : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private async Task<JsonElement> StoredAttributesAsync(long objectId)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT attributes::text FROM features WHERE layer_id = @layer AND objectid = @id";
        command.Parameters.AddWithValue("layer", WebAppFixture.TestLayerId);
        command.Parameters.AddWithValue("id", objectId);
        using var document = JsonDocument.Parse((string)(await command.ExecuteScalarAsync())!);
        return document.RootElement.Clone();
    }
}
