// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Xml.Linq;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Core.Features.Migration.Services;

public sealed partial class OgcServiceMigrationScanner
{
    private static readonly string[] FallbackSpatialAxisNames = ["x", "y", "z"];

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
