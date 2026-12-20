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
    private static bool TryMapBinaryFormat(string normalizedFormat, out FeatureBinaryExportFormat format)
    {
        if (string.Equals(normalizedFormat, Wfs20Utilities.OutputFormats.Shapefile, StringComparison.OrdinalIgnoreCase))
        {
            format = FeatureBinaryExportFormat.Shapefile;
            return true;
        }

        if (string.Equals(normalizedFormat, Wfs20Utilities.OutputFormats.GeoPackage, StringComparison.OrdinalIgnoreCase))
        {
            format = FeatureBinaryExportFormat.GeoPackage;
            return true;
        }

        if (string.Equals(normalizedFormat, Wfs20Utilities.OutputFormats.FlatGeobuf, StringComparison.OrdinalIgnoreCase))
        {
            format = FeatureBinaryExportFormat.FlatGeobuf;
            return true;
        }

        format = default;
        return false;
    }

    private async Task<(IResult Result, int ReturnedCount)> BuildBinaryExportResultAsync(
        LayerQueryPlanSet planSet,
        PlanFormatOptions options,
        CancellationToken cancellationToken)
    {
        var (format, exporter) = ResolveBinaryExportTarget(planSet, options);
        var plan = planSet.Plans[0];
        var rows = await QuerySourceRowsAsync(plan, plan.Query, cancellationToken).ConfigureAwait(false);
        var request = await BuildBinaryExportRequestAsync(plan, rows, format, cancellationToken).ConfigureAwait(false);
        return await WriteBinaryExportResultAsync(plan.Descriptor.LocalName, request, exporter, cancellationToken).ConfigureAwait(false);
    }

    private static (FeatureBinaryExportFormat Format, IFeatureBinaryExporter Exporter) ResolveBinaryExportTarget(
        LayerQueryPlanSet planSet,
        PlanFormatOptions options)
    {
        if (planSet.Plans.Length != 1)
        {
            throw new WfsQueryException(
                "InvalidParameterValue",
                $"Output format '{options.NormalizedFormat}' requires a single feature type per request.",
                "typeNames");
        }

        if (!TryMapBinaryFormat(options.NormalizedFormat, out var format))
        {
            throw new WfsQueryException(
                "InvalidParameterValue",
                $"Unsupported output format '{options.NormalizedFormat}'.",
                "outputFormat");
        }

        var exporter = options.Context.RequestServices.GetService<IFeatureBinaryExporter>()
            ?? throw new WfsQueryException(
                "OperationNotSupported",
                $"Output format '{options.NormalizedFormat}' is not available in this server configuration.",
                "outputFormat");

        return (format, exporter);
    }

    private async Task<FeatureBinaryExportRequest> BuildBinaryExportRequestAsync(
        LayerQueryPlan plan,
        ImmutableArray<Feature> rows,
        FeatureBinaryExportFormat format,
        CancellationToken cancellationToken)
    {
        var fields = BuildBinaryExportFields(plan.Descriptor.Resource, plan.Query);
        var srid = plan.Query.OutputSrid ?? plan.Descriptor.Resource.Spatial?.SpatialReference?.ResolveSrid() ?? 4326;
        var crs = await _crsRegistry.ResolveBySridAsync(srid, cancellationToken).ConfigureAwait(false);

        return new FeatureBinaryExportRequest
        {
            Format = format,
            LayerName = plan.Descriptor.LocalName,
            Fields = fields,
            GeometryType = plan.Descriptor.Resource.Spatial?.GeometryType ?? MetadataV2GeometryType.None,
            Srid = srid,
            SrsName = $"EPSG:{srid}",
            PrjWkt = crs?.Wkt,
            Features = AsAsyncEnumerable(rows, cancellationToken)
        };
    }

    private static async Task<(IResult Result, int ReturnedCount)> WriteBinaryExportResultAsync(
        string layerName,
        FeatureBinaryExportRequest request,
        IFeatureBinaryExporter exporter,
        CancellationToken cancellationToken)
    {
        var stream = new MemoryStream();
        try
        {
            var result = await exporter.WriteAsync(request, stream, cancellationToken).ConfigureAwait(false);
            stream.Position = 0;
            var fileName = $"{SanitizeBinaryFileName(layerName)}{result.FileExtension}";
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

    private static List<FeatureBinaryExportField> BuildBinaryExportFields(MetadataV2Object resource, FeatureQuery query)
    {
        var projected = GetProjectedAttributeFields(resource, query);
        var fields = new List<FeatureBinaryExportField>();
        foreach (var field in projected)
        {
            fields.Add(new FeatureBinaryExportField(field.Name, field.Type, field.Nullable));
        }

        return fields;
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
