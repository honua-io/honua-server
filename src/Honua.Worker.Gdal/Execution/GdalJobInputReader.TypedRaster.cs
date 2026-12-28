// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Geoprocessing.Raster;

namespace Honua.Worker.Gdal.Execution;

internal static partial class GdalJobInputReader
{
    private readonly record struct TypedDescriptorRequest(string Json, string Name, GdalWorkerOptions Options);

    private readonly record struct TypedProjectionRequest
    {
        public required IReadOnlyDictionary<string, string> Parameters { get; init; }

        public required string Name { get; init; }

        public required GdalWorkerOptions Options { get; init; }

        public required RasterSourceDescriptor Descriptor { get; init; }
    }

    private readonly record struct ParsedDescriptorResult(RasterSourceDescriptor? Descriptor, string Error);

    private readonly record struct TypedRasterResult(GdalRasterInput Input, string Error)
    {
        public bool IsValid => Error.Length == 0;

        public static TypedRasterResult Ok(GdalRasterInput input) => new(input, "");

        public static TypedRasterResult Fail(string error) => new(default, error);
    }

    private static ParsedDescriptorResult ParseTypedRasterDescriptor(TypedDescriptorRequest request)
    {
        RasterSourceDescriptor descriptor;
        try
        {
            descriptor = RasterSourceJson.Deserialize(request.Json);
        }
        catch (JsonException)
        {
            return new ParsedDescriptorResult(null, $"typed raster input '{request.Name}' is not a valid descriptor");
        }

        var validation = RasterSourceDescriptorValidator.Validate(
            descriptor,
            new RasterSourceValidationOptions
            {
                MaxInlineBytes = (int)Math.Min(request.Options.MaxArtifactBytes, int.MaxValue),
            });
        if (!validation.IsValid)
        {
            var failure = validation.Errors[0];
            return new ParsedDescriptorResult(null, $"typed raster input '{request.Name}' is invalid ({failure.Code}): {failure.Message}");
        }

        if (descriptor.Selection is not null)
        {
            return new ParsedDescriptorResult(null, $"typed raster input '{request.Name}' uses a source selection that is not supported by the GDAL worker");
        }

        return new ParsedDescriptorResult(descriptor, "");
    }

    private static TypedRasterResult ProjectTypedRasterInput(TypedProjectionRequest request)
        => request.Descriptor switch
        {
            InlineRasterSourceDescriptor inline => ProjectInlineRaster(inline, request.Name),
            ObjectStoreCogRasterSourceDescriptor cog => ProjectCogRaster(cog, request),
            StagedArtifactRasterSourceDescriptor staged => ProjectStagedRaster(staged, request),
            _ => TypedRasterResult.Fail($"typed raster input '{request.Name}' source type is not supported by the GDAL worker"),
        };

    private static TypedRasterResult ProjectInlineRaster(InlineRasterSourceDescriptor inline, string name)
        => GdalUntrustedInputGuard.IsAdmissible(inline.Payload, out var guardReason)
            ? TypedRasterResult.Ok(GdalRasterInput.Inline(inline.Payload))
            : TypedRasterResult.Fail($"typed raster input '{name}' rejected: {guardReason}");

    private static TypedRasterResult ProjectCogRaster(ObjectStoreCogRasterSourceDescriptor cog, TypedProjectionRequest request)
    {
        if (string.IsNullOrWhiteSpace(cog.Content.ETag))
        {
            return TypedRasterResult.Fail($"typed raster input '{request.Name}' requires an ETag for a conditional worker read");
        }

        if (cog.DeclaredDimensions is null)
        {
            return TypedRasterResult.Fail($"typed raster input '{request.Name}' requires bounded catalog dimensions before native execution");
        }

        try
        {
            var path = GdalVsiPath.Build(cog.Provider, cog.StoreReference, cog.ObjectKey, request.Options.LocalCoverageRoot);
            return TypedRasterResult.Ok(GdalRasterInput.Referenced(path, cog.Content.ETag, cog.DeclaredDimensions, cog.DeclaredPixelScale));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return TypedRasterResult.Fail($"typed raster input '{request.Name}' specifies an invalid or unsupported storage location");
        }
    }

    private static TypedRasterResult ProjectStagedRaster(StagedArtifactRasterSourceDescriptor staged, TypedProjectionRequest request)
    {
        if (request.Parameters.TryGetValue(GdalWorkerParameterKeys.HydratedStagedSourcePrefix + request.Name, out var hydratedPath)
            && !string.IsNullOrWhiteSpace(hydratedPath)
            && staged.DeclaredDimensions is not null)
        {
            return TypedRasterResult.Ok(GdalRasterInput.Referenced(hydratedPath, staged.Version, staged.DeclaredDimensions, staged.DeclaredPixelScale));
        }

        return TypedRasterResult.Fail($"typed raster input '{request.Name}' was not materialized from its staging store");
    }
}
