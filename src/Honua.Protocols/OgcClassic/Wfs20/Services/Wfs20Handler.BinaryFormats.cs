// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Honua.Core.Features.Exports;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{
    private readonly record struct BinaryExportBuildInput(
        WfsFeatureTypeDescriptor Descriptor,
        FeatureQuery Query,
        ImmutableArray<Feature> Rows,
        FeatureBinaryExportFormat Format,
        FeatureBinaryExportOrder Ordering);

    private readonly record struct BinaryExportWriteInput(
        string LayerName,
        FeatureBinaryExportRequest Request,
        IFeatureBinaryExporter Exporter);

    private static FeatureBinaryExportFormat? MapBinaryFormat(string normalizedFormat)
    {
        if (string.Equals(normalizedFormat, Wfs20Utilities.OutputFormats.Shapefile, StringComparison.OrdinalIgnoreCase))
        {
            return FeatureBinaryExportFormat.Shapefile;
        }

        if (string.Equals(normalizedFormat, Wfs20Utilities.OutputFormats.GeoPackage, StringComparison.OrdinalIgnoreCase))
        {
            return FeatureBinaryExportFormat.GeoPackage;
        }

        if (string.Equals(normalizedFormat, Wfs20Utilities.OutputFormats.FlatGeobuf, StringComparison.OrdinalIgnoreCase))
        {
            return FeatureBinaryExportFormat.FlatGeobuf;
        }

        return null;
    }

    private async Task<IResult> BuildEmptyBinaryExportResultAsync(
        HttpContext context,
        string normalizedFormat,
        ImmutableArray<WfsFeatureTypeDescriptor> selectedTypes,
        CancellationToken cancellationToken)
    {
        var format = MapBinaryFormat(normalizedFormat)
            ?? throw new WfsQueryException("InvalidParameterValue", $"Unsupported output format '{normalizedFormat}'.", "outputFormat");
        if (selectedTypes.Length != 1)
        {
            throw new WfsQueryException(
                "InvalidParameterValue",
                $"Output format '{normalizedFormat}' requires a single feature type per request.",
                "typeNames");
        }

        var exporter = ResolveBinaryExporter(context, normalizedFormat);
        var descriptor = selectedTypes[0];
        var request = await BuildBinaryExportRequestAsync(
            new BinaryExportBuildInput(descriptor, new FeatureQuery(), [], format, FeatureBinaryExportOrder.SpatialIndex),
            cancellationToken).ConfigureAwait(false);
        var (result, _) = await WriteBinaryExportResultAsync(
            new BinaryExportWriteInput(descriptor.LocalName, request, exporter),
            cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task<(IResult Result, int ReturnedCount)> BuildBinaryExportResultAsync(
        LayerQueryPlanSet planSet,
        PlanFormatOptions options,
        CancellationToken cancellationToken)
    {
        var format = MapBinaryFormat(options.NormalizedFormat)
            ?? throw new WfsQueryException("InvalidParameterValue", $"Unsupported output format '{options.NormalizedFormat}'.", "outputFormat");
        if (options.SelectedTypes.Length != 1)
        {
            throw new WfsQueryException(
                "InvalidParameterValue",
                $"Output format '{options.NormalizedFormat}' requires a single feature type per request.",
                "typeNames");
        }

        var exporter = ResolveBinaryExporter(options.Context, options.NormalizedFormat);
        var descriptor = options.SelectedTypes[0];
        var rows = planSet.Plans.Length == 0
            ? []
            : await QuerySourceRowsAsync(planSet.Plans[0], planSet.Plans[0].Query, cancellationToken).ConfigureAwait(false);
        var query = planSet.Plans.Length == 0 ? new FeatureQuery() : planSet.Plans[0].Query;
        var ordering = options.HasExplicitSort
            ? FeatureBinaryExportOrder.PreserveInput
            : FeatureBinaryExportOrder.SpatialIndex;

        var request = await BuildBinaryExportRequestAsync(
            new BinaryExportBuildInput(descriptor, query, rows, format, ordering),
            cancellationToken).ConfigureAwait(false);
        return await WriteBinaryExportResultAsync(
            new BinaryExportWriteInput(descriptor.LocalName, request, exporter),
            cancellationToken).ConfigureAwait(false);
    }

    private static IFeatureBinaryExporter ResolveBinaryExporter(HttpContext context, string normalizedFormat)
        => context.RequestServices.GetService<IFeatureBinaryExporter>()
           ?? throw new WfsQueryException(
               "OperationNotSupported",
               $"Output format '{normalizedFormat}' is not available in this server configuration.",
               "outputFormat");

    private async Task<FeatureBinaryExportRequest> BuildBinaryExportRequestAsync(
        BinaryExportBuildInput input,
        CancellationToken cancellationToken)
    {
        var fields = GetProjectedAttributeFields(input.Descriptor.Resource, input.Query).ToArray();
        var srid = input.Query.OutputSrid ?? input.Descriptor.Resource.Spatial?.SpatialReference?.ResolveSrid() ?? 4326;
        var crs = await _crsRegistry.ResolveBySridAsync(srid, cancellationToken).ConfigureAwait(false);

        return new FeatureBinaryExportRequest
        {
            Format = input.Format,
            Resource = input.Descriptor.Resource,
            LayerName = input.Descriptor.LocalName,
            Fields = fields,
            GeometryType = input.Descriptor.Resource.Spatial?.GeometryType ?? MetadataV2GeometryType.None,
            Srid = srid,
            SrsName = $"EPSG:{srid}",
            PrjWkt = crs?.Wkt,
            Ordering = input.Ordering,
            Features = AsAsyncEnumerable(input.Rows, cancellationToken)
        };
    }

    private static async Task<(IResult Result, int ReturnedCount)> WriteBinaryExportResultAsync(
        BinaryExportWriteInput input,
        CancellationToken cancellationToken)
    {
        var stream = new MemoryStream();
        try
        {
            var result = await input.Exporter.WriteAsync(input.Request, stream, cancellationToken).ConfigureAwait(false);
            stream.Position = 0;
            var fileName = $"{SanitizeBinaryFileName(input.LayerName)}{result.FileExtension}";
            return (Results.Stream(stream, result.ContentType, fileName), checked((int)result.WrittenCount));
        }
        catch (InvalidOperationException ex)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw new WfsQueryException("InvalidParameterValue", ex.Message, "outputFormat");
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static string SanitizeBinaryFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new char[name.Length];
        for (var i = 0; i < name.Length; i++)
        {
            var ch = name[i];
            cleaned[i] = Array.IndexOf(invalid, ch) >= 0 || ch is '/' or '\\' ? '_' : ch;
        }

        var result = new string(cleaned).Trim();
        return result.Length == 0 ? "features" : result;
    }

    private static async IAsyncEnumerable<Feature> AsAsyncEnumerable(
        ImmutableArray<Feature> rows,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return row;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }
}
