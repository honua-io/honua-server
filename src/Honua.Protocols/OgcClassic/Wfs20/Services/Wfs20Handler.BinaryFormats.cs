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
    private sealed class BinaryExportBuildInput
    {
        public required WfsFeatureTypeDescriptor Descriptor { get; init; }
        public required FeatureQuery Query { get; init; }
        public ImmutableArray<string>? RequestedOutFields { get; init; }
        public required ImmutableArray<Feature> Rows { get; init; }
        public required FeatureBinaryExportFormat Format { get; init; }
        public required FeatureBinaryExportOrder Ordering { get; init; }
    }

    private sealed class EmptyBinaryExportInput
    {
        public required HttpContext Context { get; init; }
        public required string NormalizedFormat { get; init; }
        public required ImmutableArray<WfsFeatureTypeDescriptor> SelectedTypes { get; init; }
    }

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
        EmptyBinaryExportInput input,
        CancellationToken cancellationToken)
    {
        var format = MapBinaryFormat(input.NormalizedFormat)
            ?? throw new WfsQueryException("InvalidParameterValue", $"Unsupported output format '{input.NormalizedFormat}'.", "outputFormat");
        if (input.SelectedTypes.Length != 1)
        {
            throw BinaryFormatRequiresSingleType(input.NormalizedFormat);
        }

        var exporter = ResolveBinaryExporter(input.Context, input.NormalizedFormat);
        var descriptor = input.SelectedTypes[0];
        var request = await BuildBinaryExportRequestAsync(
            new BinaryExportBuildInput
            {
                Descriptor = descriptor,
                Query = new FeatureQuery(),
                Rows = [],
                Format = format,
                Ordering = FeatureBinaryExportOrder.SpatialIndex
            },
            cancellationToken).ConfigureAwait(false);
        var (result, _) = await WriteBinaryExportResultAsync(
            new BinaryExportWriteInput(descriptor.LocalName, request, exporter),
            cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task<FormattedPlanResult> BuildBinaryExportResultAsync(
        LayerQueryPlanSet planSet,
        PlanFormatOptions options,
        CancellationToken cancellationToken)
    {
        var format = MapBinaryFormat(options.NormalizedFormat)
            ?? throw new WfsQueryException("InvalidParameterValue", $"Unsupported output format '{options.NormalizedFormat}'.", "outputFormat");
        if (options.SelectedTypes.Length != 1)
        {
            throw BinaryFormatRequiresSingleType(options.NormalizedFormat);
        }

        var exporter = ResolveBinaryExporter(options.Context, options.NormalizedFormat);
        var descriptor = options.SelectedTypes[0];
        var plan = planSet.Plans.FirstOrDefault();
        var rows = plan is null
            ? []
            : await QuerySourceRowsAsync(plan, plan.Query, cancellationToken).ConfigureAwait(false);
        var request = await BuildBinaryExportRequestAsync(
            new BinaryExportBuildInput
            {
                Descriptor = descriptor,
                Query = plan?.Query ?? new FeatureQuery(),
                RequestedOutFields = plan?.RequestedOutFields,
                Rows = rows,
                Format = format,
                Ordering = options.Ordering
            },
            cancellationToken).ConfigureAwait(false);
        var written = await WriteBinaryExportResultAsync(
            new BinaryExportWriteInput(descriptor.LocalName, request, exporter),
            cancellationToken).ConfigureAwait(false);
        return written with { SingleFeature = rows.Length == 1 ? rows[0] : (Feature?)null };
    }

    private static WfsQueryException BinaryFormatRequiresSingleType(string normalizedFormat)
        => new(
            "InvalidParameterValue",
            $"Output format '{normalizedFormat}' requires exactly one visible feature type per request.",
            "typeNames");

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
        var shape = CreateTabularShape(input.Descriptor, input.RequestedOutFields ?? input.Query.OutFields);
        var fields = shape.AttributeFields.OfType<MetadataV2Field>().ToArray();
        MetadataV2Field[] exposedFields =
            [.. fields.Select(field => field with { Name = shape.ExposedFields.ExposedNameOf(field) })];
        ImmutableArray<Feature> rows = shape.ExposedFields.HasAliasesOrComputed
            ? [.. input.Rows.Select(row => ExposeAttributes(shape, fields, row))]
            : input.Rows;
        var srid = input.Query.OutputSrid ?? input.Descriptor.Resource.Spatial?.SpatialReference?.ResolveSrid() ?? 4326;
        var crs = await _crsRegistry.ResolveBySridAsync(srid, cancellationToken).ConfigureAwait(false);

        return new FeatureBinaryExportRequest
        {
            Format = input.Format,
            Resource = input.Descriptor.Resource with { SchemaFields = exposedFields },
            LayerName = input.Descriptor.LocalName,
            Fields = exposedFields,
            GeometryType = input.Descriptor.Resource.Spatial?.GeometryType ?? MetadataV2GeometryType.None,
            Srid = srid,
            SrsName = $"EPSG:{srid}",
            PrjWkt = crs?.Wkt,
            Ordering = input.Ordering,
            Features = AsAsyncEnumerable(rows, cancellationToken)
        };
    }

    private static Feature ExposeAttributes(WfsTabularShape shape, MetadataV2Field[] fields, Feature row)
        => row with
        {
            Attributes = fields.ToImmutableDictionary(
                field => shape.ExposedFields.ExposedNameOf(field),
                field => shape.ReadValue(row, field),
                StringComparer.OrdinalIgnoreCase)
        };

    private static async Task<FormattedPlanResult> WriteBinaryExportResultAsync(
        BinaryExportWriteInput input,
        CancellationToken cancellationToken)
    {
        var stream = new MemoryStream();
        try
        {
            var result = await input.Exporter.WriteAsync(input.Request, stream, cancellationToken).ConfigureAwait(false);
            stream.Position = 0;
            var fileName = $"{SanitizeBinaryFileName(input.LayerName)}{result.FileExtension}";
            return new FormattedPlanResult(Results.Stream(stream, result.ContentType, fileName), checked((int)result.WrittenCount));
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

    internal static string SanitizeBinaryFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new char[name.Length];
        for (var i = 0; i < name.Length; i++)
        {
            var ch = name[i];
            cleaned[i] = Array.IndexOf(invalid, ch) >= 0 || char.IsControl(ch) || ch is '/' or '\\' or '"' or ';' ? '_' : ch;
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
