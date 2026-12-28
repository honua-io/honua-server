// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.SensorThings.Abstractions;
using Honua.Core.Features.SensorThings.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Queries.Filters;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.SensorThings;

internal sealed partial class PostgresObservationStore
{
    public SqlFragment TranslateFilter(string entitySet, FilterExpression expression)
    {
        var context = FilterTranslationContext.FromColumns([], "id", "location", 4326, GeometryType.GeometryCollection, entitySet, true);
        return new SensingFilterVisitor(PlanningSensingTables).Translate(expression, context);
    }

    public SqlFragment TranslateOrderExpression(string entitySet, FilterExpression expression)
    {
        if (expression is PropertyReference { PropertyName: "unitOfMeasurement" or "properties" or "parameters" or "observedArea" or "resultQuality" })
            throw new SensorThingsValidationException("$orderby requires a primitive property or expression.");
        var context = FilterTranslationContext.FromColumns([], "id", "location", 4326, GeometryType.GeometryCollection, entitySet, true);
        return new SensingFilterVisitor(PlanningSensingTables, expression is PropertyReference).Translate(expression, context);
    }

    // The shared Postgres visitor owns the full arithmetic/function/temporal/spatial
    // translation. This adapter only resolves sensing properties and associations.
    private sealed partial class SensingFilterVisitor(SensingTables tables, bool rawJsonProperties = false) : PostgresSqlFilterTranslator
    {
        private string _alias = "d";
        private int _scopeIndex;
        private readonly Dictionary<string, (string Set, string Alias, string Path)> _outerReferences = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _typedReferences = new(StringComparer.Ordinal);

        private (string Set, string Alias, string Path) Reference(PropertyReference property, FilterTranslationContext context) =>
            _outerReferences.TryGetValue(property.PropertyName, out var outer)
                ? outer : (context.ResourceName, _alias, property.PropertyName);

        private string ResolveReference(PropertyReference property, FilterTranslationContext context, bool rawJson = false)
        {
            var reference = Reference(property, context);
            return Resolve(reference.Set, reference.Path, reference.Alias, 0, rawJson);
        }

        protected override string TranslateProperty(PropertyReference property, FilterTranslationContext context)
        {
            if (_typedReferences.TryGetValue(property.PropertyName, out var typed)) return typed;
            if (!rawJsonProperties && IsInterval(property, context)) throw IntervalNeedsComparison();
            return ResolveReference(property, context);
        }

        private static string JsonScalar(string json, LiteralType? type) => type switch
        {
            LiteralType.Text => $"CASE WHEN jsonb_typeof({json})='string' THEN {json} #>> '{{}}' END",
            LiteralType.Boolean => $"CASE WHEN jsonb_typeof({json})='boolean' THEN ({json} #>> '{{}}')::boolean END",
            LiteralType.Date => JsonTemporalScalar(json, "date", @"^[0-9]{4}-[0-9]{2}-[0-9]{2}$"),
            LiteralType.DateTime => JsonTemporalScalar(json, "timestamptz", @"^[0-9]{4}-[0-9]{2}-[0-9]{2}[Tt ][0-9]{2}:[0-9]{2}(:[0-9]{2}(\.[0-9]+)?)?([Zz]|[+-][0-9]{2}:?[0-9]{2})$"),
            _ => $"CASE WHEN jsonb_typeof({json})='number' THEN ({json} #>> '{{}}')::numeric END"
        };

        private static string JsonTemporalScalar(string json, string pgType, string isoPattern)
        {
            var text = $"{json} #>> '{{}}'";
            return $"CASE WHEN jsonb_typeof({json})='string' THEN CASE WHEN ({text}) ~ '{isoPattern}' AND pg_input_is_valid({text}, '{pgType}') THEN ({text})::{pgType} END END";
        }

        private string Resolve(string set, string name, string alias, int depth, bool rawResult = false)
        {
            if (depth > SensorThingsRelationships.MaxRelationshipDepth) throw new SensorThingsValidationException("Navigation filter exceeds maximum depth.");
            if (name is "id" or "@iot.id") return alias + ".id";
            if (IntervalBoundSql(set, name, alias) is { } bound) return bound;
            if (set == "Datastreams" && name is "phenomenonTime" or "resultTime")
            {
                var start = name == "phenomenonTime" ? "o.phenomenon_time" : "o.result_time";
                var end = name == "phenomenonTime" ? "COALESCE(o.phenomenon_time_end,o.phenomenon_time)" : "o.result_time";
                return $"(SELECT (to_jsonb(min({start})) #>> '{{}}') || '/' || (to_jsonb(max({end})) #>> '{{}}') FROM {tables.EntityTable("Observations")} o WHERE o.datastream_reference_id={alias}.id)";
            }
            if (set == "Datastreams" && name == "observedArea")
                return GeoJsonGeometrySql($"(({EntityJsonSql(tables, set, alias)}) -> 'computed_observed_area')");
            var column = Columns(set).FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (column is not null)
            {
                var sql = alias + "." + column.Column;
                if (rawResult && column.Type == NpgsqlDbType.Jsonb) return $"NULLIF({sql},'null'::jsonb)";
                if (column.Type == NpgsqlDbType.Jsonb && column.Name is not ("location" or "feature" or "observedArea")) return rawJsonProperties ? $"NULLIF({sql},'null'::jsonb)" : JsonScalar(sql, null);
                if (column.Name is "location" or "feature" or "observedArea")
                {
                    if (rawJsonProperties && column.Name is "location" or "feature")
                    {
                        return sql + "::text";
                    }
                    return GeoJsonGeometrySql(sql, column.Name is "location" or "feature" ? alias + ".encoding_type" : null);
                }
                return sql;
            }
            var jsonParts = name.Split('/');
            var jsonColumn = jsonParts.Length > 1 ? Columns(set).FirstOrDefault(column => column.Type == NpgsqlDbType.Jsonb && column.Name.Equals(jsonParts[0], StringComparison.OrdinalIgnoreCase)) : null;
            if (jsonColumn is not null)
            {
                var parts = jsonParts;
                if (parts.Any(p => p.Length == 0)) throw new SensorThingsValidationException("Invalid JSON property path.");
                var root = set == "Datastreams" && jsonColumn.Name == "observedArea"
                    ? $"(({EntityJsonSql(tables, set, alias)}) -> 'computed_observed_area')"
                    : alias + "." + jsonColumn.Column;
                var json = root + " #> ARRAY[" + string.Join(",", parts.Skip(1).Select(p => "'" + p.Replace("'", "''", StringComparison.Ordinal) + "'")) + "]";
                return rawResult || rawJsonProperties ? $"NULLIF({json},'null'::jsonb)" : JsonScalar(json, null);
            }
            var slash = name.IndexOf('/', StringComparison.Ordinal);
            if (slash < 0) throw new SensorThingsValidationException($"Unknown property '{name}' on {set}.");
            var navigation = name[..slash];
            if (!SensorThingsRelationships.For(set).TryGetValue(navigation, out var relationship)) throw new SensorThingsValidationException("Unknown navigation filter.");
            var targetAlias = "n" + depth.ToString(CultureInfo.InvariantCulture);
            var expression = Resolve(relationship.Target, name[(slash + 1)..], targetAlias, depth + 1, rawResult);
            var foreign = ForeignKeys(set).FirstOrDefault(f => f.Navigation == navigation);
            if (foreign.Column is not null)
            {
                var reference = set == "Observations" ? navigation == "Datastream" ? "datastream_reference_id" : "feature_of_interest_reference_id" : foreign.Column;
                return $"(SELECT {expression} FROM {tables.EntityTable(relationship.Target)} {targetAlias} WHERE {targetAlias}.id={alias}.{reference})";
            }
            throw new SensorThingsValidationException("Collection navigation must occur inside a predicate.");
        }

        private static IEnumerable<PropertyReference> Properties(FilterExpression expression, int depth = 0)
        {
            if (depth > MaxExpressionDepth) throw new SensorThingsValidationException("Filter expression exceeds the maximum depth.");
            if (expression is PropertyReference property) { yield return property; yield break; }
            var children = expression switch
            {
                BinaryExpression binary => new[] { binary.Left, binary.Right },
                UnaryExpression unary => new[] { unary.Operand },
                FunctionCall function => function.Arguments,
                SpatialPredicate spatial => new[] { spatial.Left, spatial.Right },
                SpatialDistancePredicate distance => new[] { distance.Left, distance.Right, distance.Distance },
                TemporalPredicate temporal => new[] { temporal.Left, temporal.Right },
                ArrayPredicate array => new[] { array.Left, array.Right },
                ValueList list => list.Values,
                _ => Array.Empty<FilterExpression>()
            };
            foreach (var child in children) foreach (var reference in Properties(child, depth + 1)) yield return reference;
        }

        private string? WrapCollectionPredicate(FilterExpression expression, FilterTranslationContext context)
        {
            string? navigation = null;
            var sourceSet = context.ResourceName;
            var sourceAlias = _alias;
            foreach (var property in Properties(expression))
            {
                var reference = _outerReferences.TryGetValue(property.PropertyName, out var outer)
                    ? outer : (Set: context.ResourceName, Alias: _alias, Path: property.PropertyName);
                var parts = reference.Path.Split('/');
                var set = reference.Set;
                foreach (var part in parts.Take(parts.Length - 1))
                {
                    if (!SensorThingsRelationships.For(set).TryGetValue(part, out var relation)) break;
                    if (relation.Many) { navigation = parts[0]; sourceSet = reference.Set; sourceAlias = reference.Alias; break; }
                    set = relation.Target;
                }
                if (navigation is not null) break;
            }
            if (navigation is null) return null;
            var target = SensorThingsRelationships.For(sourceSet)[navigation].Target;
            var prefix = navigation + "/";
            var outerAlias = _alias;
            var innerAlias = "q" + (++_scopeIndex).ToString(CultureInfo.InvariantCulture);
            var predicate = RelationshipPredicate(tables, sourceSet, navigation, innerAlias, sourceAlias + ".id");
            var rewritten = Rewrite(expression, property =>
            {
                var reference = _outerReferences.TryGetValue(property.PropertyName, out var outer)
                    ? outer : (Set: context.ResourceName, Alias: outerAlias, Path: property.PropertyName);
                if (reference.Set == sourceSet && reference.Alias == sourceAlias && reference.Path.StartsWith(prefix, StringComparison.Ordinal))
                    return new PropertyReference(reference.Path[prefix.Length..]);
                if (_outerReferences.ContainsKey(property.PropertyName)) return property;
                var symbol = "__sta_outer_" + _outerReferences.Count.ToString(CultureInfo.InvariantCulture);
                _outerReferences[symbol] = (context.ResourceName, outerAlias, property.PropertyName);
                return new PropertyReference(symbol);
            });
            _alias = innerAlias;
            try
            {
                var innerContext = FilterTranslationContext.FromColumns([], "id", "location", 4326, GeometryType.GeometryCollection, target, true);
                return $"EXISTS (SELECT 1 FROM {tables.EntityTable(target)} {innerAlias} WHERE {predicate} AND ({TranslateExpression(rewritten, innerContext)}))";
            }
            finally { _alias = outerAlias; }
        }

        private static FilterExpression Rewrite(FilterExpression expression, Func<PropertyReference, PropertyReference> property) => expression switch
        {
            PropertyReference reference => property(reference),
            BinaryExpression binary => binary with { Left = Rewrite(binary.Left, property), Right = Rewrite(binary.Right, property) },
            UnaryExpression unary => unary with { Operand = Rewrite(unary.Operand, property) },
            FunctionCall function => function with { Arguments = function.Arguments.Select(argument => Rewrite(argument, property)).ToArray() },
            SpatialPredicate spatial => spatial with { Left = Rewrite(spatial.Left, property), Right = Rewrite(spatial.Right, property) },
            SpatialDistancePredicate distance => distance with { Left = Rewrite(distance.Left, property), Right = Rewrite(distance.Right, property), Distance = Rewrite(distance.Distance, property) },
            TemporalPredicate temporal => temporal with { Left = Rewrite(temporal.Left, property), Right = Rewrite(temporal.Right, property) },
            ArrayPredicate array => array with { Left = Rewrite(array.Left, property), Right = Rewrite(array.Right, property) },
            ValueList list => list with { Values = list.Values.Select(value => Rewrite(value, property)).ToArray() },
            _ => expression
        };

        private static bool IsJsonProperty(string set, string path)
        {
            var slash = path.IndexOf('/', StringComparison.Ordinal);
            if (slash > 0 && SensorThingsRelationships.For(set).TryGetValue(path[..slash], out var relation)) return IsJsonProperty(relation.Target, path[(slash + 1)..]);
            var root = slash < 0 ? path : path[..slash];
            return Columns(set).Any(column => column.Type == NpgsqlDbType.Jsonb && column.Name.Equals(root, StringComparison.OrdinalIgnoreCase));
        }

        private static EntityColumn? LeafColumn(string set, string path)
        {
            var column = Columns(set).FirstOrDefault(column => column.Name.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (column is not null) return column;
            var slash = path.IndexOf('/', StringComparison.Ordinal);
            return slash > 0 && SensorThingsRelationships.For(set).TryGetValue(path[..slash], out var relation)
                ? LeafColumn(relation.Target, path[(slash + 1)..]) : null;
        }

        protected override string TranslateUnary(UnaryExpression unary, FilterTranslationContext context)
        {
            if (unary.Operator is UnaryOperator.IsNull or UnaryOperator.IsNotNull && WrapCollectionPredicate(unary, context) is { } collection) return collection;
            if (unary.Operator is UnaryOperator.IsNull or UnaryOperator.IsNotNull && unary.Operand is PropertyReference property
                && IsJsonProperty(Reference(property, context).Set, Reference(property, context).Path))
            {
                var value = ResolveReference(property, context, true);
                return $"({value}) IS {(unary.Operator == UnaryOperator.IsNotNull ? "NOT " : string.Empty)}NULL";
            }
            if (unary.Operator is UnaryOperator.IsNull or UnaryOperator.IsNotNull && unary.Operand is PropertyReference interval && IsInterval(interval, context))
                return $"({IntervalPresenceSql(interval, context)}) IS {(unary.Operator == UnaryOperator.IsNotNull ? "NOT " : string.Empty)}NULL";
            return base.TranslateUnary(unary, context);
        }

        protected override string TranslateBinary(BinaryExpression binary, FilterTranslationContext context)
        {
            if (binary.Operator is not (BinaryOperator.And or BinaryOperator.Or or BinaryOperator.Add or BinaryOperator.Subtract or BinaryOperator.Multiply or BinaryOperator.Divide or BinaryOperator.Modulo or BinaryOperator.Div or BinaryOperator.Power)
                && WrapCollectionPredicate(binary, context) is { } collection) return collection;
            if (IsInterval(binary.Left, context) || IsInterval(binary.Right, context)) return TranslateIntervalComparison(binary, context);
            if (binary.Left is PropertyReference left && binary.Right is PropertyReference right
                && binary.Operator is BinaryOperator.Equal or BinaryOperator.NotEqual or BinaryOperator.LessThan or BinaryOperator.LessThanOrEqual or BinaryOperator.GreaterThan or BinaryOperator.GreaterThanOrEqual
                && (IsJsonProperty(Reference(left, context).Set, Reference(left, context).Path)
                    || IsJsonProperty(Reference(right, context).Set, Reference(right, context).Path)))
            {
                string JsonOperand(PropertyReference operand)
                {
                    var reference = Reference(operand, context);
                    return IsJsonProperty(reference.Set, reference.Path)
                        ? ResolveReference(operand, context, true)
                        : $"to_jsonb({ResolveReference(operand, context)})";
                }
                var leftJson = JsonOperand(left);
                var rightJson = JsonOperand(right);
                var op = binary.Operator switch { BinaryOperator.Equal => "IS NOT DISTINCT FROM", BinaryOperator.NotEqual => "IS DISTINCT FROM", BinaryOperator.LessThan => "<", BinaryOperator.LessThanOrEqual => "<=", BinaryOperator.GreaterThan => ">", _ => ">=" };
                return binary.Operator is BinaryOperator.Equal or BinaryOperator.NotEqual
                    ? $"({leftJson} {op} {rightJson})"
                    : $"(jsonb_typeof({leftJson})=jsonb_typeof({rightJson}) AND {leftJson} {op} {rightJson})";
            }
            var property = binary.Left as PropertyReference ?? binary.Right as PropertyReference;
            var literal = binary.Right as Literal ?? binary.Left as Literal;
            if (property is not null && literal is not null)
            {
                var literalCtx = new BinaryLiteralContext(property, literal, context);
                binary = ValidateAndCoerceBinaryLiteral(binary, literalCtx);
                if (TryTranslateJsonScalarLiteral(binary, literalCtx) is { } jsonComparison)
                {
                    return jsonComparison;
                }
            }
            return base.TranslateBinary(binary, context);
        }

        private readonly record struct BinaryLiteralContext(PropertyReference Property, Literal Literal, FilterTranslationContext Translation);

        private BinaryExpression ValidateAndCoerceBinaryLiteral(BinaryExpression binary, BinaryLiteralContext ctx)
        {
            var reference = Reference(ctx.Property, ctx.Translation);
            var column = LeafColumn(reference.Set, reference.Path);
            if (column?.Type == NpgsqlDbType.TimestampTz && ctx.Literal.Type != LiteralType.Null)
            {
                if (ctx.Literal.Value is string text)
                {
                    if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var instant))
                        throw new SensorThingsValidationException("Time filter requires an ISO 8601 instant.");
                    binary = binary.Left is Literal ? binary with { Left = new Literal(instant, LiteralType.DateTime) } : binary with { Right = new Literal(instant, LiteralType.DateTime) };
                }
                else if (ctx.Literal.Type != LiteralType.DateTime)
                {
                    throw new SensorThingsValidationException("Time filter requires an ISO 8601 instant.");
                }
            }

            if (column?.Type == NpgsqlDbType.Text && ctx.Literal.Type != LiteralType.Text && ctx.Literal.Type != LiteralType.Null)
                throw new SensorThingsValidationException("Text property comparisons require a quoted string.");
            var leafPath = reference.Path.LastIndexOf('/') is var slashIndex and >= 0 ? reference.Path[(slashIndex + 1)..] : reference.Path;
            if (leafPath is "id" or "@iot.id" && ctx.Literal.Type != LiteralType.Number && ctx.Literal.Type != LiteralType.Null)
                throw new SensorThingsValidationException("Identifier comparisons require an integer.");
            return binary;
        }

        private string? TryTranslateJsonScalarLiteral(BinaryExpression binary, BinaryLiteralContext ctx)
        {
            var reference = Reference(ctx.Property, ctx.Translation);
            if (!IsJsonProperty(reference.Set, reference.Path)
                || ctx.Literal.Type is not (LiteralType.Text or LiteralType.Boolean or LiteralType.Date or LiteralType.DateTime))
                return null;

            var json = ResolveReference(ctx.Property, ctx.Translation, true);
            // Observation.result is typed as Any in STA 1.0/1.1; ets-sta10 filters numeric results
            // against string literals (e.g. "result gt '3'"), so project scalar results as text.
            var result = ctx.Literal.Type == LiteralType.Text
                && reference.Set == "Observations"
                && reference.Path.Equals("result", StringComparison.OrdinalIgnoreCase)
                ? $"CASE WHEN jsonb_typeof({json}) IN ('string','number','boolean') THEN {json} #>> '{{}}' END"
                : JsonScalar(json, ctx.Literal.Type);
            var bound = TranslateExpression(ctx.Literal, ctx.Translation);
            var op = binary.Operator switch
            {
                BinaryOperator.Equal => "=",
                BinaryOperator.NotEqual => "<>",
                BinaryOperator.LessThan => "<",
                BinaryOperator.LessThanOrEqual => "<=",
                BinaryOperator.GreaterThan => ">",
                BinaryOperator.GreaterThanOrEqual => ">=",
                _ => throw new SensorThingsValidationException("Invalid result comparison.")
            };
            return binary.Left is PropertyReference ? $"({result} {op} {bound})" : $"({bound} {op} {result})";
        }

        protected override string TranslateFunction(FunctionCall function, FilterTranslationContext context)
        {
            var name = function.FunctionName.ToLowerInvariant();
            if (name is "contains" or "startswith" or "endswith" or "st_intersects" or "st_contains" or "st_within" or "st_equals" or "st_disjoint" or "st_touches" or "st_crosses" or "st_overlaps" or "st_relate"
                && WrapCollectionPredicate(function, context) is { } collection) return collection;
            if (name is "lower" or "upper" or "length" or "char_length" or "position" or "substring" or "substr" or "trim" or "ltrim" or "rtrim" or "concat" or "replace")
            {
                function = function with
                {
                    Arguments = function.Arguments.Select((argument, index) =>
                    name is "substring" or "substr" && index > 0 ? argument : Rewrite(argument, property =>
                    {
                        var reference = Reference(property, context);
                        if (!IsJsonProperty(reference.Set, reference.Path)) return property;
                        var symbol = "__sta_typed_" + _typedReferences.Count.ToString(CultureInfo.InvariantCulture);
                        _typedReferences[symbol] = JsonScalar(ResolveReference(property, context, true), LiteralType.Text);
                        return new PropertyReference(symbol);
                    })).ToArray()
                };
            }
            return base.TranslateFunction(function, context);
        }

        // Intentional divergence from the OData endpoint, whose geo.intersects follows great circles: map clients
        // send their view as a rectangle and expect every entity between its corner coordinates.
        protected override string TranslateSpatial(SpatialPredicate spatial, FilterTranslationContext context)
        {
            if (WrapCollectionPredicate(spatial, context) is { } collection) return collection;
            return spatial.Operator == SpatialOperator.Intersects
                ? $"ST_Intersects({TranslateMapGeometry(spatial.Left, context)}, {TranslateMapGeometry(spatial.Right, context)})"
                : base.TranslateSpatial(spatial, context);
        }

        // A map view that passes the 180th meridian has longitudes beyond it. Stored longitudes do not.
        private string TranslateMapGeometry(FilterExpression expression, FilterTranslationContext context)
        {
            var geometry = TranslateGeometryExpression(expression, context);
            return expression is GeometryLiteral ? $"ST_WrapX(ST_WrapX({geometry}, 180, -360), -180, 360)" : geometry;
        }

        protected override string TranslateSpatialDistance(SpatialDistancePredicate spatial, FilterTranslationContext context) =>
            WrapCollectionPredicate(spatial, context) ?? base.TranslateSpatialDistance(spatial, context);

        private static bool IsSpatialProperty(string set, string path)
        {
            var slash = path.IndexOf('/', StringComparison.Ordinal);
            if (slash > 0 && SensorThingsRelationships.For(set).TryGetValue(path[..slash], out var relation)) return IsSpatialProperty(relation.Target, path[(slash + 1)..]);
            return path is "location" or "feature" or "observedArea";
        }

        protected override string TranslateGeometryExpression(FilterExpression expression, FilterTranslationContext context)
        {
            if (expression is not PropertyReference property) return base.TranslateGeometryExpression(expression, context);
            var reference = Reference(property, context);
            if (!IsSpatialProperty(reference.Set, reference.Path)) throw new SensorThingsValidationException("Spatial operations require a geometry property.");
            return ResolveReference(property, context);
        }

        protected override string TranslateGeographyExpression(FilterExpression expression, FilterTranslationContext context) =>
            expression is PropertyReference ? $"({TranslateGeometryExpression(expression, context)})::geography" : base.TranslateGeographyExpression(expression, context);
    }
}
