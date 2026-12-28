// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin;

namespace Honua.Server.Features.Admin.Models;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(MetadataV2SqlQueryBinding))]
[JsonSerializable(typeof(SqlQueryParameterDefinition))]
[JsonSerializable(typeof(SqlQueryParameterType))]
[JsonSerializable(typeof(ApiResponse<IReadOnlyList<PublishedLayerSummary>>))]
[JsonSerializable(typeof(ApiResponse<PublishedLayerPage>))]
[JsonSerializable(typeof(PublishedLayerPage))]
[JsonSerializable(typeof(ApiResponse<PublishedLayerSummary>))]
[JsonSerializable(typeof(ApiResponse<LayerPublishAcceptedResponse>))]
[JsonSerializable(typeof(ApiResponse<LayerPublishJobStatusResponse>))]
[JsonSerializable(typeof(LayerPublishAcceptedResponse))]
[JsonSerializable(typeof(LayerPublishJobStatusResponse))]
[JsonSerializable(typeof(LayerPublishJobPayload))]
[JsonSerializable(typeof(LayerFeatureCleanupJobPayload))]
[JsonSerializable(typeof(ApiResponse<TablePublishValidationResult>))]
[JsonSerializable(typeof(ApiResponse<LayerExtentRefreshResult>))]
[JsonSerializable(typeof(ApiResponse<MaterializedFeatureRefreshResult>))]
[JsonSerializable(typeof(MaterializedFeatureRefreshResult))]
[JsonSerializable(typeof(ApiResponse<object>))]
[JsonSerializable(typeof(ApiResponse<LayerDeletionResult>))]
[JsonSerializable(typeof(LayerDeletionResult))]
[JsonSerializable(typeof(ApiResponse<LayerDeletionConflict>))]
[JsonSerializable(typeof(ApiResponse<ImportedTableDeletionResult>))]
[JsonSerializable(typeof(ImportedTableDeletionResult))]
[JsonSerializable(typeof(PublishLayerRequest))]
[JsonSerializable(typeof(ValidateTablePublishRequest))]
[JsonSerializable(typeof(LayerEnabledRequest))]
[JsonSerializable(typeof(PublishedLayerSummary))]
[JsonSerializable(typeof(PublishedLayerExtent))]
[JsonSerializable(typeof(LayerExtentRefreshResult))]
[JsonSerializable(typeof(LayerExtentRefreshLayerResult))]
[JsonSerializable(typeof(LayerExtentRefreshLayerResult[]))]
[JsonSerializable(typeof(TablePublishValidationResult))]
[JsonSerializable(typeof(TablePublishValidationCheck))]
[JsonSerializable(typeof(TablePublishValidationCheck[]))]
[JsonSerializable(typeof(TablePublishValidationField))]
[JsonSerializable(typeof(TablePublishValidationField[]))]
internal sealed partial class LayerPublishingJsonContext : JsonSerializerContext
{
}
