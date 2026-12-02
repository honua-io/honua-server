// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Geoprocessing.Raster;

namespace Honua.Worker.Gdal.Execution;

internal static class GdalJobInputReader
{
    public static bool TryGetRasterInput(
        IReadOnlyDictionary<string, string> parameters,
        string name,
        GdalWorkerOptions options,
        out GdalRasterInput input,
        out string error)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        input = default;
        error = "";
        var hasTyped = parameters.TryGetValue(
            GdalWorkerParameterKeys.StepRasterSourcePrefix + name,
            out var descriptorJson);
        var hasLegacy = parameters.ContainsKey(GdalWorkerParameterKeys.StepInputPrefix + name);
        if (hasTyped && hasLegacy)
        {
            error = $"input '{name}' has both typed and legacy source representations";
            return false;
        }

        if (!hasTyped)
        {
            if (!TryGetBase64Input(parameters, name, options.MaxArtifactBytes, out var bytes, out error))
            {
                return false;
            }

            input = GdalRasterInput.Inline(bytes);
            return true;
        }

        RasterSourceDescriptor descriptor;
        try
        {
            descriptor = RasterSourceJson.Deserialize(descriptorJson!);
        }
        catch (JsonException)
        {
            error = $"typed raster input '{name}' is not a valid descriptor";
            return false;
        }

        var validation = RasterSourceDescriptorValidator.Validate(
            descriptor,
            new RasterSourceValidationOptions
            {
                MaxInlineBytes = (int)Math.Min(options.MaxArtifactBytes, int.MaxValue),
            });
        if (!validation.IsValid)
        {
            var failure = validation.Errors[0];
            error = $"typed raster input '{name}' is invalid ({failure.Code}): {failure.Message}";
            return false;
        }

        // Source selections are part of the durable contract, but the native worker does
        // not yet project them onto every GDAL executor. Reject them instead of silently
        // opening the full source and producing a result for the wrong pixels or bands.
        if (descriptor.Selection is not null)
        {
            error = $"typed raster input '{name}' uses a source selection that is not supported by the GDAL worker";
            return false;
        }

        switch (descriptor)
        {
            case InlineRasterSourceDescriptor inline:
                input = GdalRasterInput.Inline(inline.Payload);
                return true;

            case ObjectStoreCogRasterSourceDescriptor cog
                when !string.IsNullOrWhiteSpace(cog.Content.ETag)
                    && cog.DeclaredDimensions is not null:
                try
                {
                    input = GdalRasterInput.Referenced(
                        GdalVsiPath.Build(cog.Provider, cog.StoreReference, cog.ObjectKey, options.LocalCoverageRoot),
                        cog.Content.ETag,
                        cog.DeclaredDimensions,
                        cog.DeclaredPixelScale);
                    return true;
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
                {
                    error = $"typed raster input '{name}' specifies an invalid or unsupported storage location";
                    return false;
                }

            case ObjectStoreCogRasterSourceDescriptor:
                error = string.IsNullOrWhiteSpace(descriptor.Content.ETag)
                    ? $"typed raster input '{name}' requires an ETag for a conditional worker read"
                    : $"typed raster input '{name}' requires bounded catalog dimensions before native execution";
                return false;

            case StagedArtifactRasterSourceDescriptor staged
                when parameters.TryGetValue(
                    GdalWorkerParameterKeys.HydratedStagedSourcePrefix + name,
                    out var hydratedPath)
                    && !string.IsNullOrWhiteSpace(hydratedPath)
                    && staged.DeclaredDimensions is not null:
                input = GdalRasterInput.Referenced(
                    hydratedPath,
                    staged.Version,
                    staged.DeclaredDimensions,
                    staged.DeclaredPixelScale);
                return true;

            case StagedArtifactRasterSourceDescriptor:
                error = $"typed raster input '{name}' was not materialized from its staging store";
                return false;

            default:
                error = $"typed raster input '{name}' source type is not supported by the GDAL worker";
                return false;
        }
    }

    public static string? ResolveProcessId(IReadOnlyDictionary<string, string> parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        if (parameters.TryGetValue(GdalWorkerParameterKeys.ProcessDefinitions, out var raw)
            && !string.IsNullOrWhiteSpace(raw))
        {
            var first = raw
                .Split(
                    GdalWorkerParameterKeys.MetadataListSeparator,
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(first))
            {
                return first;
            }
        }

        if (parameters.TryGetValue("protocolProcessId", out var protocolProcessId)
            && !string.IsNullOrWhiteSpace(protocolProcessId))
        {
            return protocolProcessId;
        }

        return null;
    }

    public static bool TryGetInput(
        IReadOnlyDictionary<string, string> parameters,
        string name,
        out string value)
    {
        if (parameters.TryGetValue(GdalWorkerParameterKeys.StepInputPrefix + name, out var raw))
        {
            value = raw ?? "";
            return true;
        }

        value = "";
        return false;
    }

    public static bool TryGetBase64Input(
        IReadOnlyDictionary<string, string> parameters,
        string name,
        out byte[] bytes,
        out string error)
    {
        bytes = [];
        error = "";

        if (!TryGetInput(parameters, name, out var raw))
        {
            error = $"missing required input '{name}'";
            return false;
        }

        try
        {
            bytes = Convert.FromBase64String(raw);
        }
        catch (FormatException)
        {
            error = $"input '{name}' is not valid base64";
            return false;
        }

        if (bytes.Length == 0)
        {
            error = $"input '{name}' decoded to zero bytes";
            return false;
        }

        if (!GdalUntrustedInputGuard.IsAdmissible(bytes, out var guardReason))
        {
            error = $"input '{name}' rejected: {guardReason}";
            bytes = [];
            return false;
        }

        return true;
    }

    public static bool TryGetBase64Input(
        IReadOnlyDictionary<string, string> parameters,
        string name,
        long maxBytes,
        out byte[] bytes,
        out string error)
    {
        bytes = [];
        error = "";

        if (!TryGetInput(parameters, name, out var raw))
        {
            error = $"missing required input '{name}'";
            return false;
        }

        // Reject oversized payloads BEFORE decoding so the MaxArtifactBytes
        // ceiling caps the decode-time allocation rather than letting an
        // attacker materialize ~0.75x the (unbounded) base64 length first.
        // Base64 packs 4 encoded chars into 3 decoded bytes, so the decoded
        // size is at most (raw.Length / 4) * 3. Any whitespace/newlines the
        // encoder may have inserted only make the real decoded size smaller,
        // so this remains a valid (conservative) upper bound on the payload.
        // Use long arithmetic to avoid int overflow on huge inputs.
        if ((long)raw.Length / 4 * 3 > maxBytes)
        {
            error = $"input '{name}' size exceeds configured MaxArtifactBytes={maxBytes}";
            return false;
        }

        try
        {
            bytes = Convert.FromBase64String(raw);
        }
        catch (FormatException)
        {
            error = $"input '{name}' is not valid base64";
            return false;
        }

        if (bytes.Length == 0)
        {
            error = $"input '{name}' decoded to zero bytes";
            bytes = [];
            return false;
        }

        // Refuse a content-sniffed VRT/XML indirection blob or an embedded /vsi
        // reference before it is ever materialized and opened by GDAL.
        if (!GdalUntrustedInputGuard.IsAdmissible(bytes, out var guardReason))
        {
            error = $"input '{name}' rejected: {guardReason}";
            bytes = [];
            return false;
        }

        // Belt-and-suspenders exact check: the upper-bound pre-check above can
        // admit a payload slightly over the cap when '=' padding shrinks the
        // real decoded length below the conservative bound. Cheap now that the
        // input is bounded.
        if (bytes.Length > maxBytes)
        {
            error = $"input '{name}' size {bytes.Length} bytes exceeds configured MaxArtifactBytes={maxBytes}";
            bytes = [];
            return false;
        }

        return true;
    }
}

internal readonly record struct GdalRasterInput(
    byte[]? InlineBytes,
    string? ReferencedPath,
    string? ExpectedETag,
    RasterSourceDimensions? DeclaredDimensions,
    RasterSourcePixelScale? DeclaredPixelScale)
{
    public bool IsInline => InlineBytes is not null;

    public static GdalRasterInput Inline(byte[] bytes) => new(bytes, null, null, null, null);

    public static GdalRasterInput Referenced(
        string path,
        string expectedETag,
        RasterSourceDimensions declaredDimensions,
        RasterSourcePixelScale? declaredPixelScale) =>
        new(null, path, expectedETag, declaredDimensions, declaredPixelScale);

    public bool TryAdmit(GdalWorkerOptions options, out string error)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (InlineBytes is { } bytes)
        {
            return GdalRasterDimensionGuard.TryAdmit(bytes, options, out error);
        }

        if (DeclaredDimensions is not { } dimensions)
        {
            error = "referenced raster is missing bounded catalog dimensions";
            return false;
        }

        // ObjectStoreCogRasterSourceDescriptor is definitionally TIFF. Apply the same
        // positive format allowlist as inline payloads before GDAL receives the VSI path.
        if (!GdalRasterDimensionGuard.TryAdmitContainerFormat(
                GdalRasterDimensionGuard.RasterContainerFormat.Tiff,
                options,
                out error))
        {
            return false;
        }

        return GdalRasterDimensionGuard.IsWithinLimits(
            new GdalRasterDimensionGuard.RasterDimensions(
                dimensions.Width,
                dimensions.Height,
                dimensions.BandCount,
                dimensions.BitsPerSample),
            options,
            out error);
    }

    public async Task<string> PreparePathAsync(
        string workspace,
        string fileName,
        CancellationToken cancellationToken)
    {
        if (InlineBytes is { } bytes)
        {
            var path = Path.Join(workspace, fileName);
            await File.WriteAllBytesAsync(path, bytes, cancellationToken).ConfigureAwait(false);
            return path;
        }

        return ReferencedPath
            ?? throw new InvalidOperationException("Raster input has neither inline bytes nor a referenced path.");
    }

    public void AddReadPin(List<string> arguments)
        => AddReadPin(arguments, ExpectedETag);

    public static void AddReadPin(List<string> arguments, string? expectedETag)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (string.IsNullOrWhiteSpace(expectedETag))
        {
            return;
        }

        arguments.Add("--config");
        arguments.Add("GDAL_HTTP_HEADERS");
        arguments.Add($"If-Match: {expectedETag}");
    }
}
