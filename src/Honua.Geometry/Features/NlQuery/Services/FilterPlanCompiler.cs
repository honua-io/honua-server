// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.NlQuery.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Geometries;
using Honua.Core.Queries.Filters;

namespace Honua.Core.Features.NlQuery.Services;

public static class FilterPlanCompiler
{
    private const int DefaultSrid = SpatialConstants.DefaultSrid;

    private static readonly HashSet<string> AllowedComparisonOperators = new(StringComparer.OrdinalIgnoreCase)
    {
        "eq", "neq", "lt", "lte", "gt", "gte", "like", "in"
    };

    private static readonly HashSet<string> AllowedSpatialOperators = new(StringComparer.OrdinalIgnoreCase)
    {
        "intersects", "within", "contains", "dwithin"
    };

    private static readonly HashSet<string> AllowedTemporalOperators = new(StringComparer.OrdinalIgnoreCase)
    {
        "before", "after", "during"
    };

    public static FilterPlanCompileResult Compile(FilterPlan plan, MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(resource);

        if (plan.Clauses.Length == 0)
        {
            return FilterPlanCompileResult.Failure("Filter plan contains no clauses.");
        }

        try
        {
            EnsureClauseStructure(plan.Clauses);
            var expression = CompileClauses(plan.Combinator, plan.Clauses, resource);
            FilterParserGuard.EnsureExpressionTree(expression);
            return FilterPlanCompileResult.Success(expression);
        }
        catch (FilterPlanCompilationException ex)
        {
            return FilterPlanCompileResult.Failure(ex.Message);
        }
        catch (ArgumentException ex)
        {
            return FilterPlanCompileResult.Failure(ex.Message);
        }
    }

    public static string? DescribeStructureFailure(FilterPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        try
        {
            EnsureClauseStructure(plan.Clauses);
            return null;
        }
        catch (Exception ex) when (ex is FilterPlanCompilationException or ArgumentException)
        {
            return ex.Message;
        }
    }

    private static FilterExpression CompileClauses(
        FilterPlanCombinator combinator,
        FilterPlanClause[] clauses,
        MetadataV2Object resource)
    {
        if (clauses.Length == 0)
        {
            throw new FilterPlanCompilationException("Empty clause list.");
        }

        var compiled = CompileClause(clauses[0], resource);

        for (var i = 1; i < clauses.Length; i++)
        {
            var right = CompileClause(clauses[i], resource);
            var op = combinator == FilterPlanCombinator.And ? BinaryOperator.And : BinaryOperator.Or;
            compiled = new BinaryExpression(compiled, op, right);
        }

        return compiled;
    }

    private static void EnsureClauseStructure(FilterPlanClause[]? clauses)
    {
        var totalClauses = 0;
        EnsureClauseStructure(clauses, depth: 1, ref totalClauses);
    }

    private static void EnsureClauseStructure(FilterPlanClause[]? clauses, int depth, ref int totalClauses)
    {
        if (clauses is null)
        {
            throw new FilterPlanCompilationException("Filter clause list is required.");
        }

        FilterParserGuard.EnsureExpressionDepth(depth);
        FilterParserGuard.EnsureLogicalOperandCount(clauses.Length);
        foreach (var clause in clauses)
        {
            if (clause is null || clause.Type is null)
            {
                throw new FilterPlanCompilationException("Filter clause type is required.");
            }

            totalClauses++;
            if (totalClauses > FilterParserGuard.MaxExpressionNodes)
            {
                throw new FilterPlanCompilationException(
                    $"Filter plan exceeds the maximum of {FilterParserGuard.MaxExpressionNodes} clauses.");
            }

            if (string.Equals(clause.Type, "nested", StringComparison.OrdinalIgnoreCase))
            {
                EnsureClauseStructure(clause.Nested?.Clauses ?? [], depth + 1, ref totalClauses);
            }
        }
    }

    private static FilterExpression CompileClause(FilterPlanClause clause, MetadataV2Object resource)
    {
        if (clause.Type is null)
        {
            throw new FilterPlanCompilationException("Filter clause type is required.");
        }

        return clause.Type.ToLowerInvariant() switch
        {
            "comparison" => CompileComparison(
                clause.Comparison ?? throw new FilterPlanCompilationException("Comparison clause data is missing."),
                resource),
            "spatial" => CompileSpatial(
                clause.Spatial ?? throw new FilterPlanCompilationException("Spatial clause data is missing."),
                resource),
            "temporal" => CompileTemporal(
                clause.Temporal ?? throw new FilterPlanCompilationException("Temporal clause data is missing."),
                resource),
            "nested" => CompileNested(
                clause.Nested ?? throw new FilterPlanCompilationException("Nested clause data is missing."),
                resource),
            _ => throw new FilterPlanCompilationException($"Unknown clause type: '{clause.Type}'.")
        };
    }

    private static BinaryExpression CompileComparison(ComparisonClause clause, MetadataV2Object resource)
    {
        if (!AllowedComparisonOperators.Contains(clause.Operator))
        {
            throw new FilterPlanCompilationException($"Unsupported comparison operator: '{clause.Operator}'.");
        }

        ValidatePropertyExists(clause.Property, resource);

        var property = new PropertyReference(clause.Property);

        if (string.Equals(clause.Operator, "in", StringComparison.OrdinalIgnoreCase))
        {
            var values = ParseInValues(clause.Value);
            return new BinaryExpression(property, BinaryOperator.In, values);
        }

        var op = MapComparisonOperator(clause.Operator);
        var literal = ParseLiteralValue(clause.Value);
        return new BinaryExpression(property, op, literal);
    }

    private static FilterExpression CompileSpatial(SpatialClause clause, MetadataV2Object resource)
    {
        if (!AllowedSpatialOperators.Contains(clause.Operator))
        {
            throw new FilterPlanCompilationException($"Unsupported spatial operator: '{clause.Operator}'.");
        }

        var geometryLiteral = ParseGeoJsonGeometry(clause.Geometry);
        var geometryField = resource.FindPrimaryGeometryField()
            ?? throw new FilterPlanCompilationException("Resource does not have a geometry field.");
        var propertyRef = new PropertyReference(geometryField.Name);

        var spatialOp = MapSpatialOperator(clause.Operator);

        if (string.Equals(clause.Operator, "dwithin", StringComparison.OrdinalIgnoreCase))
        {
            var distance = clause.Distance
                ?? throw new FilterPlanCompilationException("Distance is required for dwithin operator.");
            if (!double.IsFinite(distance) || distance < 0)
            {
                throw new FilterPlanCompilationException("Distance for dwithin operator must be a finite non-negative number.");
            }

            var distanceMeters = ConvertDistanceToMeters(distance, clause.DistanceUnit);
            if (!double.IsFinite(distanceMeters) || distanceMeters < 0)
            {
                throw new FilterPlanCompilationException("Converted dwithin distance overflows to a non-finite value.");
            }

            var distanceLiteral = new Literal(distanceMeters, LiteralType.Number);

            return new SpatialDistancePredicate(spatialOp, propertyRef, geometryLiteral, distanceLiteral)
            {
                DistanceInMeters = true
            };
        }

        return new SpatialPredicate(spatialOp, propertyRef, geometryLiteral);
    }

    private static TemporalPredicate CompileTemporal(TemporalClause clause, MetadataV2Object resource)
    {
        if (!AllowedTemporalOperators.Contains(clause.Operator))
        {
            throw new FilterPlanCompilationException($"Unsupported temporal operator: '{clause.Operator}'.");
        }

        var field = FindField(clause.Property, resource);
        if (field.Type is not MetadataV2FieldType.Date and not MetadataV2FieldType.DateTime
            and not MetadataV2FieldType.TimestampOffset)
        {
            throw new FilterPlanCompilationException(
                $"Temporal property '{clause.Property}' must be a date or datetime field.");
        }

        var property = new PropertyReference(clause.Property);
        var temporalOp = MapTemporalOperator(clause.Operator);

        switch (clause.Operator.ToLowerInvariant())
        {
            case "after":
                {
                    var start = ParseDateTimeLiteral(clause.Start, "start");
                    return new TemporalPredicate(temporalOp, property, start);
                }
            case "before":
                {
                    var end = ParseDateTimeLiteral(clause.End, "end");
                    return new TemporalPredicate(temporalOp, property, end);
                }
            case "during":
                {
                    var start = ParseDateTimeLiteral(clause.Start, "start");
                    var end = ParseDateTimeLiteral(clause.End, "end");
                    return new TemporalPredicate(temporalOp, property, new IntervalLiteral(start, end));
                }
            default:
                throw new FilterPlanCompilationException($"Unsupported temporal operator: '{clause.Operator}'.");
        }
    }

    private static FilterExpression CompileNested(NestedClause clause, MetadataV2Object resource)
    {
        if (clause.Clauses.Length == 0)
        {
            throw new FilterPlanCompilationException("Nested clause contains no sub-clauses.");
        }

        return CompileClauses(clause.Combinator, clause.Clauses, resource);
    }

    private static void ValidatePropertyExists(string propertyName, MetadataV2Object resource)
        => _ = FindField(propertyName, resource);

    private static MetadataV2Field FindField(string propertyName, MetadataV2Object resource)
    {
        if (string.IsNullOrWhiteSpace(propertyName))
        {
            throw new FilterPlanCompilationException("Property name cannot be empty.");
        }

        var field = resource.SchemaFields.FirstOrDefault(
            f => string.Equals(f.Name, propertyName, StringComparison.OrdinalIgnoreCase));
        if (field != null)
        {
            return field;
        }

        throw new FilterPlanCompilationException(
            $"Property '{propertyName}' does not exist in resource '{resource.Metadata.Name}'.");
    }

    private static BinaryOperator MapComparisonOperator(string op)
    {
        return op.ToLowerInvariant() switch
        {
            "eq" => BinaryOperator.Equal,
            "neq" => BinaryOperator.NotEqual,
            "lt" => BinaryOperator.LessThan,
            "lte" => BinaryOperator.LessThanOrEqual,
            "gt" => BinaryOperator.GreaterThan,
            "gte" => BinaryOperator.GreaterThanOrEqual,
            "like" => BinaryOperator.Like,
            _ => throw new FilterPlanCompilationException($"Unsupported comparison operator: '{op}'.")
        };
    }

    private static SpatialOperator MapSpatialOperator(string op)
    {
        return op.ToLowerInvariant() switch
        {
            "intersects" => SpatialOperator.Intersects,
            "within" => SpatialOperator.Within,
            "contains" => SpatialOperator.Contains,
            "dwithin" => SpatialOperator.DWithin,
            _ => throw new FilterPlanCompilationException($"Unsupported spatial operator: '{op}'.")
        };
    }

    private static TemporalOperator MapTemporalOperator(string op)
    {
        return op.ToLowerInvariant() switch
        {
            "before" => TemporalOperator.Before,
            "after" => TemporalOperator.After,
            "during" => TemporalOperator.During,
            _ => throw new FilterPlanCompilationException($"Unsupported temporal operator: '{op}'.")
        };
    }

    private static GeometryLiteral ParseGeoJsonGeometry(JsonElement? geometry)
    {
        if (!geometry.HasValue)
        {
            throw new FilterPlanCompilationException("Spatial clause geometry is null.");
        }

        var geoJson = geometry.Value.GetRawText();

        try
        {
            // Route through the shared geometry guard so that the same
            // MaxGeometryTextBytes / MaxGeometryVertices limits that protect
            // the CQL2 and OData filter parsers also apply to NL-query-derived
            // filter plans.  Direct GeoJsonReader usage would bypass the caps.
            var geom = FilterParserGeometryGuard.ParseGeoJsonGeometry(
                geoJson, "Spatial clause geometry");

            // GeoJSON without an explicit CRS defaults to WGS 84 (EPSG:4326) per RFC 7946.
            // The downstream filter translator handles ST_Transform to the layer's SRID.
            var srid = geom.SRID > 0 ? geom.SRID : DefaultSrid;
            var wkb = new GeometryWkbWriter().Write(geom);

            return new GeometryLiteral(wkb, srid, geoJson);
        }
        catch (FilterPlanCompilationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Broad catch is intentional: geoJson is untrusted NL-query input, and GeoJsonReader/WKB
            // writing can throw a variety of format/argument exceptions for malformed geometry. Wrap
            // it as a clean, reported FilterPlanCompilationException instead of leaking internals.
            throw new FilterPlanCompilationException($"Invalid GeoJSON geometry: {ex.Message}");
        }
    }

    private static Literal ParseLiteralValue(object? value)
    {
        if (value is null)
        {
            return new Literal(null, LiteralType.Null);
        }

        if (value is JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    {
                        var text = element.GetString();
                        if (text is not null)
                        {
                            FilterParserGuard.EnsureStringLiteralLength(text.Length, "FilterPlan");
                        }

                        return new Literal(text, LiteralType.Text);
                    }
                case JsonValueKind.Number:
                    {
                        if (element.TryGetInt64(out var intValue))
                        {
                            return new Literal(intValue, LiteralType.Number);
                        }

                        var num = element.GetDouble();
                        FilterParserGuard.EnsureFiniteNumber(num, "FilterPlan");
                        return new Literal(num, LiteralType.Number);
                    }
                case JsonValueKind.True:
                    return new Literal(true, LiteralType.Boolean);
                case JsonValueKind.False:
                    return new Literal(false, LiteralType.Boolean);
                case JsonValueKind.Null:
                    return new Literal(null, LiteralType.Null);
                default:
                    throw new FilterPlanCompilationException($"Unsupported JSON value kind: {element.ValueKind}.");
            }
        }

        switch (value)
        {
            case string s:
                FilterParserGuard.EnsureStringLiteralLength(s.Length, "FilterPlan");
                return new Literal(s, LiteralType.Text);
            case bool b:
                return new Literal(b, LiteralType.Boolean);
            case int i:
                return new Literal(i, LiteralType.Number);
            case long l:
                return new Literal(l, LiteralType.Number);
            case float f:
                FilterParserGuard.EnsureFiniteNumber(f, "FilterPlan");
                return new Literal((double)f, LiteralType.Number);
            case double d:
                FilterParserGuard.EnsureFiniteNumber(d, "FilterPlan");
                return new Literal(d, LiteralType.Number);
            default:
                {
                    var text = value.ToString();
                    if (text is not null)
                    {
                        FilterParserGuard.EnsureStringLiteralLength(text.Length, "FilterPlan");
                    }

                    return new Literal(text, LiteralType.Text);
                }
        }
    }

    private static ValueList ParseInValues(object? value)
    {
        if (value is null)
        {
            throw new FilterPlanCompilationException("IN operator requires a non-null value list.");
        }

        if (value is JsonElement element && element.ValueKind == JsonValueKind.Array)
        {
            var values = new List<FilterExpression>();
            foreach (var item in element.EnumerateArray())
            {
                values.Add(ParseLiteralValue(item));
                FilterParserGuard.EnsureInListSize(values.Count, "FilterPlan");
            }

            return new ValueList(values);
        }

        throw new FilterPlanCompilationException("IN operator value must be an array.");
    }

    private static Literal ParseDateTimeLiteral(string? value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new FilterPlanCompilationException($"Temporal clause '{paramName}' cannot be empty.");
        }

        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            return new Literal(dto, LiteralType.DateTime);
        }

        if (DateOnly.TryParse(value, CultureInfo.InvariantCulture, out _))
        {
            return new Literal(value, LiteralType.Date);
        }

        throw new FilterPlanCompilationException(
            $"Temporal clause '{paramName}' value '{value}' is not a valid ISO 8601 date/time.");
    }

    private static double ConvertDistanceToMeters(double distance, string? unit)
    {
        if (string.IsNullOrWhiteSpace(unit) || string.Equals(unit, "meters", StringComparison.OrdinalIgnoreCase)
                                             || string.Equals(unit, "m", StringComparison.OrdinalIgnoreCase))
        {
            return distance;
        }

        return unit.ToLowerInvariant() switch
        {
            "kilometers" or "km" => distance * SpatialConstants.KilometersToMeters,
            "miles" or "mi" => distance * SpatialConstants.MilesToMeters,
            "feet" or "ft" => distance * SpatialConstants.FeetToMeters,
            "yards" or "yd" => distance * SpatialConstants.YardsToMeters,
            _ => throw new FilterPlanCompilationException($"Unsupported distance unit: '{unit}'.")
        };
    }
}

internal sealed class FilterPlanCompilationException : Exception
{
    public FilterPlanCompilationException(string message) : base(message) { }
}
