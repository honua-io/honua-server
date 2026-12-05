// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.CogParser;
using Honua.Infrastructure.Rendering;
using Microsoft.AspNetCore.WebUtilities;

namespace Honua.Server.Features.Protocols.Cog;

// Answers an unsupported COG with its reason. The GDAL promotion runs only on a native worker, and
// a default install registers the managed serving image alone, so the promotion is offered only
// when a native geoprocessing workload is registered.
internal sealed class CogUnsupportedProblemWriter(IExecutionJobDefinitionRegistry? workloads = null)
{
    private const string PromotionGuidance =
        "Promote this raster to an asynchronous GDAL geoprocessing job to warp, transcode, or tile it into WebMercatorQuad.";

    public async Task<IResult> CreateAsync(HttpContext context, CogSupportEvaluation evaluation, int statusCode)
    {
        var promotionProcessId = evaluation.PromotionProcessId is { } processId
            && await HasNativeWorkerAsync(context.RequestAborted).ConfigureAwait(false)
                ? processId
                : null;
        var payload = new CogUnsupportedCapabilityProblem
        {
            Type = "https://honua.io/problems/cog-unsupported-capability",
            Title = ReasonPhrases.GetReasonPhrase(statusCode),
            Status = statusCode,
            Detail = evaluation.Reason,
            Instance = context.Request.Path.Value,
            Code = evaluation.Code,
            Disposition = evaluation.Disposition.ToString(),
            Promotion = promotionProcessId is null
                ? null
                : new CogPromotionHint
                {
                    ProcessId = promotionProcessId,
                    SubmitUrl = RasterPromotionSpec.BuildExecutionUrl(promotionProcessId),
                    Guidance = PromotionGuidance
                }
        };

        return Results.Json(
            payload,
            CogTileProblemJsonContext.Default.CogUnsupportedCapabilityProblem,
            contentType: RasterAdmissionHttpResults.ProblemMediaType,
            statusCode: statusCode);
    }

    private async Task<bool> HasNativeWorkerAsync(CancellationToken cancellationToken)
    {
        if (workloads is null)
        {
            return false;
        }

        var definitions = await workloads.ListAsync(cancellationToken).ConfigureAwait(false);
        return definitions.Any(definition =>
            definition.Kind == ExecutionJobKind.Geoprocessing
            && string.Equals(RuntimeProfiles.Normalize(definition.RuntimeProfile), RuntimeProfiles.Native, StringComparison.Ordinal));
    }
}

internal sealed class CogUnsupportedCapabilityProblem
{
    public required string Type { get; init; }

    public required string Title { get; init; }

    public required int Status { get; init; }

    public required string Detail { get; init; }

    public string? Instance { get; init; }

    public required string Code { get; init; }

    public required string Disposition { get; init; }

    public CogPromotionHint? Promotion { get; init; }
}

internal sealed class CogPromotionHint
{
    public required string ProcessId { get; init; }

    public required string SubmitUrl { get; init; }

    public required string Guidance { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CogUnsupportedCapabilityProblem))]
[JsonSerializable(typeof(CogPromotionHint))]
internal sealed partial class CogTileProblemJsonContext : JsonSerializerContext
{
}
