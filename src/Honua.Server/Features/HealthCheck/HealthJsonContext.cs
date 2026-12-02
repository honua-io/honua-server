// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Infrastructure.Licensing;

namespace Honua.Server.Features.HealthCheck;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    WriteIndented = true)]
[JsonSerializable(typeof(HealthPerformanceMetricsResponse))]
[JsonSerializable(typeof(HealthPerformanceMetrics))]
[JsonSerializable(typeof(HealthMemoryMetrics))]
[JsonSerializable(typeof(HealthGcMetrics))]
[JsonSerializable(typeof(HealthPerformanceErrorResponse))]
[JsonSerializable(typeof(HealthCacheRefreshMetrics))]
[JsonSerializable(typeof(LicenseHealthSummary))]
[JsonSerializable(typeof(DatabasePerformanceMetricsSnapshot))]
[JsonSerializable(typeof(DatabaseOperationMetricsSnapshot))]
[JsonSerializable(typeof(Dictionary<string, DatabaseOperationMetricsSnapshot>))]
[JsonSerializable(typeof(DeepHealthDiagnosticsResponse))]
[JsonSerializable(typeof(DeepHealthCheckEntryResponse))]
[JsonSerializable(typeof(Dictionary<string, DeepHealthCheckEntryResponse>))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
internal sealed partial class HealthJsonContext : JsonSerializerContext
{
}
