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
    // A nonempty env:processSR is rejected because the execution engine cannot apply it, and any other unrecognized env control is a 400.
    internal readonly record struct EnvControls(int? OutSr, int? ProcessSr, string? Workspace, bool? OverwriteOutput);

    internal static IResult? TryParseEnvControls(
        HttpContext context,
        ILogger logger,
        IReadOnlyDictionary<string, string> allParams,
        out EnvControls controls)
    {
        controls = default;
        int? outSr = null;
        int? processSr = null;
        string? workspace = null;
        bool? overwriteOutput = null;
        List<string>? unsupported = null;

        foreach (var (key, value) in allParams)
        {
            if (!key.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(key, "env:outSR", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParseSpatialReferenceValue(value, out outSr))
                {
                    return SetSpanErrorAndReturn(
                        StandardErrorHelpers.CreateBadRequest(context,
                            $"env:outSR value '{value}' is not a valid WKID or spatial-reference object."),
                        "Invalid env:outSR");
                }
            }
            else if (string.Equals(key, "env:processSR", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParseSpatialReferenceValue(value, out processSr))
                {
                    return SetSpanErrorAndReturn(
                        StandardErrorHelpers.CreateBadRequest(context,
                            $"env:processSR value '{value}' is not a valid WKID or spatial-reference object."),
                        "Invalid env:processSR");
                }
            }
            else if (string.Equals(key, "env:workspace", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    return SetSpanErrorAndReturn(
                        StandardErrorHelpers.CreateBadRequest(context,
                            "env:workspace value must not be empty."),
                        "Invalid env:workspace");
                }

                workspace = value.Trim();
            }
            else if (string.Equals(key, "env:overwriteOutput", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParseBooleanValue(value, out var parsedOverwrite))
                {
                    return SetSpanErrorAndReturn(
                        StandardErrorHelpers.CreateBadRequest(context,
                            $"env:overwriteOutput value '{value}' is not a valid boolean."),
                        "Invalid env:overwriteOutput");
                }

                overwriteOutput = parsedOverwrite;
            }
            else
            {
                unsupported ??= [];
                unsupported.Add(key);
            }
        }

        if (unsupported != null)
        {
            var names = string.Join(", ", unsupported);
            GPServerLog.UnsupportedEnvControlsRejected(logger, names);
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateBadRequest(context,
                    $"GP environment controls are not yet supported: {names}. " +
                    "Remove these parameters or wait for engine support."),
                $"Unsupported GP env controls: {names}");
        }

        var contextError = TryApplyContextControls(context, logger, allParams, ref outSr, ref processSr);
        if (contextError != null)
        {
            return contextError;
        }

        if (processSr is not null)
        {
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateBadRequest(context,
                    "Processing spatial-reference overrides (env:processSR / context.processSR) are not supported. " +
                    "The execution engine cannot apply the requested processing CRS."),
                "Unsupported GP processing spatial reference");
        }

        controls = new EnvControls(outSr, processSr, workspace, overwriteOutput);
        return null;
    }

    private static IResult? TryApplyContextControls(
        HttpContext context,
        ILogger logger,
        IReadOnlyDictionary<string, string> allParams,
        ref int? outSr,
        ref int? processSr)
    {
        if (!allParams.TryGetValue("context", out var rawContext) || string.IsNullOrWhiteSpace(rawContext))
        {
            return null;
        }

        System.Text.Json.JsonDocument document;
        try
        {
            document = System.Text.Json.JsonDocument.Parse(rawContext);
        }
        catch (System.Text.Json.JsonException)
        {
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateBadRequest(context, "context must be a JSON object."),
                "Invalid GP context");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return SetSpanErrorAndReturn(
                    StandardErrorHelpers.CreateBadRequest(context, "context must be a JSON object."),
                    "Invalid GP context");
            }

            int? contextOutSr = null;
            int? contextProcessSr = null;
            List<string>? unsupported = null;
            foreach (var property in root.EnumerateObject())
            {
                if (string.Equals(property.Name, "outSR", StringComparison.OrdinalIgnoreCase))
                {
                    if (!TryParseContextSpatialReference(property.Value, out contextOutSr))
                    {
                        return SetSpanErrorAndReturn(
                            StandardErrorHelpers.CreateBadRequest(context,
                                $"context.outSR value '{property.Value.GetRawText()}' is not a valid WKID or spatial-reference object."),
                            "Invalid context.outSR");
                    }
                }
                else if (string.Equals(property.Name, "processSR", StringComparison.OrdinalIgnoreCase))
                {
                    if (!TryParseContextSpatialReference(property.Value, out contextProcessSr))
                    {
                        return SetSpanErrorAndReturn(
                            StandardErrorHelpers.CreateBadRequest(context,
                                $"context.processSR value '{property.Value.GetRawText()}' is not a valid WKID or spatial-reference object."),
                            "Invalid context.processSR");
                    }
                }
                else if (string.Equals(property.Name, "extent", StringComparison.OrdinalIgnoreCase)
                    && IsEmptyContextValue(property.Value))
                {
                    continue;
                }
                else
                {
                    unsupported ??= [];
                    unsupported.Add($"context.{property.Name}");
                }
            }

            if (unsupported != null)
            {
                var names = string.Join(", ", unsupported);
                GPServerLog.UnsupportedEnvControlsRejected(logger, names);
                return SetSpanErrorAndReturn(
                    StandardErrorHelpers.CreateBadRequest(context,
                        $"GP context properties are not yet supported: {names}. " +
                        "Remove these properties or wait for engine support."),
                    $"Unsupported GP context properties: {names}");
            }

            var conflict = DescribeContextConflict("outSR", outSr, contextOutSr)
                ?? DescribeContextConflict("processSR", processSr, contextProcessSr);
            if (conflict != null)
            {
                return SetSpanErrorAndReturn(
                    StandardErrorHelpers.CreateBadRequest(context, conflict),
                    "Conflicting GP env and context controls");
            }

            outSr ??= contextOutSr;
            processSr ??= contextProcessSr;
            return null;
        }
    }

    private static bool TryParseContextSpatialReference(System.Text.Json.JsonElement value, out int? srid)
    {
        srid = null;
        return value.ValueKind switch
        {
            System.Text.Json.JsonValueKind.Null => true,
            System.Text.Json.JsonValueKind.Number or System.Text.Json.JsonValueKind.Object =>
                TryParseSpatialReferenceValue(value.GetRawText(), out srid),
            System.Text.Json.JsonValueKind.String => TryParseSpatialReferenceValue(value.GetString(), out srid),
            _ => false
        };
    }

    private static bool IsEmptyContextValue(System.Text.Json.JsonElement value)
        => value.ValueKind == System.Text.Json.JsonValueKind.Null
            || (value.ValueKind == System.Text.Json.JsonValueKind.Object && !value.EnumerateObject().Any());

    private static string? DescribeContextConflict(string name, int? envValue, int? contextValue)
        => envValue is { } fromEnv && contextValue is { } fromContext && fromEnv != fromContext
            ? $"env:{name}={fromEnv} conflicts with context.{name}={fromContext}; send one spatial reference."
            : null;

    private static bool TryParseBooleanValue(string? value, out bool result)
    {
        result = false;
        if (bool.TryParse(value, out var parsedBool))
        {
            result = parsedBool;
            return true;
        }

        if (int.TryParse(value, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var parsedInt))
        {
            result = parsedInt != 0;
            return true;
        }

        return false;
    }

    internal static bool TryParseSpatialReferenceValue(string? value, out int? srid)
    {
        srid = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        var trimmed = value.Trim();
        if (int.TryParse(trimmed, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var bare))
        {
            if (bare <= 0)
            {
                return false;
            }

            srid = bare;
            return true;
        }

        if (trimmed[0] == '{')
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(trimmed);
                var root = doc.RootElement;
                if (root.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    // TryGetInt32: a non-integer number (e.g. {"wkid":3857.5}) is an
                    // invalid spatial reference (400), not a FormatException-driven 500.
                    if (root.TryGetProperty("wkid", out var wkid) &&
                        wkid.ValueKind == System.Text.Json.JsonValueKind.Number &&
                        wkid.TryGetInt32(out var wkidValue))
                    {
                        if (wkidValue <= 0)
                        {
                            return false;
                        }

                        srid = wkidValue;
                        return true;
                    }

                    if (root.TryGetProperty("latestWkid", out var latest) &&
                        latest.ValueKind == System.Text.Json.JsonValueKind.Number &&
                        latest.TryGetInt32(out var latestValue))
                    {
                        if (latestValue <= 0)
                        {
                            return false;
                        }

                        srid = latestValue;
                        return true;
                    }
                }
            }
            catch (System.Text.Json.JsonException)
            {
                return false;
            }
        }

        return false;
    }

    private static IResult? ValidateFormPostContentType(HttpContext context)
    {
        if (!HttpMethods.IsPost(context.Request.Method) ||
            context.Request.ContentLength is null or 0 ||
            context.Request.HasFormContentType)
        {
            return null;
        }

        var mediaType = string.IsNullOrWhiteSpace(context.Request.ContentType)
            ? "(missing)"
            : context.Request.ContentType.Split(';', 2)[0].Trim();

        return ValidationErrorHelpers.CreateUnsupportedMediaType(context, mediaType, FormContentTypes);
    }

    private static async Task<IResult?> ValidateMetadataJsonFormatAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var contentTypeError = ValidateFormPostContentType(context);
        if (contentTypeError is not null)
        {
            return contentTypeError;
        }

        if (HttpMethods.IsPost(context.Request.Method) &&
            context.Request.ContentLength is > 0)
        {
            var parameters = await GPServerParameterTranslation.ReadRequestParametersAsync(context, cancellationToken);
            return ValidateJsonFormat(context, parameters);
        }

        return ValidateJsonFormat(context);
    }
}
