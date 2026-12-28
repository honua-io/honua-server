// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Honua.Core.Features.AnalysisContent.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.NlQuery.Domain;

namespace Honua.Core.Features.AnalysisContent;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    AllowOutOfOrderMetadataProperties = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(AnalysisContentItem))]
[JsonSerializable(typeof(AnalysisContentItem[]))]
[JsonSerializable(typeof(AnalysisContentItemPage))]
[JsonSerializable(typeof(AnalysisContentVersion))]
[JsonSerializable(typeof(AnalysisContentVersion[]))]
[JsonSerializable(typeof(SavedQueryContent))]
[JsonSerializable(typeof(AnalysisPackageContent))]
[JsonSerializable(typeof(ArtifactBindingRef))]
[JsonSerializable(typeof(ArtifactBindingRef[]))]
[JsonSerializable(typeof(ResultArtifactRecord))]
[JsonSerializable(typeof(ResultArtifactRecord[]))]
[JsonSerializable(typeof(AnalysisContentEstimate))]
[JsonSerializable(typeof(AnalysisContentLayerEstimate))]
[JsonSerializable(typeof(AnalysisContentLayerEstimate[]))]
[JsonSerializable(typeof(SavedQueryPreviewResult))]
[JsonSerializable(typeof(SavedQueryPreviewFeature))]
[JsonSerializable(typeof(SavedQueryPreviewFeature[]))]
[JsonSerializable(typeof(AnalysisJobFailure))]
[JsonSerializable(typeof(AnalysisJobLogs))]
[JsonSerializable(typeof(AnalysisJobLogEntry))]
[JsonSerializable(typeof(AnalysisJobLogEntry[]))]
[JsonSerializable(typeof(ExecutionLogEntry))]
[JsonSerializable(typeof(FilterPlan))]
[JsonSerializable(typeof(FilterPlanClause))]
[JsonSerializable(typeof(FilterPlanClause[]))]
[JsonSerializable(typeof(ComparisonClause))]
[JsonSerializable(typeof(SpatialClause))]
[JsonSerializable(typeof(TemporalClause))]
[JsonSerializable(typeof(NestedClause))]
[JsonSerializable(typeof(AnalysisIntent))]
[JsonSerializable(typeof(IntentConstraints))]
[JsonSerializable(typeof(AnalysisPlan))]
[JsonSerializable(typeof(AnalysisPlanStep))]
[JsonSerializable(typeof(AnalysisPlanStep[]))]
[JsonSerializable(typeof(RasterSourceDescriptor))]
[JsonSerializable(typeof(PostgisRasterSourceDescriptor))]
[JsonSerializable(typeof(ObjectStoreCogRasterSourceDescriptor))]
[JsonSerializable(typeof(ObjectStoreZarrRasterSourceDescriptor))]
[JsonSerializable(typeof(StagedArtifactRasterSourceDescriptor))]
[JsonSerializable(typeof(InlineRasterSourceDescriptor))]
[JsonSerializable(typeof(Dictionary<string, RasterSourceDescriptor>))]
[JsonSerializable(typeof(AnalysisResultPackage))]
[JsonSerializable(typeof(ArtifactRef))]
[JsonSerializable(typeof(ArtifactRef[]))]
[JsonSerializable(typeof(WorkspaceRef))]
[JsonSerializable(typeof(WorkspaceRef[]))]
[JsonSerializable(typeof(ProvenanceRecord))]
[JsonSerializable(typeof(ProvenanceSource))]
[JsonSerializable(typeof(ProvenanceSource[]))]
[JsonSerializable(typeof(ResultSummary))]
[JsonSerializable(typeof(GeoprocessingError))]
[JsonSerializable(typeof(GeoprocessingError[]))]
[JsonSerializable(typeof(GeoprocessingValidationFailure))]
[JsonSerializable(typeof(GeoprocessingValidationFailure[]))]
[JsonSerializable(typeof(ImmutableDictionary<string, object?>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(DateOnly))]
[JsonSerializable(typeof(TimeOnly))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(TimeSpan))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(byte[]))]
public sealed partial class AnalysisContentJsonContext : JsonSerializerContext
{
}
