// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Core.Features.Migration.Services;

public sealed partial class OgcServiceMigrationScanner
{
    private static readonly string[] FallbackSpatialAxisNames = ["x", "y", "z"];

    [GeneratedRegex(@"EPSG(?::+|/\d+/|/)(\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EpsgCodeSuffixRegex();

    private static string? TrimOrNull(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? ReadWcsGridCrs(XElement coverageElement)
        => TrimOrNull(Descendants(coverageElement, "RectifiedGrid").FirstOrDefault()?.Attribute("srsName")?.Value);

    private static void AddWcsPrimaryNativeCrs(List<OgcCoverageCrsMetadata> values, XElement coverageElement)
    {
        var gridCrs = ReadWcsGridCrs(coverageElement);
        var envelope = SelectWcsEnvelope(coverageElement, gridCrs);
        var envelopeCrs = TrimOrNull(envelope?.Attribute("srsName")?.Value);
        if (envelope is not null && envelopeCrs is not null)
        {
            values.Add(new OgcCoverageCrsMetadata
            {
                Role = "native",
                Crs = envelopeCrs,
                AxisLabels = SplitTokens(envelope.Attribute("axisLabels")?.Value)
            });
            return;
        }

        if (gridCrs is not null)
        {
            values.Add(new OgcCoverageCrsMetadata
            {
                Role = "native",
                Crs = gridCrs
            });
        }
    }

    private static XElement? SelectWcsEnvelope(XElement coverageElement, string? gridCrs)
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

        return envelopes.MaxBy(static element => element.Attribute("axisLabels") is not null);
    }

    private static XElement? SelectLonLatFallbackEnvelope(XElement coverageElement, string? primaryCrs)
        => IsLonLatCrs(primaryCrs)
            ? Descendants(coverageElement, "lonLatEnvelope").FirstOrDefault()
            : null;

    private static string? ResolvePrimaryWcsCrs(OgcCoverageCrsMetadata[] crs)
        => crs.FirstOrDefault(static item => string.Equals(item.Role, "native", StringComparison.OrdinalIgnoreCase))?.Crs
           ?? crs.FirstOrDefault()?.Crs;

    private static bool ShouldEmitWcsGridResolutions(XElement? envelope, string? gridCrs, string? primaryCrs)
    {
        if (envelope is null)
        {
            return false;
        }

        if (string.Equals(envelope.Name.LocalName, "lonLatEnvelope", StringComparison.OrdinalIgnoreCase))
        {
            return gridCrs is null ? IsLonLatCrs(primaryCrs) : IsLonLatCrs(gridCrs);
        }

        if (gridCrs is null)
        {
            return true;
        }

        return AreEquivalentCrs(gridCrs, envelope.Attribute("srsName")?.Value);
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

        if (IsCrs84(trimmedLeft) && IsCrs84(trimmedRight))
        {
            return true;
        }

        var leftCode = TryExtractEpsgCode(trimmedLeft);
        return leftCode is not null && leftCode == TryExtractEpsgCode(trimmedRight);
    }

    private static bool IsLonLatCrs(string? crs)
    {
        var trimmed = TrimOrNull(crs);
        if (trimmed is null)
        {
            return false;
        }

        return IsCrs84(trimmed) || TryExtractEpsgCode(trimmed) == 4326;
    }

    private static bool IsCrs84(string crs)
        => crs.Contains("CRS84", StringComparison.OrdinalIgnoreCase);

    private static int? TryExtractEpsgCode(string crs)
    {
        var match = EpsgCodeSuffixRegex().Match(crs);
        if (!match.Success)
        {
            return null;
        }

        return int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var code) && code > 0
            ? code
            : null;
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

        if (gridLabels.Length == bounds.Lower.Length)
        {
            return gridLabels;
        }

        return gridLabels.Length == 0 &&
               bounds.Lower.Length is 2 or 3 &&
               bounds.Upper.Length == bounds.Lower.Length
            ? FallbackSpatialAxisNames[..bounds.Lower.Length]
            : [];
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

    private static IEnumerable<OgcCoverageCrsMetadata> ReadWcs10SupportedCrs(XElement coverageElement)
    {
        foreach (var element in Descendants(coverageElement, "nativeCRSs")
                     .Concat(Descendants(coverageElement, "requestResponseCRSs"))
                     .Concat(Descendants(coverageElement, "responseCRSs")))
        {
            var role = element.Name.LocalName.Contains("native", StringComparison.OrdinalIgnoreCase)
                ? "native"
                : "supported";
            foreach (var token in SplitTokens(element.Value))
            {
                yield return new OgcCoverageCrsMetadata
                {
                    Role = role,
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
