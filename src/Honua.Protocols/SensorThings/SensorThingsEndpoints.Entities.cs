// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Honua.Core.Features.SensorThings.Abstractions;
using Honua.Core.Features.SensorThings.Domain;
using Honua.Core.Serialization;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Protocols.SensorThings.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Honua.ServiceDefaults;

namespace Honua.Protocols.SensorThings;

internal static partial class SensorThingsEndpoints
{
    internal const int MaxExpandedEntities = 2_000;

    internal const int MaxExpansionQueries = 256;

    private sealed record Resource(string Set, long? Id, string? ParentSet = null, long? ParentId = null, string? Navigation = null, string? Property = null, bool Raw = false, bool Reference = false);

    private static void MapCoreEntityEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapSensorThingsIngestEndpoints();
        ConfigureCoreWrite(endpoints.MapPost("/sta/v1.1/Things", HandleCoreWrite), endpoints);
        ConfigureCoreWrite(endpoints.MapPost("/sta/v1.1/Locations", HandleCoreWrite), endpoints);
        ConfigureCoreWrite(endpoints.MapPost("/sta/v1.1/HistoricalLocations", HandleCoreWrite), endpoints);
        ConfigureCoreWrite(endpoints.MapPost("/sta/v1.1/Sensors", HandleCoreWrite), endpoints);
        ConfigureCoreWrite(endpoints.MapPost("/sta/v1.1/ObservedProperties", HandleCoreWrite), endpoints);
        ConfigureCoreWrite(endpoints.MapPost("/sta/v1.1/FeaturesOfInterest", HandleCoreWrite), endpoints);
        ConfigureCoreWrite(endpoints.MapPatch("/sta/v1.1/Things({id:long})", HandleCoreWrite), endpoints);
        ConfigureCoreWrite(endpoints.MapDelete("/sta/v1.1/Things({id:long})", HandleCoreWrite), endpoints);
        ConfigureCoreWrite(endpoints.MapPatch("/sta/v1.1/Locations({id:long})", HandleCoreWrite), endpoints);
        ConfigureCoreWrite(endpoints.MapDelete("/sta/v1.1/Locations({id:long})", HandleCoreWrite), endpoints);
        ConfigureCoreWrite(endpoints.MapPatch("/sta/v1.1/HistoricalLocations({id:long})", HandleCoreWrite), endpoints);
        ConfigureCoreWrite(endpoints.MapDelete("/sta/v1.1/HistoricalLocations({id:long})", HandleCoreWrite), endpoints);
        ConfigureCoreWrite(endpoints.MapPatch("/sta/v1.1/Datastreams({id:long})", HandleCoreWrite), endpoints);
        ConfigureCoreWrite(endpoints.MapDelete("/sta/v1.1/Datastreams({id:long})", HandleCoreWrite), endpoints);
        ConfigureCoreWrite(endpoints.MapPatch("/sta/v1.1/Sensors({id:long})", HandleCoreWrite), endpoints);
        ConfigureCoreWrite(endpoints.MapDelete("/sta/v1.1/Sensors({id:long})", HandleCoreWrite), endpoints);
        ConfigureCoreWrite(endpoints.MapPatch("/sta/v1.1/ObservedProperties({id:long})", HandleCoreWrite), endpoints);
        ConfigureCoreWrite(endpoints.MapDelete("/sta/v1.1/ObservedProperties({id:long})", HandleCoreWrite), endpoints);
        ConfigureCoreWrite(endpoints.MapPatch("/sta/v1.1/Observations({id:long})", HandleCoreWrite), endpoints);
        ConfigureCoreWrite(endpoints.MapDelete("/sta/v1.1/Observations({id:long})", HandleCoreWrite), endpoints);
        ConfigureCoreWrite(endpoints.MapPatch("/sta/v1.1/FeaturesOfInterest({id:long})", HandleCoreWrite), endpoints);
        ConfigureCoreWrite(endpoints.MapDelete("/sta/v1.1/FeaturesOfInterest({id:long})", HandleCoreWrite), endpoints);
        ConfigureCollection(endpoints.MapGet("/sta/v1.1/Locations", HandleCoreRead), "Locations");
        ConfigureById(endpoints.MapGet("/sta/v1.1/Locations({id:long})", HandleCoreRead), "Locations");
        ConfigureCollection(endpoints.MapGet("/sta/v1.1/HistoricalLocations", HandleCoreRead), "HistoricalLocations");
        ConfigureById(endpoints.MapGet("/sta/v1.1/HistoricalLocations({id:long})", HandleCoreRead), "HistoricalLocations");
        ConfigureCollection(endpoints.MapGet("/sta/v1.1/FeaturesOfInterest", HandleCoreRead), "FeaturesOfInterest");
        ConfigureById(endpoints.MapGet("/sta/v1.1/FeaturesOfInterest({id:long})", HandleCoreRead), "FeaturesOfInterest");
        ConfigureNavigation(endpoints.MapGet("/sta/v1.1/Things({id:long})/Locations", HandleCoreRead), "ThingsLocations");
        ConfigureNavigation(endpoints.MapGet("/sta/v1.1/Things({id:long})/HistoricalLocations", HandleCoreRead), "ThingsHistoricalLocations");
        ConfigureNavigation(endpoints.MapGet("/sta/v1.1/Locations({id:long})/Things", HandleCoreRead), "LocationsThings");
        ConfigureNavigation(endpoints.MapGet("/sta/v1.1/Locations({id:long})/HistoricalLocations", HandleCoreRead), "LocationsHistoricalLocations");
        ConfigureNavigation(endpoints.MapGet("/sta/v1.1/HistoricalLocations({id:long})/Thing", HandleCoreRead), "HistoricalLocationsThing");
        ConfigureNavigation(endpoints.MapGet("/sta/v1.1/HistoricalLocations({id:long})/Locations", HandleCoreRead), "HistoricalLocationsLocations");
        ConfigureNavigation(endpoints.MapGet("/sta/v1.1/Observations({id:long})/FeatureOfInterest", HandleCoreRead), "ObservationsFeatureOfInterest");
        ConfigureNavigation(endpoints.MapGet("/sta/v1.1/FeaturesOfInterest({id:long})/Observations", HandleCoreRead), "FeaturesOfInterestObservations");
        MapCatchAllEntityEndpoints(endpoints);
    }

    private static void MapCatchAllEntityEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/sta/v1.1/{**resourcePath}", HandleCoreRead)
            .AddEndpointFilter(EnforceReadAccessAsync)
            .WithTags("SensorThings").Produces(401).Produces(403);
        var writes = endpoints.MapMethods("/sta/v1.1/{**resourcePath}", ["POST", "PATCH", "DELETE", "PUT"], HandleCoreWrite)
            .WithTags("SensorThings").Produces(200).Produces(201).Produces(400).Produces(401).Produces(403).Produces(404).Produces(409);
        if (endpoints.ServiceProvider.GetRequiredService<IConfiguration>().GetValue<bool>(SensorThingsOptions.AllowAnonymousWritesDangerouslyPath))
            writes.AllowAnonymous();
        else
            writes.RequireAdminAuthorization();
    }

    private static void ConfigureCoreWrite(RouteHandlerBuilder route, IEndpointRouteBuilder endpoints)
    {
        route.WithTags("SensorThings").Produces(200).Produces(201).Produces(400).Produces(401).Produces(403).Produces(404).Produces(409);
        if (endpoints.ServiceProvider.GetRequiredService<IConfiguration>().GetValue<bool>(SensorThingsOptions.AllowAnonymousWritesDangerouslyPath)) route.AllowAnonymous();
        else route.RequireAdminAuthorization();
    }

    private readonly record struct PathShape(string Set, bool Collection);

    private static PathShape DescribePath(string? path)
    {
        var segments = (path ?? string.Empty)[BasePath.Length..].Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) throw new SensorThingsValidationException("An entity resource path is required.");
        var (set, id) = ParseEntitySegment(segments[0]);
        if (!SensorThingsRelationships.EntitySets.Contains(set)) throw new SensorThingsValidationException("Unknown sensing entity set.");
        var collection = id is null;
        var property = false;
        for (var index = 1; index < segments.Length; index++)
        {
            var segment = segments[index];
            if (segment is "$value" or "$ref") continue;
            if (property)
                continue;
            var (navigation, relatedId) = ParseEntitySegment(segment);
            if (!SensorThingsRelationships.For(set).TryGetValue(navigation, out var relationship))
            {
                property = true;
                collection = false;
                continue;
            }
            if (!relationship.Many && relatedId is not null) throw new SensorThingsValidationException("A singleton navigation property cannot carry an entity identifier.");
            set = relationship.Target;
            collection = relationship.Many && relatedId is null;
        }
        return new PathShape(set, collection);
    }

    private static async Task<Resource> ResolveResourceAsync(HttpContext context, ISensorThingsEntityStore store)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        EnsureNavigationDepth(path);
        var segments = path[BasePath.Length..].Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) throw new SensorThingsValidationException("An entity resource path is required.");
        var (set, id) = ParseEntitySegment(segments[0]);
        if (!SensorThingsRelationships.EntitySets.Contains(set)) throw new SensorThingsValidationException("Unknown sensing entity set.");
        var resource = new Resource(set, id);
        for (var index = 1; index < segments.Length; index++)
        {
            var segment = segments[index];
            if (segment is "$value" or "$ref")
            {
                if (index != segments.Length - 1) throw new SensorThingsValidationException("$value and $ref must terminate a resource path.");
                if (segment == "$value" && resource.Property is null) throw new SensorThingsValidationException("$value requires an entity property path.");
                if (segment == "$ref" && resource.Property is not null) throw new SensorThingsValidationException("$ref requires an entity or navigation resource.");
                resource = resource with { Raw = segment == "$value", Reference = segment == "$ref" }; continue;
            }
            if (resource.Id is null) throw new SensorThingsValidationException("A navigation or property path requires an entity identifier.");
            if (resource.Property is { } propertyPath)
            {
                resource = resource with { Property = propertyPath + "/" + segment };
                continue;
            }
            var (navigation, relatedId) = ParseEntitySegment(segment);
            if (!SensorThingsRelationships.For(resource.Set).TryGetValue(navigation, out var relationship))
            {
                resource = resource with { Property = segment }; continue;
            }
            if (!relationship.Many && relatedId is not null) throw new SensorThingsValidationException("A singleton navigation property cannot carry an entity identifier.");
            if (await store.GetEntityAsync(resource.Set, resource.Id.Value, context.RequestAborted).ConfigureAwait(false) is null) throw new ResourceNotFoundException();
            var parentSet = resource.Set; var parentId = resource.Id;
            resource = new Resource(relationship.Target, relatedId, parentSet, parentId, navigation);
            if (!relationship.Many)
            {
                var page = await store.QueryEntitiesAsync(relationship.Target, new(null, [], "id ASC", 0, 1, parentSet, parentId, navigation), context.RequestAborted).ConfigureAwait(false);
                if (page.Entities.Count == 0) throw new ResourceNotFoundException();
                resource = resource with { Id = page.Entities[0].GetProperty("@iot.id").GetInt64() };
            }
            else if (relatedId is { } target)
            {
                var page = await store.QueryEntitiesAsync(relationship.Target, new("d.id=@p0", [target], "id ASC", 0, 1, parentSet, parentId, navigation), context.RequestAborted).ConfigureAwait(false);
                if (page.Entities.Count == 0) throw new ResourceNotFoundException();
            }
        }
        return resource;
    }

    private static (string Set, long? Id) ParseEntitySegment(string segment)
    {
        var open = segment.IndexOf('(', StringComparison.Ordinal);
        if (open < 0) return (segment, null);
        if (!segment.EndsWith(')') || !long.TryParse(segment.AsSpan(open + 1, segment.Length - open - 2), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            throw new SensorThingsValidationException("Entity identifiers must be positive integers in parentheses.");
        return (segment[..open], id);
    }

    private static void EnsureNavigationDepth(string path)
    {
        if (path.Length < BasePath.Length) return;
        var segments = path[BasePath.Length..].Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return;
        var (set, _) = ParseEntitySegment(segments[0]);
        if (!SensorThingsRelationships.EntitySets.Contains(set)) return;
        var depth = 0;
        for (var index = 1; index < segments.Length; index++)
        {
            var segment = segments[index];
            if (segment is "$value" or "$ref") continue;
            var (navigation, _) = ParseEntitySegment(segment);
            if (!SensorThingsRelationships.For(set).TryGetValue(navigation, out var relationship)) return;
            depth++;
            if (depth > SensorThingsRelationships.MaxRelationshipDepth)
                throw new SensorThingsValidationException($"Navigation depth exceeds the maximum of {SensorThingsRelationships.MaxRelationshipDepth.ToString(CultureInfo.InvariantCulture)} levels.");
            set = relationship.Target;
        }
    }

    internal static async Task<IResult> HandleCoreRead(
        HttpContext context,
        [FromServices] ISensorThingsEntityStore store,
        [FromServices] StaFilterTranslator translator)
    {
        if (RequireReadAccess(context) is { } denied)
        {
            return denied;
        }

        try
        {
            EnsureNavigationDepth(context.Request.Path.Value ?? string.Empty);
            if (context.RequestServices.GetRequiredService<IConfiguration>().GetValue<bool>("SensorThings:ConformantProfile")
                && await store.CountUnresolvedFeaturesAsync(context.RequestAborted).ConfigureAwait(false) > 0)
                return StandardErrorHelpers.CreateServiceUnavailable(context, "The conformant sensing profile requires explicit reconciliation of legacy FeatureOfInterest associations.");
            // Reject a query the target cannot accept before the parent lookup, so a
            // missing Datastreams(999999)/Thing?$filter=... is 400 rather than 404.
            var shape = DescribePath(context.Request.Path.Value);
            if (shape.Collection) ValidateCollectionQuery(context.Request);
            else ValidateSingletonQuery(context.Request);
            var planResult = StaQueryPlan.Create(context.Request, StaEntitySchema.For(shape.Set), translator);
            if (!planResult.IsSuccess) return planResult.StatusCode == 501 ? StandardErrorHelpers.CreateNotImplemented(context, planResult.Error ?? "Unsupported query.") : StandardErrorHelpers.CreateBadRequest(context, planResult.Error ?? "Invalid query.");
            var resource = await ResolveResourceAsync(context, store).ConfigureAwait(false);
            if (resource.Id is null) ValidateCollectionQuery(context.Request);
            else ValidateSingletonQuery(context.Request);
            if (!string.Equals(resource.Set, shape.Set, StringComparison.Ordinal))
            {
                planResult = StaQueryPlan.Create(context.Request, StaEntitySchema.For(resource.Set), translator);
                if (!planResult.IsSuccess) return planResult.StatusCode == 501 ? StandardErrorHelpers.CreateNotImplemented(context, planResult.Error ?? "Unsupported query.") : StandardErrorHelpers.CreateBadRequest(context, planResult.Error ?? "Invalid query.");
            }
            var plan = planResult.Plan!;
            var budget = new ExpansionBudget();
            var shaping = new ShapingContext(context, store, budget);
            return resource.Id is { } id
                ? await HandleSingletonReadAsync(shaping, resource, (id, plan)).ConfigureAwait(false)
                : await HandleCollectionReadAsync(shaping, resource, plan).ConfigureAwait(false);
        }
        catch (ResourceNotFoundException) { return StandardErrorHelpers.CreateNotFound(context, "Sensing resource was not found."); }
        catch (UnsupportedQueryOptionException ex) { return StandardErrorHelpers.CreateNotImplemented(context, ex.Message); }
        catch (SensorThingsValidationException ex) { return StandardErrorHelpers.CreateBadRequest(context, ex.Message); }
    }

    private static async Task<IResult> HandleSingletonReadAsync(
        ShapingContext shaping,
        Resource resource,
        (long Id, StaQueryPlan Plan) target)
    {
        shaping.Budget.ChargeQuery();
        var entity = await shaping.Store.GetEntityAsync(resource.Set, target.Id, shaping.Http.RequestAborted).ConfigureAwait(false);
        if (entity is null) return StandardErrorHelpers.CreateNotFound(shaping.Http, "Sensing entity was not found.");
        var shaped = await ShapeEntityAsync(shaping, (resource.Set, entity.Value, target.Plan)).ConfigureAwait(false);
        if (resource.Property is { } property) return RenderEntityProperty(shaping.Http, shaped, (property, resource.Raw));
        if (resource.Reference) return JsonResponse(new JsonObject { ["@iot.selfLink"] = $"{StaBase(shaping.Http)}/{resource.Set}({target.Id.ToString(CultureInfo.InvariantCulture)})" });
        return JsonResponse(shaped);
    }

    private static IResult RenderEntityProperty(HttpContext context, JsonObject shaped, (string Property, bool Raw) request)
    {
        JsonNode? value = shaped;
        var members = request.Property.Split('/');
        foreach (var member in members)
        {
            if (value is null) return Results.NoContent();
            if (value is not JsonObject complex || !complex.TryGetPropertyValue(member, out value))
                return StandardErrorHelpers.CreateNotFound(context, "Entity property was not found.");
        }

        if (value is null)
        {
            return request.Raw ? Results.NoContent() : JsonResponse(new JsonObject { [members[^1]] = null });
        }

        return request.Raw
            ? Results.Text(value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : value.ToJsonString(), "text/plain")
            : JsonResponse(new JsonObject { [members[^1]] = value.DeepClone() });
    }

    private static async Task<IResult> HandleCollectionReadAsync(ShapingContext shaping, Resource resource, StaQueryPlan plan)
    {
        shaping.Budget.ChargeQuery();
        var page = await shaping.Store.QueryEntitiesAsync(resource.Set, new(plan.WhereSql, plan.WhereParameters, plan.OrderBySql, plan.Options.Skip, plan.Options.FetchTop,
            resource.ParentSet, resource.ParentId, resource.Navigation, plan.Options.Count,
            IncludeDerivedDatastreamIntervals(resource.Set, plan)), shaping.Http.RequestAborted).ConfigureAwait(false);
        var pageEntities = page.Entities.Take(plan.Options.Top).ToArray();
        var valueArray = new JsonArray();
        if (resource.Reference)
        {
            foreach (var entity in pageEntities)
            {
                valueArray.Add((JsonNode)new JsonObject { ["@iot.selfLink"] = $"{StaBase(shaping.Http)}/{resource.Set}({entity.GetProperty("@iot.id").GetInt64().ToString(CultureInfo.InvariantCulture)})" });
            }
        }
        else
        {
            var shapedEntities = await ShapeEntitiesAsync(shaping, new() { Set = resource.Set, Entities = pageEntities, Plan = plan, Depth = 0 }).ConfigureAwait(false);
            foreach (var shaped in shapedEntities) valueArray.Add((JsonNode)shaped);
        }

        var result = new JsonObject { ["value"] = valueArray };
        if (plan.Options.Count) result["@iot.count"] = page.Count;
        if (page.Entities.Count > plan.Options.Top && plan.Options.Top > 0 && plan.Options.NextSkip is { } skip) result["@iot.nextLink"] = Continuation(shaping.Http, skip);
        return JsonResponse(result);
    }

    private static void ValidateCollectionQuery(HttpRequest request)
    {
        foreach (var option in request.Query)
        {
            if (option.Key.StartsWith('$')) ValidateSupportedQueryOption(option);
        }
    }

    private static void ValidateSingletonQuery(HttpRequest request)
    {
        foreach (var option in request.Query)
        {
            if (!option.Key.StartsWith('$')) continue;
            ValidateSupportedQueryOption(option);
            if (option.Key is "$filter" or "$orderby" or "$top" or "$skip" or "$count")
                throw new SensorThingsValidationException($"{option.Key} requires a collection.");
        }
    }

    private static void ValidateSupportedQueryOption(KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues> option)
    {
        if (option.Key is not ("$select" or "$expand" or "$filter" or "$orderby" or "$top" or "$skip" or "$count"))
            throw new UnsupportedQueryOptionException($"Query option {option.Key} is not supported.");
        if (option.Key is "$top" or "$skip" && (!int.TryParse(option.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 0))
            throw new SensorThingsValidationException($"{option.Key} requires a non-negative integer no greater than {int.MaxValue}.");
        if (option.Key == "$count" && !bool.TryParse(option.Value, out _))
            throw new SensorThingsValidationException("$count requires true or false.");
    }

    private static void RequirePositiveEntityIds(JsonElement body)
    {
        if (!JsonElementHelpers.HasUniquePropertyNames(body))
        {
            throw new SensorThingsValidationException("JSON objects must not contain duplicate property names.");
        }

        ValidatePositiveEntityIds(body);
    }

    private static void ValidatePositiveEntityIds(JsonElement node)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in node.EnumerateObject())
                {
                    if (property.NameEquals("@iot.id"))
                    {
                        if (property.Value.ValueKind != JsonValueKind.Number
                            || !property.Value.TryGetInt64(out var id)
                            || id <= 0)
                        {
                            throw new SensorThingsValidationException("@iot.id must be a positive integer.");
                        }
                    }
                    else
                    {
                        ValidatePositiveEntityIds(property.Value);
                    }
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray())
                {
                    ValidatePositiveEntityIds(item);
                }

                break;
        }
    }

    private sealed class ExpansionBudget
    {
        private int _entitiesRemaining = MaxExpandedEntities;
        private int _queriesRemaining = MaxExpansionQueries;

        public int EntitiesRemaining => _entitiesRemaining;

        public void ChargeQuery()
        {
            if (_queriesRemaining <= 0)
            {
                throw new SensorThingsValidationException("$expand exceeds the maximum number of related queries.");
            }

            _queriesRemaining--;
        }

        public void ChargeEntities(int count)
        {
            if (count > _entitiesRemaining)
            {
                throw new SensorThingsValidationException("$expand exceeds the maximum number of related entities.");
            }

            _entitiesRemaining -= count;
        }
    }

    private static Dictionary<string, string?> ExpansionQuery(StaExpansion expansion) => new()
    {
        ["$top"] = expansion.Top.ToString(CultureInfo.InvariantCulture),
        ["$skip"] = expansion.Skip.ToString(CultureInfo.InvariantCulture),
        ["$select"] = expansion.Select,
        ["$expand"] = expansion.Expand,
        ["$filter"] = expansion.Filter,
        ["$orderby"] = expansion.OrderBy,
        ["$count"] = expansion.Count ? "true" : null
    };

    private static string Continuation(HttpContext context, int skip)
    {
        // System query options only. A credential such as access_token must not be copied.
        var query = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var option in context.Request.Query)
        {
            if (option.Key is not ("$select" or "$expand" or "$filter" or "$orderby" or "$top" or "$skip" or "$count")) continue;
            query[option.Key] = option.Value.ToString();
        }
        query["$skip"] = skip.ToString(CultureInfo.InvariantCulture);
        return QueryHelpers.AddQueryString($"{BaseUrlResolver.GetBaseUrl(context)}{context.Request.Path}", query);
    }

    internal static async Task<IResult> HandleCoreWrite(
        HttpContext context,
        [FromServices] ISensorThingsEntityStore store,
        [FromServices] ILogger<SensorThingsEndpointsLog> logger)
    {
        if (RequireWriteTenantIsolation(context) is { } denied)
        {
            return denied;
        }

        using var activity = HonuaTelemetry.ActivitySource.StartActivity("sensorthings.mutate", ActivityKind.Internal);
        try
        {
            var resource = await ResolveResourceAsync(context, store).ConfigureAwait(false);
            if (resource.Reference)
                return StandardErrorHelpers.CreateNotImplemented(context, "Reference mutation is not supported; use entity navigation bindings.");
            if (resource.Raw) throw new SensorThingsValidationException("Mutation requires an entity or navigation resource.");
            if (context.Request.Method == "PUT" || context.Request.ContentType?.StartsWith("application/json-patch+json", StringComparison.OrdinalIgnoreCase) == true)
                return StandardErrorHelpers.CreateNotImplemented(context, "PUT and JSON Patch are not supported; use application/json PATCH.");
            if (resource.Property is not null) throw new SensorThingsValidationException("Mutation requires an entity or navigation resource.");
            if (context.Request.Method == "DELETE")
            {
                if (resource.Id is null) throw new SensorThingsValidationException("DELETE requires an entity identifier.");
                return await store.DeleteEntityAsync(resource.Set, resource.Id.Value, context.RequestAborted).ConfigureAwait(false) ? Results.Ok() : StandardErrorHelpers.CreateNotFound(context, "Sensing entity was not found.");
            }
            if (!context.Request.HasJsonContentType()) return StandardErrorHelpers.CreateUnsupportedMediaType(context, "Entity mutation requires application/json.");
            using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);
            var body = document.RootElement;
            if (body.ValueKind != JsonValueKind.Object) throw new SensorThingsValidationException("An entity must be a JSON object.");
            RequirePositiveEntityIds(body);
            if (context.Request.Method == "POST" && resource.Set == "Observations" && resource.ParentSet is null
                && resource.Id is null && body.TryGetProperty("value", out var bulk))
            {
                if (bulk.ValueKind != JsonValueKind.Array) throw new SensorThingsValidationException("Bulk value must be an array.");
                if (bulk.GetArrayLength() is 0 or > 1000) throw new SensorThingsValidationException("Entity batch must contain between 1 and 1000 entities.");
                var ids = await store.CreateEntityBatchAsync("Observations", bulk.EnumerateArray().Select(e => e.Clone()).ToArray(), context.RequestAborted).ConfigureAwait(false);
                var result = new JsonObject { ["@iot.count"] = ids.Count, ["value"] = new JsonArray(ids.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()) };
                return JsonResponse(result, 201);
            }
            if (context.Request.Method == "PATCH")
            {
                if (resource.Id is null) throw new SensorThingsValidationException("PATCH requires an entity identifier.");
                if (!await store.PatchEntityAsync(resource.Set, resource.Id.Value, body, context.RequestAborted).ConfigureAwait(false))
                    return StandardErrorHelpers.CreateNotFound(context, "Sensing entity was not found.");
                CoreMutationLog.Completed(logger, context.Request.Method, resource.Set, resource.Id.Value);
                return await FormatMutationResponseAsync(context, store, new(resource.Set, resource.Id.Value, 200)).ConfigureAwait(false);
            }
            if (resource.Id is not null) throw new SensorThingsValidationException("POST requires an entity collection.");
            if (resource.ParentSet is not null) body = BindParentReference(resource, body);
            var id = await store.CreateEntityAsync(resource.Set, body, context.RequestAborted).ConfigureAwait(false);
            context.Response.Headers.Location = $"{StaBase(context)}/{resource.Set}({id.ToString(CultureInfo.InvariantCulture)})";
            CoreMutationLog.Completed(logger, context.Request.Method, resource.Set, id);
            return await FormatMutationResponseAsync(context, store, new(resource.Set, id, 201)).ConfigureAwait(false);
        }
        catch (ResourceNotFoundException) { return StandardErrorHelpers.CreateNotFound(context, "Sensing resource was not found."); }
        catch (JsonException) { return StandardErrorHelpers.CreateBadRequest(context, "Request body must be valid JSON."); }
        catch (SensorThingsConflictException ex) { return StandardErrorHelpers.CreateConflict(context, ex.Message); }
        catch (SensorThingsValidationException ex) { return StandardErrorHelpers.CreateBadRequest(context, ex.Message); }
    }

    private readonly record struct MutationTarget(string Set, long Id, int StatusCode);

    private static JsonElement BindParentReference(Resource resource, JsonElement body)
    {
        var inverse = SensorThingsRelationships.For(resource.Set).Single(r => r.Value.Target == resource.ParentSet);
        var nested = JsonNode.Parse(body.GetRawText())!.AsObject();
        var reference = new JsonObject { ["@iot.id"] = resource.ParentId };
        nested[inverse.Key] = inverse.Value.Many ? new JsonArray(reference) : reference;
        return JsonSerializer.SerializeToElement(nested, SensorThingsJsonContext.Default.JsonObject);
    }

    private static async Task<IResult> FormatMutationResponseAsync(HttpContext context, ISensorThingsEntityStore store, MutationTarget target)
    {
        var entity = await store.GetEntityAsync(target.Set, target.Id, context.RequestAborted).ConfigureAwait(false);
        if (entity is null) return Results.StatusCode(target.StatusCode);
        var translator = context.RequestServices.GetRequiredService<StaFilterTranslator>();
        var plan = StaQueryPlan.CreateFromOptions(new StaQueryOptions(), StaEntitySchema.For(target.Set), translator).Plan!;
        var shaped = await ShapeEntityAsync(new(context, store, new ExpansionBudget()), (target.Set, entity.Value, plan)).ConfigureAwait(false);
        return JsonResponse(shaped, target.StatusCode);
    }

    private static IResult JsonResponse(JsonNode value, int status = 200) => Results.Json(value, SensorThingsJsonContext.Default.JsonNode, statusCode: status);
    private sealed class ResourceNotFoundException : Exception;
    private sealed class UnsupportedQueryOptionException(string message) : Exception(message);
}

internal static partial class CoreMutationLog
{
    [LoggerMessage(EventId = 5110, Level = LogLevel.Information, Message = "SensorThings {Method} completed for {EntitySet}({EntityId}).")]
    public static partial void Completed(ILogger logger, string method, string entitySet, long entityId);
}
