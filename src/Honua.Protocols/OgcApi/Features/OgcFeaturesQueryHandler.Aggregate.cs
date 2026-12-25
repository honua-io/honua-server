// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Figures;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Api.Features.Models;
using Honua.Protocols.Ogc.Api.Features.Services;
using Honua.Protocols.Ogc.Common;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.Ogc.Api.Features;

// Figures share the filter, bbox and datetime of the items query string, so one request answers a
// dashboard over the same features a map shows.
internal sealed partial class OgcFeaturesQueryHandler
{
    private sealed record RequestedFigure(string Name, string? Kind, AggregateFigureParse Parse);

    private sealed record AggregateTarget(LayerValidationHelpers.MetadataV2ValidationResult Collection, int LayerId, FeatureFigureLimits Limits);

    private sealed record AggregatePlan(AggregateTarget Target, FeatureQuery Query, IReadOnlyList<RequestedFigure> Figures);

    public async Task<IResult> HandleAggregateAsync(string collectionId, HttpContext context, CancellationToken cancellationToken)
    {
        var (target, targetError) = await ResolveAggregateTargetAsync(collectionId, context, cancellationToken).ConfigureAwait(false);
        if (targetError is not null)
        {
            return targetError;
        }

        var (figures, bodyError) = await ReadFiguresAsync(context, target!.Limits, cancellationToken).ConfigureAwait(false);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var resource = target.Collection.Resource!;
        var (query, queryError) = await BuildAggregateQueryAsync(context, resource, cancellationToken).ConfigureAwait(false);
        if (queryError is not null)
        {
            return queryError;
        }

        var plan = new AggregatePlan(target, query!.Value, figures!);
        var outcomes = await RunFiguresAsync(context, plan, cancellationToken).ConfigureAwait(false);
        return Results.Json(
            new AggregateResponse { Figures = ComposeResults(collectionId, figures!, outcomes) },
            AggregateJsonContext.Default.AggregateResponse,
            contentType: MediaTypes.Json);
    }

    private static FeatureFigureLimits FigureLimits(HttpContext context)
    {
        var limits = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value.Analytics;
        return new FeatureFigureLimits(limits.MaxAggregateFigures, limits.MaxAggregateGroups, limits.MaxAggregateHistogramBins);
    }

    private static async Task<(AggregateTarget? Target, IResult? Error)> ResolveAggregateTargetAsync(
        string collectionId,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var collection = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
            context,
            collectionId,
            requiredProtocol: OgcFeaturesProtocolName,
            preferExactPublicationId: true,
            preferAdvertisedCollectionId: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!collection.IsValid)
        {
            return (null, collection.ErrorResult!);
        }

        if (collection.Snapshot!.ResolveStorageLayerId(collection.Publication!, collection.Resource) is not { } layerId)
        {
            return (null, StandardErrorHelpers.CreateNotFound(context, $"Collection '{collectionId}' has no storage binding."));
        }

        var callerSchema = await CallerVisibleSchema.HideMaskedFieldsAsync(context, collection.Resource!, cancellationToken)
            .ConfigureAwait(false);
        return OgcFeaturesUtilities.ValidateAggregateQueryParameters(context.Request, callerSchema) is { } parameterError
            ? (null, StandardErrorHelpers.CreateBadRequest(context, parameterError.Value ?? "Invalid query parameters."))
            : (new AggregateTarget(collection, layerId, FigureLimits(context)), null);
    }

    private async Task<IReadOnlyList<FeatureFigureOutcome>> RunFiguresAsync(
        HttpContext context,
        AggregatePlan plan,
        CancellationToken cancellationToken)
    {
        var (collection, layerId, limits) = plan.Target;
        using var layerScope = LayerDefinitionFilterScope.Push(collection.Publication);
        var reader = await ResolveReaderAsync(
            collection.Snapshot!, collection.Service, collection.Resource!, collection.Publication!, layerId,
            FeatureProviderReadOperation.Statistics, cancellationToken).ConfigureAwait(false);
        var callerSchema = await CallerVisibleSchema.HideMaskedFieldsAsync(context, collection.Resource!, cancellationToken)
            .ConfigureAwait(false);
        var requests = plan.Figures.Select(figure => figure.Parse.Request).OfType<FeatureFigureRequest>().ToArray();
        return await new FeatureFigureBatch(new FeatureFigureSource(reader, layerId, plan.Query), callerSchema, limits)
            .RunAsync(requests, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(IReadOnlyList<RequestedFigure>? Figures, IResult? Error)> ReadFiguresAsync(
        HttpContext context,
        FeatureFigureLimits limits,
        CancellationToken cancellationToken)
    {
        var (specs, readError) = await ReadFigureSpecsAsync(context, cancellationToken).ConfigureAwait(false);
        if (readError is not null)
        {
            return (null, readError);
        }

        if (RejectFigureList(specs!, limits) is { } listError)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, listError));
        }

        return (specs!.Select(pair => new RequestedFigure(pair.Key, pair.Value?.Kind, AggregateFigureWire.ToRequest(pair.Key, pair.Value)))
            .ToArray(), null);
    }

    private static async Task<(Dictionary<string, AggregateFigureSpec?>? Specs, IResult? Error)> ReadFigureSpecsAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!context.Request.HasJsonContentType())
        {
            return (null, StandardErrorHelpers.CreateUnsupportedMediaType(context, "The aggregate request body must be JSON."));
        }

        try
        {
            var body = await context.Request.ReadFromJsonAsync(
                AggregateJsonContext.Default.AggregateRequest, cancellationToken).ConfigureAwait(false);
            return (body?.Figures ?? [], null);
        }
        catch (JsonException)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, "The aggregate request body is not valid JSON."));
        }
    }

    private static string? RejectFigureList(Dictionary<string, AggregateFigureSpec?> specs, FeatureFigureLimits limits)
    {
        if (specs.Count == 0)
        {
            return "figures must name at least one figure.";
        }

        if (specs.Count > limits.MaxFigures)
        {
            return $"An aggregate request takes at most {limits.MaxFigures} figures.";
        }

        return specs.Keys.All(AggregateFigureWire.IsValidFigureName)
            ? null
            : "Figure names are 1 to 64 letters, digits, '_', '-' or '.'.";
    }

    private async Task<(FeatureQuery? Query, IResult? Error)> BuildAggregateQueryAsync(
        HttpContext context,
        MetadataV2Object resource,
        CancellationToken cancellationToken)
    {
        var converted = await _queryParameterAdapter.ConvertAsync(
            new OgcFeaturesQueryParameters
            {
                Request = context.Request,
                Filter = QueryValue(context, "filter"),
                Bbox = QueryValue(context, "bbox"),
                Datetime = QueryValue(context, "datetime"),
            },
            resource,
            cancellationToken).ConfigureAwait(false);
        if (!converted.IsSuccess || converted.Query is not { } unified)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, converted.ErrorMessage ?? "Invalid query parameters."));
        }

        var optimized = _queryProcessor.OptimizeQuery(unified, resource);
        var validation = _queryProcessor.ValidateQuery(optimized, resource);
        return validation.IsValid
            ? (WithoutUndatedRows(_queryProcessor.ToFeatureQuery(optimized, resource)), null)
            : (null, StandardErrorHelpers.CreateBadRequest(context, validation.ErrorMessage ?? "Invalid query parameters."));
    }

    // Items must include features without a date; figures describe the selected time only.
    private static FeatureQuery WithoutUndatedRows(FeatureQuery query)
        => query.TemporalFilter is { } dated
            ? query with { TemporalFilter = dated with { IncludeUndated = false } }
            : query;

    private static string? QueryValue(HttpContext context, string name)
        => context.Request.Query.TryGetValue(name, out var value) ? value.ToString() : null;

    private Dictionary<string, AggregateFigureResult> ComposeResults(
        string collectionId,
        IReadOnlyList<RequestedFigure> figures,
        IReadOnlyList<FeatureFigureOutcome> outcomes)
    {
        var outcomesByName = outcomes.ToDictionary(outcome => outcome.Name, StringComparer.Ordinal);
        foreach (var failed in outcomes.OfType<FailedFigureOutcome>().Where(failed => failed.Cause is not null))
        {
            OgcFeaturesLog.AggregateFigureFailed(_logger, collectionId, failed.Name, failed.Cause!);
        }

        return figures.ToDictionary(
            figure => figure.Name,
            figure => figure.Parse.Request is null
                ? AggregateFigureWire.InvalidFigure(figure.Kind, figure.Parse.Error!)
                : AggregateFigureWire.ToResult(outcomesByName[figure.Name]),
            StringComparer.Ordinal);
    }
}
