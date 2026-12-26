// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Protocols.GeoServices.NAServer.Models;
using Honua.Routing.Features.Routing.Domain;

namespace Honua.Protocols.GeoServices.NAServer;

internal sealed record NAServerRouteOutput
{
    public required int OutSrid { get; init; }

    public bool IncludeRoutes { get; init; } = true;

    public bool IncludeDirections { get; init; }

    public NAServerLengthUnit DirectionsLengthUnit { get; init; } = NAServerLengthUnit.DefaultDirections;
}

internal static class NAServerResultMapping
{
    internal const string SingleRouteName = "Route 1";

    public static NAServerRouteSolveResponse MapRoute(RouteSolveResult result, NAServerRouteOutput output)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(output);

        var spatialReference = BuildSpatialReference(output.OutSrid);
        var messages = new List<NAServerMessage>();

        NAServerRouteFeatureSet routes;
        double[][][] paths = result.Solved ? GeoJsonToEsri.ToPaths(result.RouteGeometryGeoJson) : [];
        if (!result.Solved)
        {
            messages.Add(new NAServerMessage
            {
                Type = 50,
                Description = "No route could be solved between the supplied stops.",
            });
            routes = new NAServerRouteFeatureSet { GeometryType = "esriGeometryPolyline", SpatialReference = spatialReference };
        }
        else if (!output.IncludeRoutes)
        {
            routes = new NAServerRouteFeatureSet { GeometryType = "esriGeometryPolyline", SpatialReference = spatialReference };
        }
        else
        {
            routes = new NAServerRouteFeatureSet
            {
                GeometryType = "esriGeometryPolyline",
                SpatialReference = spatialReference,
                Features =
                [
                    new NAServerRouteFeature
                    {
                        Geometry = new NAServerPolylineGeometry
                        {
                            Paths = paths,
                            SpatialReference = spatialReference,
                        },
                        Attributes = new NAServerRouteAttributes
                        {
                            Name = SingleRouteName,
                            TotalLength = NAServerLengthUnit.NetworkDistance.FromMeters(result.TotalLengthMeters),
                            TotalTravelTime = result.TotalTimeMinutes,
                        },
                    },
                ],
            };
        }

        // The directions name the route they describe even when returnRoutes=false, so a client
        // that later pairs them with the route feature resolves the same single route.
        NAServerDirection[] directions = output.IncludeDirections
            && result.Solved
            && MapDirections(new DirectionsSource
            {
                Steps = result.Directions,
                RouteId = 1,
                RouteName = SingleRouteName,
                TotalLengthMeters = result.TotalLengthMeters,
                TotalTimeMinutes = result.TotalTimeMinutes,
                Paths = paths,
                SpatialReference = spatialReference,
                LengthUnit = output.DirectionsLengthUnit,
            }) is { } direction
            ? [direction]
            : [];

        return new NAServerRouteSolveResponse
        {
            Routes = routes,
            Directions = directions,
            Messages = messages.Count > 0 ? [.. messages] : null,
        };
    }

    public static NAServerServiceAreaResponse MapServiceArea(ServiceAreaSolveResult result, int outSrid)
    {
        ArgumentNullException.ThrowIfNull(result);

        var spatialReference = BuildSpatialReference(outSrid);
        var features = new List<NAServerSaPolygonFeature>(result.Polygons.Count);
        var objectId = 1;

        foreach (var polygon in result.Polygons)
        {
            var rings = GeoJsonToEsri.ToRings(polygon.GeometryGeoJson);
            features.Add(new NAServerSaPolygonFeature
            {
                Geometry = new NAServerPolygonGeometry
                {
                    Rings = rings,
                    SpatialReference = spatialReference,
                },
                Attributes = new NAServerSaPolygonAttributes
                {
                    ObjectId = objectId,
                    FacilityId = polygon.FacilityId,
                    Name = $"Facility {polygon.FacilityId} : {FormatBreak(polygon.FromBreak)} - {FormatBreak(polygon.ToBreak)}",
                    FromBreak = polygon.FromBreak,
                    ToBreak = polygon.ToBreak,
                },
            });
            objectId++;
        }

        NAServerMessage[]? messages = null;
        if (features.Count == 0)
        {
            messages =
            [
                new NAServerMessage
                {
                    Type = 50,
                    Description = "No service-area polygons could be generated for the supplied facilities and breaks.",
                },
            ];
        }

        return new NAServerServiceAreaResponse
        {
            SaPolygons = new NAServerSaPolygonsFeatureSet
            {
                GeometryType = "esriGeometryPolygon",
                SpatialReference = spatialReference,
                Features = [.. features],
            },
            Messages = messages,
        };
    }

    public static NAServerClosestFacilityResponse MapClosestFacility(
        ClosestFacilitySolveResult result,
        NAServerRouteOutput output)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(output);

        var spatialReference = BuildSpatialReference(output.OutSrid);
        var features = new List<NAServerCfRouteFeature>(result.Routes.Count);
        var directions = new List<NAServerDirection>();

        foreach (var route in result.Routes)
        {
            var paths = GeoJsonToEsri.ToPaths(route.RouteGeometryGeoJson);
            // GSR identifiers are 1-based; canonical ids are 0-based.
            var routeName = $"Incident {route.IncidentId + 1} - Facility {route.FacilityId + 1}";
            features.Add(new NAServerCfRouteFeature
            {
                Geometry = paths.Length > 0
                    ? new NAServerPolylineGeometry { Paths = paths, SpatialReference = spatialReference }
                    : null,
                Attributes = new NAServerCfRouteAttributes
                {
                    Name = routeName,
                    IncidentId = route.IncidentId + 1,
                    FacilityId = route.FacilityId + 1,
                    FacilityRank = route.Rank,
                    TotalLength = NAServerLengthUnit.NetworkDistance.FromMeters(route.TotalLengthMeters),
                    TotalTravelTime = route.TotalTimeMinutes,
                },
            });

            // One direction set per route, named after the route it describes, rather than
            // every route's steps merged into a single unnamed set.
            if (output.IncludeDirections
                && MapDirections(new DirectionsSource
                {
                    Steps = route.Directions,
                    RouteId = features.Count,
                    RouteName = routeName,
                    TotalLengthMeters = route.TotalLengthMeters,
                    TotalTimeMinutes = route.TotalTimeMinutes,
                    Paths = paths,
                    SpatialReference = spatialReference,
                    LengthUnit = output.DirectionsLengthUnit,
                }) is { } direction)
            {
                directions.Add(direction);
            }
        }

        NAServerMessage[]? messages = null;
        if (features.Count == 0)
        {
            messages =
            [
                new NAServerMessage
                {
                    Type = 50,
                    Description = "No closest facility could be solved for the supplied incidents and facilities.",
                },
            ];
        }

        return new NAServerClosestFacilityResponse
        {
            Routes = new NAServerCfRouteFeatureSet
            {
                GeometryType = "esriGeometryPolyline",
                SpatialReference = spatialReference,
                Features = [.. features],
            },
            Directions = [.. directions],
            Messages = messages,
        };
    }

    public static NAServerOdCostMatrixResponse MapOdCostMatrix(
        OdCostMatrixSolveResult result,
        OdLineOutputType outputType,
        int outSrid)
    {
        ArgumentNullException.ThrowIfNull(result);

        var spatialReference = BuildSpatialReference(outSrid);
        var features = new NAServerOdLineFeature[result.Lines.Count];
        for (var i = 0; i < result.Lines.Count; i++)
        {
            var line = result.Lines[i];
            NAServerPolylineGeometry? geometry = null;
            if (outputType == OdLineOutputType.StraightLines)
            {
                if (string.IsNullOrWhiteSpace(line.GeometryGeoJson))
                {
                    throw new InvalidOperationException(
                        "The routing provider declared OD straight-line support but returned a line without geometry.");
                }

                geometry = new NAServerPolylineGeometry
                {
                    Paths = GeoJsonToEsri.ToPaths(line.GeometryGeoJson),
                    SpatialReference = spatialReference,
                };
            }

            features[i] = new NAServerOdLineFeature
            {
                Geometry = geometry,
                Attributes = new NAServerOdLineAttributes
                {
                    // GSR identifiers are 1-based; canonical ids are 0-based.
                    OriginId = line.OriginId + 1,
                    DestinationId = line.DestinationId + 1,
                    DestinationRank = line.DestinationRank,
                    TotalTime = line.TotalCostMinutes,
                    TotalDistance = NAServerLengthUnit.NetworkDistance.FromMeters(line.TotalLengthMeters),
                },
            };
        }

        NAServerMessage[]? messages = null;
        if (features.Length == 0)
        {
            messages =
            [
                new NAServerMessage
                {
                    Type = 50,
                    Description = "No reachable origin/destination pairs were found for the supplied inputs.",
                },
            ];
        }

        return new NAServerOdCostMatrixResponse
        {
            OdLines = new NAServerOdLinesFeatureSet
            {
                GeometryType = outputType == OdLineOutputType.StraightLines ? "esriGeometryPolyline" : null,
                SpatialReference = outputType == OdLineOutputType.StraightLines
                    ? spatialReference
                    : null,
                Features = features,
            },
            Messages = messages,
        };
    }

    public static NAServerLocationAllocationResponse MapLocationAllocation(
        LocationAllocationSolveResult result,
        LocationAllocationSolveRequest? request = null,
        int outSrid = 4326)
    {
        ArgumentNullException.ThrowIfNull(result);

        var effectiveOutSrid = request?.OutSrid ?? outSrid;
        var spatialReference = BuildSpatialReference(effectiveOutSrid);

        // Sum allocated weight per chosen facility for the facility feature output.
        var weightByFacility = new Dictionary<int, double>();
        foreach (var allocation in result.Allocations.Where(allocation => allocation.AllocatedFacilityId >= 0))
        {
            weightByFacility.TryGetValue(allocation.AllocatedFacilityId, out var existing);
            weightByFacility[allocation.AllocatedFacilityId] = existing + allocation.Weight;
        }

        var facilityFeatures = new NAServerLaFacilityFeature[result.ChosenFacilityIds.Count];
        for (var i = 0; i < result.ChosenFacilityIds.Count; i++)
        {
            var facilityId = result.ChosenFacilityIds[i];
            weightByFacility.TryGetValue(facilityId, out var demandWeight);
            NAServerPointGeometry? facilityGeometry = null;
            if (request is not null && facilityId >= 0 && facilityId < request.Facilities.Count)
            {
                var coord = request.Facilities[facilityId];
                facilityGeometry = new NAServerPointGeometry { X = coord.Lon, Y = coord.Lat };
            }

            facilityFeatures[i] = new NAServerLaFacilityFeature
            {
                Geometry = facilityGeometry,
                Attributes = new NAServerLaFacilityAttributes
                {
                    FacilityId = facilityId + 1,
                    DemandWeight = demandWeight,
                },
            };
        }

        var demandFeatures = new NAServerLaDemandPointFeature[result.Allocations.Count];
        for (var i = 0; i < result.Allocations.Count; i++)
        {
            var allocation = result.Allocations[i];
            var allocated = allocation.AllocatedFacilityId >= 0;
            NAServerPointGeometry? demandGeometry = null;
            if (request is not null && allocation.DemandPointId >= 0 && allocation.DemandPointId < request.DemandPoints.Count)
            {
                var coord = request.DemandPoints[allocation.DemandPointId].Location;
                demandGeometry = new NAServerPointGeometry { X = coord.Lon, Y = coord.Lat };
            }

            demandFeatures[i] = new NAServerLaDemandPointFeature
            {
                Geometry = demandGeometry,
                Attributes = new NAServerLaDemandPointAttributes
                {
                    DemandOid = allocation.DemandPointId + 1,
                    FacilityId = allocated ? allocation.AllocatedFacilityId + 1 : 0,
                    Weight = allocation.Weight,
                    AllocatedTime = allocated ? allocation.ImpedanceMinutes : -1,
                },
            };
        }

        NAServerMessage[]? messages = null;
        if (facilityFeatures.Length == 0)
        {
            messages =
            [
                new NAServerMessage
                {
                    Type = 50,
                    Description = "No facilities could be chosen for the supplied candidates and demand points.",
                },
            ];
        }

        return new NAServerLocationAllocationResponse
        {
            Facilities = new NAServerLaFacilitiesFeatureSet
            {
                GeometryType = "esriGeometryPoint",
                SpatialReference = spatialReference,
                Features = facilityFeatures
            },
            DemandPoints = new NAServerLaDemandPointsFeatureSet
            {
                GeometryType = "esriGeometryPoint",
                SpatialReference = spatialReference,
                Features = demandFeatures
            },
            Messages = messages,
        };
    }

    private sealed record DirectionsSource
    {
        public required IReadOnlyList<RouteDirectionStep> Steps { get; init; }

        public required int RouteId { get; init; }

        public required string RouteName { get; init; }

        public required double TotalLengthMeters { get; init; }

        public required double TotalTimeMinutes { get; init; }

        public required double[][][] Paths { get; init; }

        public required NAServerSpatialReference SpatialReference { get; init; }

        public required NAServerLengthUnit LengthUnit { get; init; }
    }

    private static NAServerDirection? MapDirections(DirectionsSource source)
    {
        var steps = source.Steps;
        if (steps.Count == 0)
        {
            return null;
        }

        var features = new NAServerDirectionFeature[steps.Count];
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            features[i] = new NAServerDirectionFeature
            {
                Attributes = new NAServerDirectionAttributes
                {
                    Text = step.Text,
                    Length = source.LengthUnit.FromMeters(step.Length),
                    Time = step.Time,
                    ManeuverType = step.ManeuverType,
                },
            };
        }

        return new NAServerDirection
        {
            RouteId = source.RouteId,
            RouteName = source.RouteName,
            Summary = new NAServerDirectionSummary
            {
                TotalLength = source.LengthUnit.FromMeters(source.TotalLengthMeters),
                TotalTime = source.TotalTimeMinutes,
                TotalDriveTime = source.TotalTimeMinutes,
                LengthUnits = source.LengthUnit.WireName,
                Envelope = BuildEnvelope(source.Paths, source.SpatialReference),
            },
            Features = features,
        };
    }

    private static NAServerEnvelope? BuildEnvelope(double[][][] paths, NAServerSpatialReference spatialReference)
    {
        var xmin = double.PositiveInfinity;
        var ymin = double.PositiveInfinity;
        var xmax = double.NegativeInfinity;
        var ymax = double.NegativeInfinity;
        foreach (var vertex in paths.SelectMany(static path => path))
        {
            xmin = Math.Min(xmin, vertex[0]);
            ymin = Math.Min(ymin, vertex[1]);
            xmax = Math.Max(xmax, vertex[0]);
            ymax = Math.Max(ymax, vertex[1]);
        }

        return double.IsPositiveInfinity(xmin)
            ? null
            : new NAServerEnvelope { Xmin = xmin, Ymin = ymin, Xmax = xmax, Ymax = ymax, SpatialReference = spatialReference };
    }

    private static NAServerSpatialReference BuildSpatialReference(int srid)
        => new() { Wkid = srid, LatestWkid = srid };

    private static string FormatBreak(double value)
        => value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    private static class GeoJsonToEsri
    {
        public static double[][][] ToPaths(string? geoJson)
        {
            if (string.IsNullOrWhiteSpace(geoJson))
            {
                return [];
            }

            using var doc = ParseOrNull(geoJson);
            if (doc is null)
            {
                return [];
            }

            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeElement) ||
                typeElement.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("coordinates", out var coordinates))
            {
                return [];
            }

            var type = typeElement.GetString();
            return type switch
            {
                "LineString" => [ReadLine(coordinates)],
                "MultiLineString" => ReadLines(coordinates),
                _ => [],
            };
        }

        public static double[][][] ToRings(string? geoJson)
        {
            if (string.IsNullOrWhiteSpace(geoJson))
            {
                return [];
            }

            using var doc = ParseOrNull(geoJson);
            if (doc is null)
            {
                return [];
            }

            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeElement) ||
                typeElement.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("coordinates", out var coordinates))
            {
                return [];
            }

            var type = typeElement.GetString();
            return type switch
            {
                // Polygon coordinates: [ outerRing, hole, hole, ... ]
                "Polygon" => ReadPolygonRings(coordinates),
                // MultiPolygon coordinates: [ polygon, polygon, ... ] → flatten rings.
                "MultiPolygon" => ReadMultiPolygonRings(coordinates),
                _ => [],
            };
        }

        private static JsonDocument? ParseOrNull(string json)
        {
            try
            {
                return JsonDocument.Parse(json);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static double[][][] ReadLines(JsonElement arrayOfLines)
        {
            if (arrayOfLines.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var lines = new List<double[][]>(arrayOfLines.GetArrayLength());
            foreach (var line in arrayOfLines.EnumerateArray())
            {
                lines.Add(ReadLine(line));
            }

            return [.. lines];
        }

        private static double[][][] ReadMultiPolygonRings(JsonElement multiPolygon)
        {
            if (multiPolygon.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var rings = new List<double[][]>();
            foreach (var polygon in multiPolygon.EnumerateArray())
            {
                if (polygon.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                rings.AddRange(ReadPolygonRings(polygon));
            }

            return [.. rings];
        }

        // GeoJSON rings are reversed when their signed area disagrees with the GSR winding, which is clockwise for outer rings and the opposite of RFC 7946.
        private static double[][][] ReadPolygonRings(JsonElement polygon)
        {
            if (polygon.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var rings = new List<double[][]>(polygon.GetArrayLength());
            var ringIndex = 0;
            foreach (var ring in polygon.EnumerateArray())
            {
                // First ring is the exterior (clockwise for GSR); the rest are
                // holes (counter-clockwise for GSR).
                var wantClockwise = ringIndex == 0;
                rings.Add(NormalizeRingWinding(ReadLine(ring), wantClockwise));
                ringIndex++;
            }

            return [.. rings];
        }

        private static double[][] NormalizeRingWinding(double[][] ring, bool wantClockwise)
        {
            if (ring.Length < 4)
            {
                // Fewer than 4 positions cannot form a closed, oriented ring; leave
                // it untouched rather than guessing an orientation.
                return ring;
            }

            var signedArea = SignedArea(ring);
            var isClockwise = signedArea < 0;
            if (isClockwise == wantClockwise)
            {
                return ring;
            }

            Array.Reverse(ring);
            return ring;
        }

        private static double SignedArea(double[][] ring)
        {
            var area = 0.0;
            for (var i = 0; i < ring.Length - 1; i++)
            {
                var current = ring[i];
                var next = ring[i + 1];
                if (current.Length < 2 || next.Length < 2)
                {
                    continue;
                }

                area += (current[0] * next[1]) - (next[0] * current[1]);
            }

            return area / 2.0;
        }

        private static double[][] ReadLine(JsonElement line)
        {
            if (line.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var vertices = new List<double[]>(line.GetArrayLength());
            foreach (var coordinate in line.EnumerateArray())
            {
                if (coordinate.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                double? x = null;
                double? y = null;
                foreach (var ordinate in coordinate.EnumerateArray())
                {
                    if (ordinate.ValueKind != JsonValueKind.Number)
                    {
                        break;
                    }

                    if (x is null)
                    {
                        x = ordinate.GetDouble();
                    }
                    else
                    {
                        y = ordinate.GetDouble();
                        break;
                    }
                }

                if (x is { } xv && y is { } yv)
                {
                    vertices.Add([xv, yv]);
                }
            }

            return [.. vertices];
        }
    }
}
