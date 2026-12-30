// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Xml.Linq;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Features.Migration.Services;

public sealed partial class OgcServiceMigrationScanner
{
    private static readonly string[] FallbackSpatialAxisNames = ["x", "y", "z"];
    private static readonly string[] FallbackLonLatAxisNames = ["lon", "lat", "z"];

    private static string? TrimOrNull(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? ReadWcsGridCrs(XElement coverageElement)
        => TrimOrNull(Descendants(coverageElement, "RectifiedGrid").FirstOrDefault()?.Attribute("srsName")?.Value);

    private static string[] ReadWcsDeclaredNativeCrs(XElement coverageElement)
    {
        var values = new List<string>();
        foreach (var element in Descendants(coverageElement, "nativeCRS"))
        {
            var value = TrimOrNull(element.Value);
            if (value is not null)
            {
                values.Add(value);
            }
        }

        foreach (var element in Descendants(coverageElement, "nativeCRSs"))
        {
            values.AddRange(SplitTokens(element.Value));
        }

        return values.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string? AddWcsPrimaryNativeCrs(List<OgcCoverageCrsMetadata> values, XElement coverageElement)
    {
        var gridCrs = ReadWcsGridCrs(coverageElement);
        var declaredNativeCrs = ReadWcsDeclaredNativeCrs(coverageElement);
        var envelope = SelectWcsEnvelope(coverageElement, gridCrs, declaredNativeCrs);
        var envelopeCrs = TrimOrNull(envelope?.Attribute("srsName")?.Value);
        if (envelope is not null && envelopeCrs is not null)
        {
            values.Add(new OgcCoverageCrsMetadata
            {
                Role = "native",
                Crs = envelopeCrs,
                AxisLabels = SplitTokens(envelope.Attribute("axisLabels")?.Value)
            });
            return envelopeCrs;
        }

        if (gridCrs is not null)
        {
            values.Add(new OgcCoverageCrsMetadata
            {
                Role = "native",
                Crs = gridCrs
            });
            return gridCrs;
        }

        return null;
    }

    private static XElement? SelectWcsEnvelope(XElement coverageElement, string? gridCrs, string[] declaredNativeCrs)
    {
        var envelopes = Descendants(coverageElement, "Envelope")
            .Concat(Descendants(coverageElement, "EnvelopeWithTimePeriod"))
            .ToArray();
        if (envelopes.Length == 0)
        {
            return null;
        }

        if (gridCrs is not null)
        {
            return envelopes
                .Where(envelope => AreEquivalentCrs(envelope.Attribute("srsName")?.Value, gridCrs))
                .MaxBy(static element => element.Attribute("axisLabels") is not null);
        }

        return SelectWcsEnvelopeWithoutGridCrs(envelopes, declaredNativeCrs);
    }

    private static XElement? SelectWcsEnvelopeWithoutGridCrs(XElement[] envelopes, string[] declaredNativeCrs)
    {
        if (envelopes.Length == 1)
        {
            var singleSrs = TrimOrNull(envelopes[0].Attribute("srsName")?.Value);
            return declaredNativeCrs.Length == 0 ||
                   singleSrs is null ||
                   declaredNativeCrs.Any(native => AreEquivalentCrs(singleSrs, native))
                ? envelopes[0]
                : null;
        }

        if (declaredNativeCrs.Length == 0)
        {
            return null;
        }

        var matching = envelopes
            .Where(envelope => declaredNativeCrs.Any(native => AreEquivalentCrs(envelope.Attribute("srsName")?.Value, native)))
            .ToArray();
        if (matching.Length == 0)
        {
            return null;
        }

        var firstSrs = TrimOrNull(matching[0].Attribute("srsName")?.Value);
        if (matching.Any(envelope => !AreEquivalentCrs(envelope.Attribute("srsName")?.Value, firstSrs)))
        {
            return null;
        }

        return matching.MaxBy(static element => element.Attribute("axisLabels") is not null);
    }

    private static XElement? SelectLonLatFallbackEnvelope(XElement coverageElement, string? primaryCrs)
        => IsLonLatCrs(primaryCrs)
            ? Descendants(coverageElement, "lonLatEnvelope").FirstOrDefault()
            : null;

    private static string? ResolvePrimaryWcsCrs(OgcCoverageCrsMetadata[] crs)
        => crs.FirstOrDefault(static item => string.Equals(item.Role, "native", StringComparison.OrdinalIgnoreCase))?.Crs
           ?? crs.FirstOrDefault()?.Crs;

    private static bool ShouldEmitWcsGridResolutions(XElement? envelope, XElement coverageElement, string? primaryCrs)
    {
        if (envelope is null)
        {
            return false;
        }

        var gridCrs = ReadWcsGridCrs(coverageElement);
        var declaredNativeCrs = ReadWcsDeclaredNativeCrs(coverageElement);
        if (string.Equals(envelope.Name.LocalName, "lonLatEnvelope", StringComparison.OrdinalIgnoreCase))
        {
            if (gridCrs is not null)
            {
                return IsLonLatCrs(gridCrs);
            }

            return declaredNativeCrs.Length > 0
                ? declaredNativeCrs.All(IsLonLatCrs)
                : IsLonLatCrs(primaryCrs);
        }

        var envelopeCrs = TrimOrNull(envelope.Attribute("srsName")?.Value);
        if (gridCrs is not null)
        {
            return AreEquivalentCrs(gridCrs, envelopeCrs);
        }

        if (envelopeCrs is null || declaredNativeCrs.Length == 0)
        {
            return true;
        }

        return declaredNativeCrs.All(native => AreEquivalentCrs(native, envelopeCrs));
    }

    private static bool AreEquivalentCrs(string? left, string? right)
    {
        var trimmedLeft = TrimOrNull(left);
        var trimmedRight = TrimOrNull(right);
        if (trimmedLeft is null || trimmedRight is null)
        {
            return false;
        }

        if (string.Equals(trimmedLeft, trimmedRight, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (CrsIdentifier.IsCrs84(trimmedLeft) && CrsIdentifier.IsCrs84(trimmedRight))
        {
            return true;
        }

        return CrsIdentifier.TryParseEpsgCode(trimmedLeft, out var leftCode) &&
               CrsIdentifier.TryParseEpsgCode(trimmedRight, out var rightCode) &&
               leftCode == rightCode;
    }

    private static bool IsLonLatCrs(string? crs)
    {
        var trimmed = TrimOrNull(crs);
        return trimmed is not null && (CrsIdentifier.IsCrs84(trimmed) || CrsIdentifier.IsWgs84(trimmed));
    }

    private static string[] ResolveWcsEnvelopeLabels(
        XElement? envelope,
        string[] gridLabels,
        (string[] Lower, string[] Upper) bounds)
    {
        var envelopeLabels = SplitTokens(envelope?.Attribute("axisLabels")?.Value);
        if (envelopeLabels.Length > 0)
        {
            return envelopeLabels;
        }

        var isLonLatEnvelope = envelope is not null &&
            string.Equals(envelope.Name.LocalName, "lonLatEnvelope", StringComparison.OrdinalIgnoreCase);
        if (gridLabels.Length == bounds.Lower.Length)
        {
            if (isLonLatEnvelope &&
                gridLabels.Length >= 2 &&
                string.Equals(NormalizeAxisType(gridLabels[0]), "y", StringComparison.Ordinal) &&
                string.Equals(NormalizeAxisType(gridLabels[1]), "x", StringComparison.Ordinal))
            {
                var reordered = (string[])gridLabels.Clone();
                (reordered[0], reordered[1]) = (reordered[1], reordered[0]);
                return reordered;
            }

            return gridLabels;
        }

        if (gridLabels.Length == 0 &&
            bounds.Lower.Length is 2 or 3 &&
            bounds.Upper.Length == bounds.Lower.Length)
        {
            return (isLonLatEnvelope ? FallbackLonLatAxisNames : FallbackSpatialAxisNames)[..bounds.Lower.Length];
        }

        return [];
    }

    private static (string[] Lower, string[] Upper) ReadWcsEnvelopeBounds(XElement? envelope)
    {
        if (envelope is null)
        {
            return ([], []);
        }

        var lower = SplitTokens(ChildValue(envelope, "lowerCorner"));
        var upper = SplitTokens(ChildValue(envelope, "upperCorner"));
        if (lower.Length > 0 || upper.Length > 0)
        {
            return (lower, upper);
        }

        var positions = Elements(envelope, "pos")
            .Select(static element => SplitTokens(element.Value))
            .Where(static tokens => tokens.Length > 0)
            .ToArray();
        return positions.Length >= 2
            ? (positions[0], positions[1])
            : ([], []);
    }

    private static string?[] ReadWcsGridResolutions(XElement coverageElement)
        => Descendants(coverageElement, "offsetVector")
            .Select(static element => TryComputeOffsetVectorResolution(element.Value))
            .ToArray();

    private static string? TryComputeOffsetVectorResolution(string rawVector)
    {
        var tokens = SplitTokens(rawVector);
        if (tokens.Length == 0)
        {
            return null;
        }

        var nonZeroCount = 0;
        var singleNonZero = 0d;
        var sumOfSquares = 0d;
        foreach (var token in tokens)
        {
            if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var component) ||
                !double.IsFinite(component))
            {
                return null;
            }

            if (Math.Abs(component) <= double.Epsilon)
            {
                continue;
            }

            nonZeroCount++;
            singleNonZero = component;
            sumOfSquares += component * component;
        }

        if (nonZeroCount == 0)
        {
            return null;
        }

        var magnitude = nonZeroCount == 1 ? Math.Abs(singleNonZero) : Math.Sqrt(sumOfSquares);
        return magnitude.ToString("G15", CultureInfo.InvariantCulture);
    }

    private static IEnumerable<OgcCoverageCrsMetadata> ReadWcs10SupportedCrs(
        XElement coverageElement,
        string? primaryNativeCrs)
    {
        foreach (var element in Descendants(coverageElement, "nativeCRSs")
                     .Concat(Descendants(coverageElement, "requestResponseCRSs"))
                     .Concat(Descendants(coverageElement, "responseCRSs")))
        {
            var isNativeElement = element.Name.LocalName.Contains("native", StringComparison.OrdinalIgnoreCase);
            foreach (var token in SplitTokens(element.Value))
            {
                if (isNativeElement && primaryNativeCrs is not null && AreEquivalentCrs(token, primaryNativeCrs))
                {
                    continue;
                }

                yield return new OgcCoverageCrsMetadata
                {
                    Role = isNativeElement && primaryNativeCrs is null ? "native" : "supported",
                    Crs = token
                };
            }
        }
    }

    private static IEnumerable<OgcCoverageFormatMetadata> ReadWcs10CoverageFormats(XElement coverageElement)
    {
        var nativeFormats = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var supportedFormats in Descendants(coverageElement, "supportedFormats"))
        {
            var nativeFormat = AttributeValue(supportedFormats, "nativeFormat");
            if (!string.IsNullOrWhiteSpace(nativeFormat))
            {
                nativeFormats.Add(nativeFormat);
            }
        }

        foreach (var element in Descendants(coverageElement, "formats"))
        {
            var value = element.Value.Trim();
            if (!string.IsNullOrWhiteSpace(value))
            {
                yield return BuildCoverageFormat(value, isNative: nativeFormats.Contains(value) ? true : null);
            }
        }

        foreach (var nativeFormat in nativeFormats)
        {
            yield return BuildCoverageFormat(nativeFormat, isNative: true);
        }
    }
}
