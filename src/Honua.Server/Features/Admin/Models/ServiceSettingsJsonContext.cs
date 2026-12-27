// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Infrastructure.Models;

namespace Honua.Server.Features.Admin.Models;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(ApiResponse<ServiceSettingsResponse>))]
[JsonSerializable(typeof(ApiResponse<ServiceListPage>))]
[JsonSerializable(typeof(ServiceListPage))]
[JsonSerializable(typeof(ApiResponse<LayerMetadataResponse>))]
[JsonSerializable(typeof(ApiResponse<object>))]
[JsonSerializable(typeof(ServiceSettingsResponse))]
[JsonSerializable(typeof(MapServerSettingsResponse))]
[JsonSerializable(typeof(AccessPolicyResponse))]
[JsonSerializable(typeof(TimeInfoResponse))]
[JsonSerializable(typeof(UpdateProtocolsRequest))]
[JsonSerializable(typeof(UpdateMapServerSettingsRequest))]
[JsonSerializable(typeof(UpdateAccessPolicyRequest))]
[JsonSerializable(typeof(UpdateTimeInfoRequest))]
[JsonSerializable(typeof(LayerMetadataResponse))]
[JsonSerializable(typeof(LayerMetadataEditingPolicyResponse))]
[JsonSerializable(typeof(LayerMetadataDisplayResponse))]
[JsonSerializable(typeof(LayerDisplayUpdateRequest))]
[JsonSerializable(typeof(UpdateLayerMetadataRequest))]
[JsonSerializable(typeof(ServiceSummary))]
[JsonSerializable(typeof(ApiResponse<ServiceSettingsCapsResponse>))]
[JsonSerializable(typeof(ServiceSettingsCapsResponse))]
[JsonSerializable(typeof(UpdateServiceSettingsCapsRequest))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class ServiceSettingsJsonContext : JsonSerializerContext
{
}
