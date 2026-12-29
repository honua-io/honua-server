// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;

namespace Honua.Core.Features.Migration.Services;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    WriteIndented = false)]
[JsonSerializable(typeof(MigrationSourceInventoryArtifact))]
[JsonSerializable(typeof(MigrationManifestArtifact))]
[JsonSerializable(typeof(GeoServicesMigrationParityArtifact))]
[JsonSerializable(typeof(MigrationApplyExecutionArtifact))]
[JsonSerializable(typeof(MigrationApplyExecutionStepResult))]
[JsonSerializable(typeof(MigrationApplyExecutionStepResult[]))]
[JsonSerializable(typeof(MigrationApplyExecutionSummary))]
[JsonSerializable(typeof(MigrationSourceIdentity))]
[JsonSerializable(typeof(MigrationCompatibilityAssessment))]
[JsonSerializable(typeof(MigrationManifestReviewItem))]
[JsonSerializable(typeof(MigrationManifestReviewItem[]))]
public sealed partial class MigrationEvidencePackJsonContext : JsonSerializerContext
{
}
