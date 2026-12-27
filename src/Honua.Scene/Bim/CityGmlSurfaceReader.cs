// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml.Linq;

namespace Honua.Core.Features.Scene.Bim;

internal readonly record struct CityGmlSurfaceReadContext
{
    public required XElement BuildingRoot { get; init; }
    public int? TargetLod { get; init; }
    public required List<CityGmlBoundarySurface> Sink { get; init; }
}

internal static class CityGmlSurfaceReader
{
    private readonly record struct PolygonSurfaceMetadata
    {
        public required string Id { get; init; }
        public required string SurfaceType { get; init; }
        public required string Discipline { get; init; }
        public required Dictionary<string, string> Attributes { get; init; }
    }

    private readonly record struct SurfaceElementRequest(
        XElement Element,
        PolygonSurfaceMetadata Metadata,
        CityGmlSurfaceReadContext Context);

    internal static void ReadBoundarySurface(XElement element, CityGmlSurfaceReadContext context)
    {
        var metadata = new PolygonSurfaceMetadata
        {
            Id = CityGmlReader.GmlId(element) ?? $"{element.Name.LocalName}-{context.Sink.Count}",
            SurfaceType = element.Name.LocalName,
            Discipline = CityGmlReader.MapDiscipline(element.Name.LocalName),
            Attributes = CityGmlReader.ReadSurfaceAttributes(element),
        };
        var request = new SurfaceElementRequest(element, metadata, context);
        var isOpening = CityGmlReader.IsOpeningType(metadata.SurfaceType);
        var foundPolygons = isOpening
            ? TryReadOpeningPolygonSurfaces(request)
            : TryReadBoundaryPolygonSurfaces(request);
        if (foundPolygons)
        {
            return;
        }

        if (isOpening)
        {
            ReadOpeningFallbackRings(request);
        }
        else
        {
            ReadBoundaryFallbackRings(request);
        }
    }

    internal static void ReadHighestLodSolids(
        List<XElement> ownedElements,
        string buildingId,
        CityGmlSurfaceReadContext context)
    {
        var solidWrappers = ownedElements
            .Where(e => CityGmlReader.ParseLodFromElementName(e.Name.LocalName) is not null
                && e.Name.LocalName.EndsWith("Solid", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (solidWrappers.Count == 0)
        {
            return;
        }

        var highestLod = solidWrappers.Select(e => CityGmlReader.ParseLodFromElementName(e.Name.LocalName)).Max();
        var ringIndex = 0;
        foreach (var wrapper in solidWrappers.Where(w => CityGmlReader.ParseLodFromElementName(w.Name.LocalName) == highestLod))
        {
            ringIndex = AppendSolidRings(wrapper, buildingId, (ringIndex, context.Sink));
        }
    }

    private static bool TryReadOpeningPolygonSurfaces(SurfaceElementRequest request)
    {
        var candidatePolygons = request.Element.Descendants()
            .Where(e => e.Name.LocalName == "Polygon")
            .ToList();
        return TryReadFilteredPolygons(request, candidatePolygons);
    }

    private static bool TryReadBoundaryPolygonSurfaces(SurfaceElementRequest request)
    {
        var candidatePolygons = request.Element.Descendants()
            .Where(e => e.Name.LocalName == "Polygon" && !CityGmlReader.IsInsideOpening(e, request.Element))
            .ToList();
        return TryReadFilteredPolygons(request, candidatePolygons);
    }

    private static bool TryReadFilteredPolygons(SurfaceElementRequest request, List<XElement> candidatePolygons)
    {
        if (candidatePolygons.Count == 0)
        {
            return false;
        }

        var polygonLod = request.Context.TargetLod
            ?? CityGmlReader.SelectHighestLod(candidatePolygons, request.Context.BuildingRoot);
        var polygonIndex = 0;
        foreach (var polygon in candidatePolygons)
        {
            if (polygonLod is { } lod
                && CityGmlReader.GetElementLod(polygon, request.Context.BuildingRoot) is { } pLod
                && pLod != lod)
            {
                continue;
            }

            var id = polygonIndex == 0 ? request.Metadata.Id : $"{request.Metadata.Id}-{polygonIndex}";
            if (ReadPolygonSurface(polygon, request.Metadata with { Id = id }) is { } surface)
            {
                request.Context.Sink.Add(surface);
                polygonIndex++;
            }
        }

        return polygonIndex > 0;
    }

    private static void ReadOpeningFallbackRings(SurfaceElementRequest request)
    {
        var candidateRings = request.Element.Descendants()
            .Where(e => e.Name.LocalName == "LinearRing" && !CityGmlReader.IsInteriorRing(e))
            .ToList();
        AppendFilteredFallbackRings(request, candidateRings);
    }

    private static void ReadBoundaryFallbackRings(SurfaceElementRequest request)
    {
        var candidateRings = request.Element.Descendants()
            .Where(e => e.Name.LocalName == "LinearRing"
                && !CityGmlReader.IsInteriorRing(e)
                && !CityGmlReader.IsInsideOpening(e, request.Element))
            .ToList();
        AppendFilteredFallbackRings(request, candidateRings);
    }

    private static void AppendFilteredFallbackRings(SurfaceElementRequest request, List<XElement> candidateRings)
    {
        var effectiveLod = request.Context.TargetLod
            ?? CityGmlReader.SelectHighestLod(candidateRings, request.Context.BuildingRoot);
        var ringIndex = 0;
        foreach (var ringElement in candidateRings)
        {
            if (effectiveLod is { } lod
                && CityGmlReader.GetElementLod(ringElement, request.Context.BuildingRoot) is { } ringLod
                && ringLod != lod)
            {
                continue;
            }

            if (CityGmlReader.ReadLinearRing(ringElement) is { Count: >= 3 } ring)
            {
                request.Context.Sink.Add(new CityGmlBoundarySurface
                {
                    Id = ringIndex == 0 ? request.Metadata.Id : $"{request.Metadata.Id}-{ringIndex}",
                    SurfaceType = request.Metadata.SurfaceType,
                    Discipline = request.Metadata.Discipline,
                    Attributes = request.Metadata.Attributes,
                    Ring = ring
                });
                ringIndex++;
            }
        }
    }

    private static CityGmlBoundarySurface? ReadPolygonSurface(XElement polygon, PolygonSurfaceMetadata metadata)
    {
        var exteriorRingElement = polygon.Elements()
            .Where(e => e.Name.LocalName == "exterior")
            .SelectMany(e => e.Descendants())
            .FirstOrDefault(e => e.Name.LocalName == "LinearRing");
        if (exteriorRingElement is null || CityGmlReader.ReadLinearRing(exteriorRingElement) is not { Count: >= 3 } exterior)
        {
            return null;
        }

        var interiorRings = new List<IReadOnlyList<CityGmlVertex>>();
        foreach (var interiorElement in polygon.Elements().Where(e => e.Name.LocalName == "interior"))
        {
            foreach (var ringElement in interiorElement.Descendants().Where(e => e.Name.LocalName == "LinearRing"))
            {
                if (CityGmlReader.ReadLinearRing(ringElement) is { Count: >= 3 } hole)
                {
                    interiorRings.Add(hole);
                }
            }
        }

        return new CityGmlBoundarySurface
        {
            Id = metadata.Id,
            SurfaceType = metadata.SurfaceType,
            Discipline = metadata.Discipline,
            Attributes = metadata.Attributes,
            Ring = exterior,
            InteriorRings = interiorRings
        };
    }

    private static int AppendSolidRings(
        XElement wrapper,
        string buildingId,
        (int Index, List<CityGmlBoundarySurface> Sink) state)
    {
        var updated = AppendSolidPolygonSurfaces(wrapper, buildingId, state);
        return updated > state.Index
            ? updated
            : AppendSolidFallbackRings(wrapper, buildingId, state);
    }

    private static int AppendSolidPolygonSurfaces(
        XElement wrapper,
        string buildingId,
        (int Index, List<CityGmlBoundarySurface> Sink) state)
    {
        var ringIndex = state.Index;
        foreach (var polygon in wrapper.Descendants().Where(e => e.Name.LocalName == "Polygon"))
        {
            var id = ringIndex == 0 ? $"{buildingId}-solid" : $"{buildingId}-solid-{ringIndex}";
            var solidMeta = new PolygonSurfaceMetadata
            {
                Id = id,
                SurfaceType = "SolidSurface",
                Discipline = "Architectural",
                Attributes = new Dictionary<string, string>(StringComparer.Ordinal),
            };
            if (ReadPolygonSurface(polygon, solidMeta) is { } surface)
            {
                state.Sink.Add(surface);
                ringIndex++;
            }
        }

        return ringIndex;
    }

    private static int AppendSolidFallbackRings(
        XElement wrapper,
        string buildingId,
        (int Index, List<CityGmlBoundarySurface> Sink) state)
    {
        var ringIndex = state.Index;
        foreach (var ringElement in wrapper.Descendants()
                     .Where(e => e.Name.LocalName == "LinearRing" && !CityGmlReader.IsInteriorRing(e)))
        {
            if (CityGmlReader.ReadLinearRing(ringElement) is { Count: >= 3 } ring)
            {
                state.Sink.Add(new CityGmlBoundarySurface
                {
                    Id = ringIndex == 0 ? $"{buildingId}-solid" : $"{buildingId}-solid-{ringIndex}",
                    SurfaceType = "SolidSurface",
                    Discipline = "Architectural",
                    Ring = ring
                });
                ringIndex++;
            }
        }

        return ringIndex;
    }
}
