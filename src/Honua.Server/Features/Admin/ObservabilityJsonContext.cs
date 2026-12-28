// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Server.Features.Admin.Models;
using Honua.Infrastructure.Monitoring;

namespace Honua.Server.Features.Admin;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(ObservabilityAlertEventResponse))]
[JsonSerializable(typeof(ObservabilityAlertEventPageResponse))]
[JsonSerializable(typeof(ObservabilityAlertAcknowledgeRequest))]
[JsonSerializable(typeof(ObservabilityAlertSuppressRequest))]
[JsonSerializable(typeof(ObservabilityAlertResolveRequest))]
[JsonSerializable(typeof(ObservabilityAuditRecordResponse))]
[JsonSerializable(typeof(ObservabilityAuditPageResponse))]
[JsonSerializable(typeof(ObservabilityAuditIntegrityResponse))]
[JsonSerializable(typeof(ObservabilityAuditGapAttestationRequest))]
[JsonSerializable(typeof(ObservabilityAuditGapAttestationResponse))]
[JsonSerializable(typeof(OperateEventResponse))]
[JsonSerializable(typeof(OperateEventPageResponse))]
[JsonSerializable(typeof(OperateProviderLinkResponse))]
[JsonSerializable(typeof(OperateLogEntryResponse))]
[JsonSerializable(typeof(OperateLogPageResponse))]
[JsonSerializable(typeof(OpsRecentErrorItemResponse))]
[JsonSerializable(typeof(OpsSlowQueryItemResponse))]
[JsonSerializable(typeof(OpsRecentErrorsResponse))]
[JsonSerializable(typeof(IReadOnlyList<OperateEventResponse>))]
[JsonSerializable(typeof(IReadOnlyList<OperateProviderLinkResponse>))]
[JsonSerializable(typeof(IReadOnlyList<OperateLogEntryResponse>))]
[JsonSerializable(typeof(IReadOnlyList<OpsRecentErrorItemResponse>))]
[JsonSerializable(typeof(IReadOnlyList<OpsSlowQueryItemResponse>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, string>))]
[JsonSerializable(typeof(IReadOnlyList<ObservabilityAlertEventResponse>))]
[JsonSerializable(typeof(IReadOnlyList<ObservabilityAuditRecordResponse>))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(EvidencePosture))]
[JsonSerializable(typeof(EvidenceSourceEnvelope))]
[JsonSerializable(typeof(EvidenceSourceCoverage))]
internal sealed partial class ObservabilityJsonContext : JsonSerializerContext
{
}
