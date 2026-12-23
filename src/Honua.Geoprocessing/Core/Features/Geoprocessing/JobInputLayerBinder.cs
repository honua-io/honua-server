// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Claims;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Geoprocessing.Execution;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Geoprocessing;

internal sealed record JobInputPlan(AnalysisPlan Plan, IReadOnlyList<JobInputLayer> NamedLayers);

// Decides which published layer each job input is read through. An input names one as "service/layer number"; a bare number is
// the storage layer number, which every layer of a dataset shares. Execution knows only what is recorded here.
internal sealed class JobInputLayerBinder(
    ILayerAccessAuthorizer layerAccessAuthorizer,
    IHttpContextAccessor httpContextAccessor,
    IServiceScopeFactory? serviceScopeFactory)
{
    public static bool IsLayerName(string? value) => TryParseName(value, out _, out _);

    // Replaces each named layer with its storage layer number, which is what validation and execution work with.
    public async Task<JobInputPlan> ResolveNamesAsync(
        AnalysisPlan plan,
        IProcessCatalog catalog,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        if (!plan.Steps.Any(step => NamedInputs(step, catalog).Any()))
        {
            return new JobInputPlan(plan, []);
        }

        var snapshot = await ReadCatalogAsync(cancellationToken).ConfigureAwait(false);
        var numbered = NumberedInputs(plan, catalog);
        var named = new Dictionary<int, JobInputLayer>();
        var steps = new List<AnalysisPlanStep>(plan.Steps.Count);
        foreach (var step in plan.Steps)
        {
            var inputs = new Dictionary<string, string>(step.Inputs, StringComparer.Ordinal);
            foreach (var (key, name) in NamedInputs(step, catalog))
            {
                var layer = await FindReadableLayerAsync(snapshot, name, principal, cancellationToken).ConfigureAwait(false)
                    ?? throw LayerNotReadable(principal, name, step.StepId);
                if ((named.TryGetValue(layer.StorageLayerId, out var other) && other != layer)
                    || (numbered.Contains(layer.StorageLayerId) && LayersDiffer(snapshot!, layer.StorageLayerId)))
                {
                    throw new GeoprocessingValidationException(
                        $"'{name}' and another input are layers of the same dataset. A job reads a dataset through one layer.");
                }

                named[layer.StorageLayerId] = layer;
                inputs[key] = layer.StorageLayerId.ToString(CultureInfo.InvariantCulture);
            }

            steps.Add(step with { Inputs = inputs });
        }

        return new JobInputPlan(plan with { Steps = steps }, [.. named.Values]);
    }

    // A request is identified by the layers it named, and a stored proposal keeps the names, so both use the plan as it was written.
    public static AnalysisPlan WithRequestedNames(AnalysisPlan plan, AnalysisPlan requested, IProcessCatalog catalog)
        => !requested.Steps.Any(step => NamedInputs(step, catalog).Any())
            ? plan
            : plan with
            {
                Steps = [.. plan.Steps.Zip(requested.Steps, (step, requestedStep) =>
                {
                    var inputs = new Dictionary<string, string>(step.Inputs, StringComparer.Ordinal);
                    foreach (var (key, name) in NamedInputs(requestedStep, catalog))
                    {
                        inputs[key] = name;
                    }

                    return step with { Inputs = inputs };
                })]
            };

    // The layers the submitter was admitted through, for the datasets whose layers show different rows.
    public async Task<IReadOnlyList<JobInputLayer>> ResolveGrantedLayersAsync(
        JobInputPlan input,
        IProcessCatalog catalog,
        ClaimsPrincipal principal,
        JobSecurityContext submitter,
        CancellationToken cancellationToken)
    {
        var named = input.NamedLayers.Select(static layer => layer.StorageLayerId).ToHashSet();
        var numbered = NumberedInputs(input.Plan, catalog);
        var enrichedFrom = EnrichmentDatasetsRead(input.Plan).ToHashSet();
        var namedAndEnrichedFrom = enrichedFrom.Where(named.Contains).ToArray();
        var unnamed = new JobSecurityScopeState(submitter).SubmitterIsAdministrator
            ? []
            : numbered.Union(enrichedFrom).Except(named).ToArray();
        if (unnamed.Length == 0 && namedAndEnrichedFrom.Length == 0)
        {
            return input.NamedLayers;
        }

        var snapshot = await ReadCatalogAsync(cancellationToken).ConfigureAwait(false);
        if (namedAndEnrichedFrom.Any(storageLayerId => snapshot is null || LayersDiffer(snapshot, storageLayerId)))
        {
            throw new GeoprocessingValidationException(
                "The enrichment dataset and a named input are layers of the same dataset. A job reads a dataset through one layer.");
        }

        List<JobInputLayer> layers = [.. input.NamedLayers];
        foreach (var storageLayerId in unnamed)
        {
            if (snapshot?.Index.ResourcesByStorageLayerId.GetValueOrDefault(storageLayerId) is { } resource
                && await FindGrantedLayerAsync(
                    snapshot, resource, principal, numbered.Contains(storageLayerId), cancellationToken).ConfigureAwait(false) is { } layer)
            {
                layers.Add(new JobInputLayer(storageLayerId, layer.Metadata.Id));
            }
        }

        return layers;
    }

    // A submitter can name a layer in place of a number, but an enrichment dataset only has its own id, so that id means the
    // primary layer.
    private async Task<MetadataV2Layer?> FindGrantedLayerAsync(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Object resource,
        ClaimsPrincipal principal,
        bool isNumberedInput,
        CancellationToken cancellationToken)
    {
        var views = LayersByRowsShown(snapshot, resource).ToArray();
        if (views.Length < 2)
        {
            return null;
        }

        var readable = new List<MetadataV2Layer[]>();
        foreach (var view in views)
        {
            var layers = await ReadableAsync(snapshot, resource, view, principal, cancellationToken).ConfigureAwait(false);
            if (layers.Length > 0)
            {
                readable.Add(layers);
            }
        }

        if (readable.Count < 2)
        {
            return readable.FirstOrDefault()?[0];
        }

        if (isNumberedInput)
        {
            throw new GeoprocessingValidationException(
                $"Dataset '{resource.Metadata.Id}' is published as layers with different filters, and this job does not say which "
                + "layer it reads. Name the layer as 'service/layer number'.");
        }

        var primaries = readable
            .Select(layers => layers.FirstOrDefault(layer => LayerReadSecurityTarget.IsPrimary(snapshot, layer)))
            .OfType<MetadataV2Layer>()
            .ToArray();
        return primaries is [var primary]
            ? primary
            : throw new GeoprocessingValidationException(
                $"The enrichment dataset '{resource.Metadata.Id}' is published as layers with different filters, and no single one of them is primary.");
    }

    private static IEnumerable<IEnumerable<MetadataV2Layer>> LayersByRowsShown(MetadataV2GraphSnapshot snapshot, MetadataV2Object resource)
        => snapshot.Index.PublicationsByResource[resource.Metadata.Id]
            .Where(snapshot.IsRoutable)
            .GroupBy(layer => LayerReadSecurityTarget.ViewOf(snapshot, resource, layer));

    private static bool LayersDiffer(MetadataV2GraphSnapshot snapshot, int storageLayerId)
        => snapshot.Index.ResourcesByStorageLayerId.GetValueOrDefault(storageLayerId) is { } resource
            && LayersByRowsShown(snapshot, resource).Skip(1).Any();

    private async Task<MetadataV2Layer[]> ReadableAsync(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Object resource,
        IEnumerable<MetadataV2Layer> layers,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        var readable = new List<MetadataV2Layer>();
        foreach (var layer in layers)
        {
            if (await IsReadableAsync(snapshot, resource, layer, principal, cancellationToken).ConfigureAwait(false))
            {
                readable.Add(layer);
            }
        }

        return [.. readable];
    }

    private static bool IsFeatureLayer(MetadataV2Layer layer)
        => ServiceProtocols.IsPreferredPublicationType(ServiceProtocols.FeatureServer, layer.PublicationType);

    // Services of different protocols can share one name, so a name can match several entries of the same layer. A feature
    // layer wins over an image or map with the same number.
    private async Task<JobInputLayer?> FindReadableLayerAsync(
        MetadataV2GraphSnapshot? snapshot,
        string name,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        if (snapshot is null || !TryParseName(name, out var serviceName, out var layerNumber))
        {
            return null;
        }

        var layers = snapshot.Graph.Services
            .Where(service => AnswersTo(snapshot.Graph, service, serviceName))
            .SelectMany(service => snapshot.Index.PublicationsByService[service.Metadata.Id])
            .Where(layer => layer.LayerIndex == layerNumber && snapshot.IsRoutable(layer))
            .Where(layer => snapshot.Index.ResourcesById.ContainsKey(layer.ResourceId))
            .ToArray();
        var views = layers
            .Where(layer => IsFeatureLayer(layer) || !layers.Any(IsFeatureLayer))
            .GroupBy(layer => LayerReadSecurityTarget.ViewOf(snapshot, snapshot.Index.ResourcesById[layer.ResourceId], layer));
        JobInputLayer? found = null;
        foreach (var view in views)
        {
            var resource = snapshot.Index.ResourcesById[view.Key.DatasetId];
            if (await ReadableAsync(snapshot, resource, view, principal, cancellationToken).ConfigureAwait(false) is not [var layer, ..]
                || snapshot.ResolveStorageLayerId(layer, resource) is not { } storageLayerId)
            {
                continue;
            }

            if (found is not null)
            {
                throw new GeoprocessingValidationException($"'{name}' names more than one layer. Use the id of the service in place of its name.");
            }

            found = new JobInputLayer(storageLayerId, layer.Metadata.Id);
        }

        return found;
    }

    private static bool AnswersTo(MetadataV2Graph graph, MetadataV2Service service, string name)
        => string.Equals(service.Metadata.Id, name, StringComparison.Ordinal)
            || string.Equals(service.Metadata.Name, name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(MetadataV2ServicePaths.QualifiedName(graph, service), name, StringComparison.OrdinalIgnoreCase);

    private async Task<bool> IsReadableAsync(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Object resource,
        MetadataV2Layer layer,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
        => (await layerAccessAuthorizer.AuthorizePublicationAsync(
            principal,
            layer,
            resource,
            snapshot.Index.ServicesById.GetValueOrDefault(layer.ServiceId),
            AuthorizationOperation.Query,
            cancellationToken).ConfigureAwait(false)).IsAllowed;

    private async Task<MetadataV2GraphSnapshot?> ReadCatalogAsync(CancellationToken cancellationToken)
    {
        if (httpContextAccessor.HttpContext is { } context)
        {
            return await ReadCatalogAsync(context.RequestServices, cancellationToken).ConfigureAwait(false);
        }

        if (serviceScopeFactory is null)
        {
            return null;
        }

        await using var scope = serviceScopeFactory.CreateAsyncScope();
        return await ReadCatalogAsync(scope.ServiceProvider, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<MetadataV2GraphSnapshot?> ReadCatalogAsync(IServiceProvider services, CancellationToken cancellationToken)
        => services.GetService<IMetadataV2GraphProvider>() is { } provider
            ? await provider.GetCurrentAsync(cancellationToken).ConfigureAwait(false)
            : null;

    private static HashSet<int> NumberedInputs(AnalysisPlan plan, IProcessCatalog catalog)
        => PlanLayerReferences.Derive(plan, catalog)
            .Where(static reference => reference.Access == ProcessLayerAccess.Read)
            .Select(static reference => reference.LayerId)
            .ToHashSet();

    // Enrichment reads its dataset through a layer the plan never names; the submission gate pinned that layer onto the step.
    private static IEnumerable<int> EnrichmentDatasetsRead(AnalysisPlan plan)
        => plan.Steps
            .Select(static step => step.Inputs.GetValueOrDefault(EnrichmentJobExecutor.AuthorizedDatasetLayerInput))
            .Where(static pin => int.TryParse(pin, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            .Select(static pin => int.Parse(pin!, CultureInfo.InvariantCulture));

    private static IEnumerable<(string Key, string Name)> NamedInputs(AnalysisPlanStep step, IProcessCatalog catalog)
        => step.Kind != AnalysisPlanStepKind.Geoprocess || string.IsNullOrWhiteSpace(step.ProcessId)
            ? []
            : from parameter in catalog.GetProcess(step.ProcessId)?.Parameters ?? []
              where parameter.ValueType == ProcessParameterValueType.LayerId && parameter.LayerAccess == ProcessLayerAccess.Read
              from input in step.Inputs
              where string.Equals(input.Key, parameter.Name, StringComparison.OrdinalIgnoreCase) && IsLayerName(input.Value)
              select (input.Key, input.Value);

    private static bool TryParseName(string? value, [NotNullWhen(true)] out string? serviceName, out int layerNumber)
    {
        var separator = value?.LastIndexOf('/') ?? -1;
        serviceName = separator > 0 ? value![..separator].Trim() : null;
        layerNumber = 0;
        return !string.IsNullOrEmpty(serviceName)
            && int.TryParse(value.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out layerNumber);
    }

    // The same answer for a layer that is missing and one that is not granted, so a submission does not reveal which exist.
    private static GeoprocessingAuthorizationException LayerNotReadable(ClaimsPrincipal principal, string name, string stepId)
    {
        var requiresAuthentication = principal.Identity?.IsAuthenticated != true;
        return new GeoprocessingAuthorizationException(
            requiresAuthentication,
            requiresAuthentication
                ? "Authentication is required for this operation."
                : $"You do not have permission to query layer '{name}' referenced by step '{stepId}'.",
            OperatorResourceType.Catalog,
            OperatorOperation.Read,
            AuthorizationDenialReason.InsufficientGrant);
    }
}
