// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTheory]
    [InlineData(true)]
    [InlineData(false)]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishRetainedTable_PreservesGlobalIdAndAttachmentMetadataWithoutEnablingEdits(bool supportsAttachments)
    {
        await using (var connection = await _fixture.Postgres.GetConnectionAsync())
        await using (var command = new NpgsqlCommand(
            $"ALTER TABLE public.{_tableName} ADD COLUMN stable_id uuid NOT NULL DEFAULT '090cfe5f-e253-4e2e-ae8c-0b8f526ff310'::uuid", connection))
        {
            await command.ExecuteNonQueryAsync();
        }

        var request = new PublishLayerRequest
        {
            Schema = _schema,
            Table = _tableName,
            LayerName = _tableName,
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            PrimaryKey = "id",
            GlobalIdField = "STABLE_ID",
            SupportsAttachments = supportsAttachments,
            ServiceName = _serviceName
        };
        var response = await _client.PostAsync($"/api/v1/admin/connections/{_connectionId}/layers",
            JsonContent.Create(request, options: _jsonOptions));
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, payload);
        TrackPublishedLayer(JsonSerializer.Deserialize<ApiResponse<PublishedLayerSummary>>(payload, _jsonOptions)!.Data!);

        var snapshot = _fixture.GetCurrentV2GraphSnapshot();
        var datasetId = snapshot.Graph.StorageBindings.Single(binding => binding.StorageLayerId == _layerId).ObjectId;
        var publication = snapshot.Graph.Publications.Single(candidate =>
            candidate.ObjectId == datasetId && candidate.LayerIndex == _layerIndex &&
            candidate.LayerTypeValue.Value == MetadataV2LayerType.EsriFeatureLayer);
        var resource = snapshot.Graph.Resources.Single(candidate => candidate.Metadata.Id == publication.ResourceId);
        resource.Editing!.GlobalIdField.Should().Be("stable_id");
        resource.Editing.SupportsAttachments.Should().Be(supportsAttachments);
        resource.Editing.CanModify.Should().BeFalse();

        var metadataResponse = await _client.GetAsync($"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}?f=json");
        metadataResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var metadata = JsonDocument.Parse(await metadataResponse.Content.ReadAsStringAsync());
        metadata.RootElement.GetProperty("globalIdField").GetString().Should().Be("stable_id");
        metadata.RootElement.GetProperty("hasAttachments").GetBoolean().Should().Be(supportsAttachments);
        metadata.RootElement.GetProperty("capabilities").GetString().Should().NotContain("Editing");
        var field = metadata.RootElement.GetProperty("fields").EnumerateArray()
            .Single(value => value.GetProperty("name").GetString() == "stable_id");
        field.GetProperty("type").GetString().Should().Be("esriFieldTypeGlobalID");
        field.GetProperty("editable").GetBoolean().Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("POST /api/v1/admin/forms")]
    [Endpoint("POST /api/v1/admin/forms/{formId}/versions/{formVersion}/validate")]
    public async Task PublishManagedEditableLayer_WithAttachments_SetsCanModifyTrueAndPassesFormValidation()
    {
        await UseServerFeatureStoreConnectionAsync();

        var published = await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = _schema,
            Table = _tableName,
            LayerName = _tableName,
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            PrimaryKey = "id",
            Fields = _idNamePopulationFields,
            StorageMode = "managed",
            SupportsAttachments = true,
            Capabilities = ["Query", "Extract", "Create", "Update", "Delete"],
            ServiceName = _serviceName
        });
        TrackPublishedLayer(published);

        var snapshot = _fixture.GetCurrentV2GraphSnapshot();
        var datasetId = snapshot.Graph.StorageBindings.Single(binding => binding.StorageLayerId == _layerId).ObjectId;
        var publication = snapshot.Graph.Publications.Single(candidate =>
            candidate.ObjectId == datasetId && candidate.LayerIndex == _layerIndex &&
            candidate.LayerTypeValue.Value == MetadataV2LayerType.EsriFeatureLayer);
        var resource = snapshot.Graph.Resources.Single(candidate => candidate.Metadata.Id == publication.ObjectId);
        resource.Editing.Should().NotBeNull();
        resource.Editing!.SupportsAttachments.Should().BeTrue();
        resource.Editing.CanModify.Should().BeTrue();

        var validation = await CreateAndValidateManagedFormAsync(_serviceName, _layerIndex!.Value);
        validation.IsValid.Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Operation(Operations.Update)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task PublishLayer_WithEditorTracking_ExposesEditFieldsInfoAndStampsUpdates()
    {
        await AddEditorTrackingColumnsAsync();
        var published = await PublishEditableLayerWithTrackingAsync();
        TrackPublishedLayer(published);

        var objectIdField = await AssertEditFieldsMetadataAsync();
        var targetId = await QueryFirstFeatureIdAsync(objectIdField);
        await ApplySpoofedEditorUpdateAsync(objectIdField, targetId);

        var attributes = await QueryFirstFeatureAttributesAsync();
        attributes.GetProperty("name").GetString().Should().Be("Updated Parcel");
        var editor = attributes.GetProperty("last_edited_user").GetString();
        editor.Should().NotBeNullOrWhiteSpace("updates must stamp the editor field");
        editor.Should().NotBe("spoofed-client");
        attributes.GetProperty("last_edited_date").ValueKind.Should().NotBe(
            JsonValueKind.Null,
            "updates must stamp the edit date field");
    }

    private async Task AddEditorTrackingColumnsAsync()
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        await using var command = new NpgsqlCommand(
            $"""
            ALTER TABLE public.{_tableName}
                ADD COLUMN created_user text,
                ADD COLUMN created_date timestamptz,
                ADD COLUMN last_edited_user text,
                ADD COLUMN last_edited_date timestamptz;
            """, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<PublishedLayerSummary> PublishEditableLayerWithTrackingAsync()
    {
        var publishConnection = new NpgsqlConnectionStringBuilder(_fixture.Postgres.ConnectionString)
        {
            SearchPath = $"{_fixture.CurrentSchema},public"
        }.ConnectionString;
        var previousSchema = SchemaContext.AmbientCurrentSchema;
        var schemaContext = new SchemaContext { CurrentSchema = _fixture.CurrentSchema };
        try
        {
            return await _fixture.GetService<ILayerPublishingService>().PublishLayerAsync(
                publishConnection,
                new LayerPublishRequest
                {
                    Schema = _schema,
                    Table = _tableName,
                    LayerName = _tableName,
                    GeometryColumn = "geom",
                    GeometryType = "Point",
                    Srid = 4326,
                    PrimaryKey = "id",
                    ServiceName = _serviceName,
                    StorageMode = LayerStorageMode.Managed,
                    Capabilities = ["Query", "Create", "Update", "Delete"],
                    EditorTracking = new LayerEditorTracking
                    {
                        CreatorField = "created_user",
                        CreatedAtField = "created_date",
                        EditorField = "last_edited_user",
                        UpdatedAtField = "last_edited_date"
                    }
                },
                CancellationToken.None);
        }
        finally
        {
            schemaContext.CurrentSchema = previousSchema;
        }
    }

    private async Task<string> AssertEditFieldsMetadataAsync()
    {
        var metadataResponse = await _client.GetAsync($"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}?f=json");
        var metadataPayload = await metadataResponse.Content.ReadAsStringAsync();
        metadataResponse.StatusCode.Should().Be(HttpStatusCode.OK, metadataPayload);
        using var metadata = JsonDocument.Parse(metadataPayload);
        metadata.RootElement.TryGetProperty("editFieldsInfo", out var editFieldsInfo)
            .Should().BeTrue($"layer metadata should expose editFieldsInfo: {metadataPayload}");
        editFieldsInfo.GetProperty("creatorField").GetString().Should().Be("created_user");
        editFieldsInfo.GetProperty("creationDateField").GetString().Should().Be("created_date");
        editFieldsInfo.GetProperty("editorField").GetString().Should().Be("last_edited_user");
        editFieldsInfo.GetProperty("editDateField").GetString().Should().Be("last_edited_date");
        return metadata.RootElement.GetProperty("objectIdField").GetString()!;
    }

    private async Task<long> QueryFirstFeatureIdAsync(string objectIdField)
    {
        var attributes = await QueryFirstFeatureAttributesAsync();
        return attributes.GetProperty(objectIdField).GetInt64();
    }

    private async Task<JsonElement> QueryFirstFeatureAttributesAsync()
    {
        var queryResponse = await _client.GetAsync($"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}/query?where=1%3D1&outFields=*&f=json");
        var payload = await queryResponse.Content.ReadAsStringAsync();
        queryResponse.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var queried = JsonDocument.Parse(payload);
        return queried.RootElement.GetProperty("features")[0].GetProperty("attributes").Clone();
    }

    private async Task ApplySpoofedEditorUpdateAsync(string objectIdField, long targetId)
    {
        var updatesJson = JsonSerializer.Serialize(new[]
        {
            new
            {
                attributes = new Dictionary<string, object?>
                {
                    [objectIdField] = targetId,
                    ["name"] = "Updated Parcel",
                    ["last_edited_user"] = "spoofed-client"
                }
            }
        });
        using var editContent = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("updates", updatesJson)
        ]);
        var editResponse = await _client.PostAsync(
            $"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}/applyEdits",
            editContent);
        var editPayload = await editResponse.Content.ReadAsStringAsync();
        editResponse.StatusCode.Should().Be(HttpStatusCode.OK, editPayload);
        using var editDoc = JsonDocument.Parse(editPayload);
        editDoc.RootElement.GetProperty("updateResults")[0].GetProperty("success").GetBoolean().Should().BeTrue(editPayload);
    }

    private async Task<FormPackageValidationResult> CreateAndValidateManagedFormAsync(string serviceId, int layerId)
    {
        var formDoc = CreateManagedLayerFormPackage(serviceId, layerId);
        using var draftContent = new StringContent(
            JsonSerializer.Serialize(formDoc, FormPackageJsonContext.Default.FormPackageDocument),
            Encoding.UTF8, "application/json");
        using var draftResponse = await _client.PostAsync("/api/v1/admin/forms", draftContent);
        var draftPayload = await draftResponse.Content.ReadAsStringAsync();
        draftResponse.StatusCode.Should().Be(HttpStatusCode.Created, draftPayload);
        var draft = JsonSerializer.Deserialize(draftPayload, FormPackageJsonContext.Default.FormPackageVersion)!;

        using var validateResponse = await _client.PostAsync($"/api/v1/admin/forms/{draft.FormId}/versions/1/validate", content: null);
        var validatePayload = await validateResponse.Content.ReadAsStringAsync();
        validateResponse.StatusCode.Should().Be(HttpStatusCode.OK, validatePayload);
        return JsonSerializer.Deserialize(validatePayload, FormPackageJsonContext.Default.FormPackageValidationResult)!;
    }

    private static FormPackageDocument CreateManagedLayerFormPackage(string serviceId, int layerId) => new()
    {
        Title = "Managed layer attachments form",
        Target = new FormTargetDefinition { ServiceId = serviceId, LayerId = layerId },
        Sections = [new FormSectionDefinition { SectionId = "main", Label = "Main", FieldIds = ["name"] }],
        Fields = [new FormFieldDefinition { FieldId = "name", Label = "Name", Type = "text", TargetField = "name", Required = true, SectionId = "main" }],
        SubmitPolicy = new FormSubmitPolicy { AllowedOperations = [FormSubmissionOperations.Create], RequiresGeometry = true, AllowAttachments = false }
    };
}
