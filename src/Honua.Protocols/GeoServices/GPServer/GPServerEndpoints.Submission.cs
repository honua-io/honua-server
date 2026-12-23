// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Geoprocessing;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Validation;
using Honua.Protocols.GeoServices.GPServer.Models;
using Honua.Protocols.GeoServices.NAServer;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.GeoServices.GPServer;

internal static partial class GPServerEndpoints
{
    internal static int ResolveWorkingSrid(
        IReadOnlyDictionary<string, string> rawParameters,
        int? derivedSrid)
    {
        var keyIndex = 0;
        while (keyIndex < SpatialReferenceParameterKeys.Length)
        {
            if (rawParameters.TryGetValue(SpatialReferenceParameterKeys[keyIndex], out var value) &&
                int.TryParse(
                    value,
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var parsed) &&
                parsed > 0)
            {
                return parsed;
            }

            keyIndex++;
        }

        return derivedSrid ?? 0;
    }

    private static bool IsRoutingJob(ExecutionJobRecord job)
        => Honua.Geoprocessing.Execution.GeoprocessingDispatchHelper.ResolveProcessId(job.Spec.Parameters) is { } processId
            && RoutingProcessDefinitions.Handles(processId);

    private static int ResolveResultSrid(ExecutionJobRecord job, ArtifactKind kind)
    {
        var parameters = job.Spec.Parameters;
        var raw = (kind == ArtifactKind.FeatureLayer
            ? parameters.GetValueOrDefault(GeoprocessingProtocolMetadataKeys.GPServerOutSr) : null)
            ?? parameters.GetValueOrDefault(GeoprocessingProtocolMetadataKeys.GPServerWorkingSr);
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var srid) ? srid : 0;
    }

    // When env:outSR was requested for a geometry the async result cannot reproject, the job returns 400 instead of serving the unprojected geometry.
    private static IResult? TryApplyAsyncOutSr(
        HttpContext context,
        ExecutionJobRecord job,
        ArtifactRef artifact,
        ref string value)
    {
        var outSrRaw = job.Spec.Parameters.GetValueOrDefault(GeoprocessingProtocolMetadataKeys.GPServerOutSr);
        if (string.IsNullOrWhiteSpace(outSrRaw) ||
            !int.TryParse(outSrRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var outSr))
        {
            return null;
        }

        if (artifact.Kind != ArtifactKind.FeatureLayer)
        {
            return null;
        }

        var workingSrid = 0;
        var workingRaw = job.Spec.Parameters.GetValueOrDefault(GeoprocessingProtocolMetadataKeys.GPServerWorkingSr);
        if (!string.IsNullOrWhiteSpace(workingRaw))
        {
            int.TryParse(workingRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out workingSrid);
        }

        var outcome = ResolveAsyncOutSrOutcome(context, job, (value, workingSrid, outSr));
        if (outcome.Reprojected)
        {
            value = outcome.Value ?? value;
            return null;
        }

        return SetSpanErrorAndReturn(
            StandardErrorHelpers.CreateBadRequest(context,
                outcome.CapabilityMessage ??
                $"env:outSR={outSr} could not be applied to output '{artifact.Label}'."),
            "Async env:outSR could not be applied");
    }

    private static Dictionary<string, string> BuildProtocolMetadata(
        string serviceId,
        string taskName,
        ProcessDefinition definition,
        IReadOnlyDictionary<string, string> rawParameters,
        EnvControls envControls,
        int workingSrid,
        string? featureSchema)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["submittedVia"] = "GPServer",
            [GeoprocessingProtocolMetadataKeys.GPServerServiceId] = serviceId,
            [GeoprocessingProtocolMetadataKeys.GPServerTaskName] = taskName
        };

        if (featureSchema is not null)
        {
            metadata[GeoprocessingProtocolMetadataKeys.GPServerFeatureSchema] = featureSchema;
        }

        // Persist the working (input-derived) SRID so the asynchronous
        // results/{param} handler can apply the same env:outSR reprojection the
        // synchronous execute path applies inline. Only meaningful when derivable.
        if (workingSrid > 0)
        {
            metadata[GeoprocessingProtocolMetadataKeys.GPServerWorkingSr] =
                workingSrid.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        for (var index = 0; index < definition.OutputArtifactKinds.Count; index++)
        {
            var outputName = RoutingProcessDefinitions.Handles(definition.ProcessId) ? RoutingAsyncWebTools.Outputs(definition.ProcessId)[index]
                : BuildOutputParameterName(definition.OutputArtifactKinds[index], index, definition.OutputArtifactKinds);
            metadata[$"{GeoprocessingProtocolMetadataKeys.OutputNamePrefix}{index}"] = outputName;
            metadata[$"{GeoprocessingProtocolMetadataKeys.GPServerOutputNamePrefix}{index}"] = outputName;
        }

        if (rawParameters.TryGetValue("context", out var contextValue) &&
            !string.IsNullOrWhiteSpace(contextValue))
        {
            metadata[GeoprocessingProtocolMetadataKeys.GPServerContext] = contextValue;
        }

        if (envControls.OutSr is { } outSr)
        {
            metadata[GeoprocessingProtocolMetadataKeys.GPServerOutSr] =
                (RoutingProcessDefinitions.Handles(definition.ProcessId)
                    ? SpatialReferenceExtensions.NormalizeWebMercatorSrid(outSr) : outSr).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (envControls.ProcessSr is { } processSr)
        {
            metadata[GeoprocessingProtocolMetadataKeys.GPServerProcessSr] =
                processSr.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (envControls.Workspace is { } workspace)
        {
            metadata[GeoprocessingProtocolMetadataKeys.GPServerWorkspace] = workspace;
        }

        if (envControls.OverwriteOutput is { } overwriteOutput)
        {
            metadata[GeoprocessingProtocolMetadataKeys.GPServerOverwriteOutput] =
                overwriteOutput ? "true" : "false";
        }

        return metadata;
    }

    private static bool IsProtocolControlParameter(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return true;
        }

        return string.Equals(key, "f", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "token", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "context", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "returnZ", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "returnM", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "returnFeatureCollection", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "returnColumnName", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "returnTrueCurves", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, IdempotencyKeyParameterName, StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("env:", StringComparison.OrdinalIgnoreCase);
    }

    // The GP idempotency key is a form parameter, not the Idempotency-Key header, and an absent key still creates a fresh job id.
    private const string IdempotencyKeyParameterName = "idempotencyKey";

    private static string? ResolveIdempotencyKey(IReadOnlyDictionary<string, string> parameters)
        => parameters.TryGetValue(IdempotencyKeyParameterName, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;

    private static IResult? ValidateJsonFormat(
        HttpContext context,
        IReadOnlyDictionary<string, string>? parameters = null)
    {
        string? format = null;
        if (parameters?.TryGetValue("f", out var parameterFormat) == true)
        {
            format = parameterFormat;
        }
        else if (context.Request.Query.TryGetValue("f", out var queryFormat))
        {
            format = queryFormat.ToString();
        }

        if (string.IsNullOrWhiteSpace(format) ||
            format.Equals("json", StringComparison.OrdinalIgnoreCase) ||
            format.Equals("pjson", StringComparison.OrdinalIgnoreCase) ||
            format.Equals("application/json", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return SetSpanErrorAndReturn(
            StandardErrorHelpers.CreateBadRequest(
                context,
                "Unsupported output format",
                [$"Format '{format}' is not supported. Use f=json."]),
            "Unsupported GPServer output format");
    }
}
