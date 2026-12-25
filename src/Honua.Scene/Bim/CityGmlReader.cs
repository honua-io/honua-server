// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Xml.Linq;
using Honua.Core.Features.Infrastructure.Xml;
using Honua.Core.Features.Scene.Domain;

namespace Honua.Core.Features.Scene.Bim;

public static class CityGmlReader
{
    private const long MaxDocumentCharacters = 256L * 1024 * 1024;

    private const long MaxDocumentBytes = 256L * 1024 * 1024;

    private const int MaxElementDepth = 256;

    private static System.Xml.XmlReaderSettings CreateReaderSettings() => new()
    {
        // LoadOptions.None + the safe reader settings (DTD disabled, no external
        // resolver) harden the parse against XXE; CityGML never relies on a DTD.
        // MaxCharactersFromEntities = 0 blocks entity-expansion amplification and
        // MaxCharactersInDocument caps the total document size so an oversized-
        // but-well-formed document cannot make XDocument materialize an unbounded
        // tree (DoS). The shared SecureXmlDocumentParser applies the same
        // DTD/entity caps but only accepts a buffered string; CityGML reads a
        // stream, so the caps are applied inline here.
        DtdProcessing = System.Xml.DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersFromEntities = 0,
        MaxCharactersInDocument = MaxDocumentCharacters,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true
    };

    public static CityGmlModel Read(byte[] source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        return ReadFromBuffer(source, source.Length, cancellationToken);
    }

    public static CityGmlModel Read(Stream source)
    {
        ArgumentNullException.ThrowIfNull(source);

        // Buffer the document once so the depth pre-scan and the materializing
        // load both read from the same bytes (a stream may be forward-only). The
        // copy is BOUNDED: an oversized stream is rejected mid-copy instead of
        // being fully materialized before the parser-level character cap applies,
        // so a multi-gigabyte body cannot exhaust process memory here.
        using var buffer = CopyWithLimit(source, MaxDocumentBytes);
        return ReadFromBuffer(buffer.GetBuffer(), (int)buffer.Length, CancellationToken.None);
    }

    private static MemoryStream CopyWithLimit(Stream source, long maxBytes)
    {
        var buffer = new MemoryStream();
        try
        {
            var chunk = new byte[81920];
            long total = 0;
            int read;
            while ((read = source.Read(chunk, 0, chunk.Length)) > 0)
            {
                total += read;
                if (total > maxBytes)
                {
                    throw new CityGmlFormatException(
                        SceneGenerationErrorCodes.ModelAssetInvalid,
                        $"CityGML document exceeds the {maxBytes}-byte input limit.");
                }

                buffer.Write(chunk, 0, read);
            }
        }
        catch
        {
            buffer.Dispose();
            throw;
        }

        return buffer;
    }

    private static CityGmlModel ReadFromBuffer(byte[] source, int length, CancellationToken cancellationToken)
    {
        // Pre-scan depth with a streaming reader (no tree materialization) so a
        // pathologically deep document is rejected as a CityGmlFormatException
        // instead of StackOverflowing the load below.
        EnsureDepthWithinLimit(source, length, cancellationToken);

        XDocument document;
        try
        {
            using var stream = new CancellableReadStream(source, length, cancellationToken);
            using var reader = System.Xml.XmlReader.Create(stream, CreateReaderSettings());
            document = XmlDocumentLoader.Load(reader);
        }
        catch (System.Xml.XmlException ex)
        {
            throw new CityGmlFormatException(
                SceneGenerationErrorCodes.ModelAssetInvalid,
                "CityGML document is not well-formed XML.",
                ex);
        }

        var root = document.Root
            ?? throw new CityGmlFormatException(
                SceneGenerationErrorCodes.ModelAssetInvalid,
                "CityGML document is empty.");

        var sourceCrs = root.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "Envelope")?
            .Attribute("srsName")?.Value;
        var latitudeFirst = IsLatitudeFirst(sourceCrs);

        var buildings = new List<CityGmlBuilding>();
        // Document-order ordinal for the synthetic fallback id; incremented for
        // every Building/BuildingPart element in document order so a missing
        // gml:id yields a deterministic id ("building-{ordinal}") that is stable
        // across reads, preserving the documented byte-stability guarantee
        // (a random Guid would break content-addressed caching / ETags).
        var buildingOrdinal = 0;
        foreach (var element in root.Descendants())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (element.Name.LocalName is not ("Building" or "BuildingPart"))
            {
                continue;
            }

            var building = ReadBuilding(element, buildingOrdinal);
            buildingOrdinal++;
            if (building is not null)
            {
                buildings.Add(building);
            }
        }

        if (buildings.Count == 0)
        {
            throw new CityGmlFormatException(
                SceneGenerationErrorCodes.ModelAssetInvalid,
                "CityGML document contains no parseable bldg:Building geometry.");
        }

        return new CityGmlModel
        {
            SourceCrs = sourceCrs,
            LatitudeFirst = latitudeFirst,
            Buildings = buildings
        };
    }

    private static void EnsureDepthWithinLimit(byte[] source, int length, CancellationToken cancellationToken)
    {
        try
        {
            using var stream = new CancellableReadStream(source, length, cancellationToken);
            using var reader = System.Xml.XmlReader.Create(stream, CreateReaderSettings());
            while (reader.Read())
            {
                if (reader.NodeType == System.Xml.XmlNodeType.Element && reader.Depth > MaxElementDepth)
                {
                    throw new CityGmlFormatException(
                        SceneGenerationErrorCodes.ModelAssetInvalid,
                        $"CityGML document exceeds the maximum element nesting depth of {MaxElementDepth}.");
                }
            }
        }
        catch (System.Xml.XmlException ex)
        {
            throw new CityGmlFormatException(
                SceneGenerationErrorCodes.ModelAssetInvalid,
                "CityGML document is not well-formed XML.",
                ex);
        }
    }

    private static CityGmlBuilding? ReadBuilding(XElement element, int ordinal)
    {
        var id = GmlId(element) ?? $"building-{ordinal.ToString(CultureInfo.InvariantCulture)}";

        string? name = null;
        int? storeysAbove = null;
        int? storeysBelow = null;
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);

        // Direct (non-descendant) children give the building-level metadata; a
        // nested BuildingPart's own surfaces are handled when the descendant
        // walk reaches that BuildingPart element separately.
        foreach (var child in element.Elements())
        {
            switch (child.Name.LocalName)
            {
                case "name" when name is null:
                    name = Trim(child.Value);
                    break;
                case "storeysAboveGround":
                    storeysAbove = ParseInt(child.Value);
                    break;
                case "storeysBelowGround":
                    storeysBelow = ParseInt(child.Value);
                    break;
                case "stringAttribute":
                case "intAttribute":
                case "doubleAttribute":
                case "genericAttribute":
                    ReadGenericAttribute(child, attributes);
                    break;
            }
        }

        var surfaces = new List<CityGmlBoundarySurface>();
        // Collect boundary surfaces owned by THIS building only — stop the walk
        // at any nested Building/BuildingPart so a part's surfaces are not
        // double-counted (the descendant pass over the document handles parts).
        foreach (var surfaceElement in DescendantsUntilNestedBuilding(element)
                     .Where(e => IsBoundarySurfaceType(e.Name.LocalName)))
        {
            ReadBoundarySurface(surfaceElement, surfaces);
        }

        if (surfaces.Count == 0)
        {
            return null;
        }

        // CityGML 2.0 has no first-class storey; synthesise a single
        // whole-building storey so the BSL hierarchy stays building -> storey ->
        // component. Storey decomposition from bldg:Room is a tracked follow-up.
        var storey = new CityGmlStorey
        {
            Id = $"{id}-storey-1",
            Name = storeysAbove is { } above ? $"Storeys above ground: {above}" : null,
            Surfaces = surfaces
        };

        return new CityGmlBuilding
        {
            Id = id,
            Name = name,
            StoreysAboveGround = storeysAbove,
            StoreysBelowGround = storeysBelow,
            Attributes = attributes,
            Storeys = new[] { storey }
        };
    }

    private static IEnumerable<XElement> DescendantsUntilNestedBuilding(XElement building)
    {
        foreach (var child in building.Elements())
        {
            if (child.Name.LocalName is "Building" or "BuildingPart")
            {
                continue;
            }
            yield return child;
            foreach (var nested in DescendantsUntilNestedBuilding(child))
            {
                yield return nested;
            }
        }
    }

    private static void ReadBoundarySurface(XElement element, List<CityGmlBoundarySurface> sink)
    {
        var surfaceType = element.Name.LocalName;
        var discipline = MapDiscipline(surfaceType);
        var baseId = GmlId(element) ?? $"{surfaceType}-{sink.Count}";

        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var child in element.Elements()
                     .Where(c => c.Name.LocalName is "stringAttribute" or "intAttribute"
                         or "doubleAttribute" or "genericAttribute"))
        {
            ReadGenericAttribute(child, attributes);
        }

        // Each exterior LinearRing under the surface becomes one BSL component
        // feature. gml:exterior selects the outer ring; interior holes are
        // skipped in this slice.
        var ringIndex = 0;
        foreach (var ringElement in element.Descendants().Where(e => e.Name.LocalName == "LinearRing"))
        {
            if (IsInteriorRing(ringElement))
            {
                continue;
            }

            var ring = ReadLinearRing(ringElement);
            if (ring.Count < 3)
            {
                continue;
            }

            sink.Add(new CityGmlBoundarySurface
            {
                Id = ringIndex == 0 ? baseId : $"{baseId}-{ringIndex}",
                SurfaceType = surfaceType,
                Discipline = discipline,
                Attributes = attributes,
                Ring = ring
            });
            ringIndex++;
        }
    }

    private static bool IsInteriorRing(XElement ring)
    {
        // A LinearRing nested under a gml:interior is a hole; skip it.
        for (var parent = ring.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent.Name.LocalName == "interior")
            {
                return true;
            }
            if (parent.Name.LocalName == "exterior" || parent.Name.LocalName == "Polygon")
            {
                return false;
            }
        }
        return false;
    }

    private static List<CityGmlVertex> ReadLinearRing(XElement ring)
    {
        var vertices = new List<CityGmlVertex>();
        foreach (var child in ring.Elements())
        {
            switch (child.Name.LocalName)
            {
                case "posList":
                    var dim = ParseInt(child.Attribute("srsDimension")?.Value) ?? 3;
                    AppendPosList(child.Value, dim, vertices);
                    break;
                case "pos":
                    AppendPos(child.Value, vertices);
                    break;
            }
        }
        return vertices;
    }

    private static void AppendPosList(string? text, int dimension, List<CityGmlVertex> sink)
    {
        if (string.IsNullOrWhiteSpace(text) || dimension < 2)
        {
            return;
        }

        var tokens = text.Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        for (var i = 0; i + dimension - 1 < tokens.Length; i += dimension)
        {
            if (!TryParseDouble(tokens[i], out var x) || !TryParseDouble(tokens[i + 1], out var y))
            {
                continue;
            }
            if (!double.IsFinite(x) || !double.IsFinite(y))
            {
                throw new CityGmlFormatException(
                    SceneGenerationErrorCodes.ModelAssetInvalid,
                    "CityGML posList contains non-finite coordinates.");
            }
            var z = 0.0;
            if (dimension >= 3)
            {
                if (TryParseDouble(tokens[i + 2], out z) && !double.IsFinite(z))
                {
                    throw new CityGmlFormatException(
                        SceneGenerationErrorCodes.ModelAssetInvalid,
                        "CityGML posList contains non-finite elevation.");
                }
            }
            sink.Add(new CityGmlVertex(x, y, z));
        }
    }

    private static void AppendPos(string? text, List<CityGmlVertex> sink)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var tokens = text.Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length < 2
            || !TryParseDouble(tokens[0], out var x)
            || !TryParseDouble(tokens[1], out var y))
        {
            return;
        }
        if (!double.IsFinite(x) || !double.IsFinite(y))
        {
            throw new CityGmlFormatException(
                SceneGenerationErrorCodes.ModelAssetInvalid,
                "CityGML pos contains non-finite coordinates.");
        }
        var z = 0.0;
        if (tokens.Length >= 3)
        {
            if (TryParseDouble(tokens[2], out z) && !double.IsFinite(z))
            {
                throw new CityGmlFormatException(
                    SceneGenerationErrorCodes.ModelAssetInvalid,
                    "CityGML pos contains non-finite elevation.");
            }
        }
        sink.Add(new CityGmlVertex(x, y, z));
    }

    private static void ReadGenericAttribute(XElement element, Dictionary<string, string> sink)
    {
        var name = element.Attribute("name")?.Value;
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        // CityGML generic attributes carry their value either as a nested
        // <gen:value> element (1.0 style) or as direct text content (the common
        // gen:stringAttribute form). Prefer the nested value when present.
        var valueElement = element.Elements().FirstOrDefault(e => e.Name.LocalName == "value");
        var value = valueElement is not null ? Trim(valueElement.Value) : Trim(element.Value);
        if (!string.IsNullOrEmpty(value))
        {
            sink[name] = value;
        }
    }

    private static string MapDiscipline(string surfaceType) => surfaceType switch
    {
        "GroundSurface" => "Structural",
        "FloorSurface" => "Structural",
        "CeilingSurface" => "Structural",
        "OuterFloorSurface" => "Structural",
        "OuterCeilingSurface" => "Structural",
        _ => "Architectural"
    };

    private static bool IsBoundarySurfaceType(string localName) => localName switch
    {
        "WallSurface" => true,
        "RoofSurface" => true,
        "GroundSurface" => true,
        "ClosureSurface" => true,
        "OuterCeilingSurface" => true,
        "OuterFloorSurface" => true,
        "CeilingSurface" => true,
        "FloorSurface" => true,
        "InteriorWallSurface" => true,
        _ => false
    };

    private static string? GmlId(XElement element)
        => element.Attributes().FirstOrDefault(a => a.Name.LocalName == "id")?.Value;

    private static bool IsLatitudeFirst(string? srsName)
    {
        if (string.IsNullOrEmpty(srsName))
        {
            return false;
        }

        // EPSG geographic CRS (4326/4979) declare latitude-first axis order in
        // their authoritative definition; many CityGML producers honor that for
        // urn-form srsName. EPSG:4326 short form and projected CRS stay
        // longitude/easting-first.
        return srsName.Contains("EPSG::4326", StringComparison.OrdinalIgnoreCase)
            || srsName.Contains("EPSG::4979", StringComparison.OrdinalIgnoreCase)
            || srsName.Contains("EPSG:4979", StringComparison.OrdinalIgnoreCase);
    }

    // The XML parser has no synchronous cancellation, but it pulls its input in small reads.
    private sealed class CancellableReadStream(byte[] source, int length, CancellationToken cancellationToken)
        : MemoryStream(source, 0, length, writable: false)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return base.Read(buffer, offset, count);
        }
    }

    private static string Trim(string value) => value.Trim();

    private static int? ParseInt(string? text)
        => int.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    private static bool TryParseDouble(string token, out double value)
        => double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
}

public sealed class CityGmlFormatException : Exception
{
    public CityGmlFormatException(string code, string message)
        : base(message)
    {
        Code = code;
    }

    public CityGmlFormatException(string code, string message, Exception innerException)
        : base(message, innerException)
    {
        Code = code;
    }

    public string Code { get; }
}
