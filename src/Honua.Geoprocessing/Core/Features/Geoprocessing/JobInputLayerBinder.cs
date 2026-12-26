// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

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

internal sealed record JobInputPlan(AnalysisPlan Plan, IReadOnlyList<JobInputLayer> NamedLayers)
{
    public IReadOnlyList<JobInputLayer> NamedRasters { get; init; } = [];
}

internal record JobInputSubmission(IProcessCatalog Catalog, ClaimsPrincipal Principal);

internal sealed record AuthorizedJobInputSubmission(IProcessCatalog Catalog, ClaimsPrincipal Principal, JobSecurityContext Security)
    : JobInputSubmission(Catalog, Principal);

// Decides which published layer each job input is read through. An input names one as "service/layer number"; a bare number is
// the storage layer number, which every layer of a dataset shares. Execution knows only what is recorded here.
internal sealed partial class JobInputLayerBinder(
    ILayerAccessAuthorizer layerAccessAuthorizer,
    IHttpContextAccessor httpContextAccessor,
    IServiceScopeFactory? serviceScopeFactory)
{
    public static bool IsLayerName(string? value) => ParseName(value) is not null;

    // Replaces each named layer with its storage layer number, which is what validation and execution work with.
    public async Task<JobInputPlan> ResolveNamesAsync(
        AnalysisPlan plan,
        JobInputSubmission submission,
        CancellationToken cancellationToken)
    {
        var (catalog, principal) = submission;
        if (!plan.Steps.Any(step => NamedInputs(step, catalog).Any()))
        {
            return new JobInputPlan(plan, []);
        }

        var snapshot = await ReadCatalogAsync(cancellationToken).ConfigureAwait(false);
        var reader = snapshot is null ? null : new LayerReader(snapshot, principal);
        var numbered = NumberedInputs(plan, catalog);
        var named = new Dictionary<int, JobInputLayer>();
        var namedRasters = new Dictionary<int, JobInputLayer>();
        var steps = new List<AnalysisPlanStep>(plan.Steps.Count);
        foreach (var step in plan.Steps)
        {
            var inputs = new Dictionary<string, string>(step.Inputs, StringComparer.Ordinal);
            foreach (var (key, name, isRaster) in NamedInputs(step, catalog))
            {
                var layer = (reader is null ? null : await FindReadableLayerAsync(reader, (name, isRaster), cancellationToken).ConfigureAwait(false))
                    ?? throw LayerNotReadable(principal, name, step.StepId);
                var sameKind = isRaster ? namedRasters : named;
                if (sameKind.TryGetValue(layer.StorageLayerId, out var other) && other != layer)
                {
                    throw InputsCollide(snapshot!, $"'{name}'", (layer.LayerId, snapshot!.Index.PublicationsById[other.LayerId].ResourceId));
                }

                if (!isRaster && numbered.Contains(layer.StorageLayerId)
                    && (LayersDiffer(snapshot!, layer.StorageLayerId) || !NumberMeansDatasetOf(snapshot!, layer)))
                {
                    throw InputsCollide(
                        snapshot!, $"'{name}'", (layer.LayerId, DatasetOf(snapshot!, layer.StorageLayerId, isRaster: false)?.Metadata.Id));
                }

                sameKind[layer.StorageLayerId] = layer;
                inputs[key] = layer.StorageLayerId.ToString(CultureInfo.InvariantCulture);
            }

            if (reader is not null)
            {
                await EnsureNumbersBelongToNamedServicesAsync(reader, step, catalog, cancellationToken).ConfigureAwait(false);
            }

            steps.Add(step with { Inputs = inputs });
        }

        return new JobInputPlan(plan with { Steps = steps }, [.. named.Values]) { NamedRasters = [.. namedRasters.Values] };
    }

    // A step that names one input by service means its other inputs to come from there too. A bare number that leads anywhere
    // else is refused in one way, whether that layer is missing, hidden or in another service.
    private async Task EnsureNumbersBelongToNamedServicesAsync(
        LayerReader reader,
        AnalysisPlanStep step,
        IProcessCatalog catalog,
        CancellationToken cancellationToken)
    {
        var snapshot = reader.Snapshot;
        var services = NamedInputs(step, catalog).Select(static input => ParseName(input.Name)!.Service).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (services.Length == 0)
        {
            return;
        }

        var layers = snapshot.Graph.Services
            .Where(service => services.Any(name => AnswersTo(snapshot.Graph, service, name)))
            .SelectMany(service => snapshot.Index.PublicationsByService[service.Metadata.Id])
            .Where(layer => snapshot.IsRoutable(layer) && snapshot.ResolveResource(layer) is not null)
            .ToArray();
        foreach (var reference in PlanLayerReferences.Derive(new AnalysisPlan { PlanId = step.StepId, IntentId = step.StepId, Steps = [step] }, catalog)
            .Where(static reference => reference.Access == ProcessLayerAccess.Read))
        {
            var datasetId = DatasetOf(snapshot, reference.LayerId, reference.IsRaster)?.Metadata.Id;
            var byStorageNumber = layers.Where(layer => layer.ResourceId == datasetId && snapshot.ResolveStorageLayerId(layer) == reference.LayerId);
            var byLayerNumber = layers.Where(layer => layer.LayerIndex == reference.LayerId
                && layer.ResourceId != datasetId && IsRasterLayer(snapshot, layer) == reference.IsRaster);
            if ((await ReadableAsync(reader, byStorageNumber, cancellationToken).ConfigureAwait(false)).Length == 0
                || (await ReadableAsync(reader, byLayerNumber, cancellationToken).ConfigureAwait(false)).Length > 0)
            {
                throw new GeoprocessingValidationException(
                    $"'{reference.ParameterName}' of step '{step.StepId}' is the number {reference.LayerId.ToString(CultureInfo.InvariantCulture)}, "
                    + "which does not mean one layer of the service this step names. Name the layer as 'service/layer number'.");
            }
        }
    }

    private static MetadataV2Object? DatasetOf(MetadataV2GraphSnapshot snapshot, int storageLayerId, bool isRaster)
        => isRaster ? snapshot.ResolveRasterDataset(storageLayerId) : snapshot.Index.ResourcesByStorageLayerId.GetValueOrDefault(storageLayerId);

    private static bool IsRasterLayer(MetadataV2GraphSnapshot snapshot, MetadataV2Layer layer)
        => snapshot.ResolveResource(layer)?.Type == MetadataV2ObjectType.RasterDataset;

    private static bool NumberMeansDatasetOf(MetadataV2GraphSnapshot snapshot, JobInputLayer layer)
        => snapshot.Index.ResourcesByStorageLayerId.GetValueOrDefault(layer.StorageLayerId)?.Metadata.Id
            == snapshot.Index.PublicationsById[layer.LayerId].ResourceId;

    private static GeoprocessingValidationException InputsCollide(
        MetadataV2GraphSnapshot snapshot,
        string name,
        (string LayerId, string? OtherDatasetId) input)
        => new(snapshot.Index.PublicationsById[input.LayerId].ResourceId == input.OtherDatasetId
            ? $"{name} and another input are layers of the same dataset. A job reads a dataset through one layer."
            : $"{name} and another input cannot be read together in one job. Name each input as 'service/layer number', or use separate jobs.");

    // A request is identified by the layers it named, and a stored proposal keeps the names, so both use the plan as it was written.
    public static AnalysisPlan WithRequestedNames(AnalysisPlan plan, AnalysisPlan requested, IProcessCatalog catalog)
        => !requested.Steps.Any(step => NamedInputs(step, catalog).Any())
            ? plan
            : plan with
            {
                Steps = [.. plan.Steps.Zip(requested.Steps, (step, requestedStep) =>
                {
                    var inputs = new Dictionary<string, string>(step.Inputs, StringComparer.Ordinal);
                    foreach (var (key, name, _) in NamedInputs(requestedStep, catalog))
                    {
                        inputs[key] = name;
                    }

                    return step with { Inputs = inputs };
                })]
            };

    // The layers the caller may read, grouped by the rows they show.
    private async Task<List<MetadataV2Layer[]>> ReadableViewsAsync(
        LayerReader reader,
        MetadataV2Object resource,
        CancellationToken cancellationToken)
    {
        var readable = new List<MetadataV2Layer[]>();
        foreach (var view in LayersByRowsShown(reader.Snapshot, resource))
        {
            var layers = await ReadableAsync(reader, view, cancellationToken).ConfigureAwait(false);
            if (layers.Length > 0)
            {
                readable.Add(layers);
            }
        }

        return readable;
    }

    // A submitter can name a layer in place of a number, but an enrichment dataset only has its own id, so that id means the
    // primary layer.
    private static MetadataV2Layer PrimaryAmong(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Object resource,
        List<MetadataV2Layer[]> readable)
    {
        var primaries = readable
            .Select(layers => layers.FirstOrDefault(layer => LayerReadSecurityTarget.IsPrimary(snapshot, layer)))
            .OfType<MetadataV2Layer>()
            .ToArray();
        return primaries is [var primary]
            ? primary
            : throw new GeoprocessingValidationException(
                $"The enrichment dataset '{resource.Metadata.Id}' is published as layers with different filters, and no single one of them is primary.");
    }

    // A proposal is approved for the rows of the layer recorded when it was submitted, and never runs on those of another one.
    private static GeoprocessingValidationException ApprovedLayerReplaced()
        => new("A layer this job was submitted for is no longer published, or you may no longer read it. Check the inputs and submit it again.");

    private static GeoprocessingValidationException LayerNotNamed(MetadataV2Object resource)
        => new($"Dataset '{resource.Metadata.Id}' is published as layers with different filters, and this job does not say which "
            + "layer it reads. Name the layer as 'service/layer number'.");

    private static IEnumerable<IEnumerable<MetadataV2Layer>> LayersByRowsShown(MetadataV2GraphSnapshot snapshot, MetadataV2Object resource)
        => snapshot.Index.PublicationsByResource[resource.Metadata.Id]
            .Where(snapshot.IsRoutable)
            .GroupBy(layer => LayerReadSecurityTarget.ViewOf(snapshot, resource, layer));

    private static bool LayersDiffer(MetadataV2GraphSnapshot snapshot, int storageLayerId)
        => snapshot.Index.ResourcesByStorageLayerId.GetValueOrDefault(storageLayerId) is { } resource
            && LayersByRowsShown(snapshot, resource).Skip(1).Any();

    private async Task<MetadataV2Layer[]> ReadableAsync(
        LayerReader reader,
        IEnumerable<MetadataV2Layer> layers,
        CancellationToken cancellationToken)
    {
        var readable = new List<MetadataV2Layer>();
        foreach (var layer in layers)
        {
            if (await IsReadableAsync(reader, layer, cancellationToken).ConfigureAwait(false))
            {
                readable.Add(layer);
            }
        }

        return [.. readable];
    }

    private static bool IsFeatureLayer(MetadataV2Layer layer)
        => ServiceProtocols.IsPreferredPublicationType(ServiceProtocols.FeatureServer, layer.PublicationType);

    // Services of different protocols can share one name, so a name can match several entries of the same layer. A feature
    // layer wins over an image or map with the same number, unless the input is a raster.
    private async Task<JobInputLayer?> FindReadableLayerAsync(
        LayerReader reader,
        (string Name, bool IsRaster) input,
        CancellationToken cancellationToken)
    {
        var (name, isRaster) = input;
        if (ParseName(name) is not { } layerName)
        {
            return null;
        }

        var snapshot = reader.Snapshot;
        var layers = snapshot.Graph.Services
            .Where(service => AnswersTo(snapshot.Graph, service, layerName.Service))
            .SelectMany(service => snapshot.Index.PublicationsByService[service.Metadata.Id])
            .Where(layer => layer.LayerIndex == layerName.LayerNumber && snapshot.IsRoutable(layer))
            .Where(layer => snapshot.Index.ResourcesById.ContainsKey(layer.ResourceId))
            .ToArray();
        var candidates = isRaster
            ? layers.Where(layer => IsRasterLayer(snapshot, layer) || !layers.Any(other => IsRasterLayer(snapshot, other)))
            : layers.Where(layer => !IsRasterLayer(snapshot, layer) && (IsFeatureLayer(layer) || !layers.Any(IsFeatureLayer)));
        var views = candidates
            .GroupBy(layer => LayerReadSecurityTarget.ViewOf(snapshot, snapshot.Index.ResourcesById[layer.ResourceId], layer));
        JobInputLayer? found = null;
        foreach (var view in views)
        {
            var resource = snapshot.Index.ResourcesById[view.Key.DatasetId];
            if (await ReadableAsync(reader, view, cancellationToken).ConfigureAwait(false) is not [var layer, ..]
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

    private async Task<bool> IsReadableAsync(LayerReader reader, MetadataV2Layer layer, CancellationToken cancellationToken)
        => (await layerAccessAuthorizer.AuthorizePublicationAsync(
            reader.Principal,
            layer,
            reader.Snapshot.Index.ResourcesById[layer.ResourceId],
            reader.Snapshot.Index.ServicesById.GetValueOrDefault(layer.ServiceId),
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

    private static HashSet<int> NumberedInputs(AnalysisPlan plan, IProcessCatalog catalog, bool isRaster = false)
        => PlanLayerReferences.Derive(plan, catalog)
            .Where(reference => reference.Access == ProcessLayerAccess.Read && reference.IsRaster == isRaster)
            .Select(static reference => reference.LayerId)
            .ToHashSet();

    // Enrichment reads its dataset through a layer the plan never names; the submission gate pinned that layer onto the step.
    private static IEnumerable<int> EnrichmentDatasetsRead(AnalysisPlan plan)
        => plan.Steps
            .Select(static step => step.Inputs.GetValueOrDefault(EnrichmentJobExecutor.AuthorizedDatasetLayerInput))
            .Where(static pin => int.TryParse(pin, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            .Select(static pin => int.Parse(pin!, CultureInfo.InvariantCulture));

    private static IEnumerable<(string Key, string Name, bool IsRaster)> NamedInputs(AnalysisPlanStep step, IProcessCatalog catalog)
        => step.Kind != AnalysisPlanStepKind.Geoprocess || string.IsNullOrWhiteSpace(step.ProcessId)
            ? []
            : from definition in new[] { catalog.GetProcess(step.ProcessId) }.OfType<ProcessDefinition>()
              from parameter in definition.Parameters
              where parameter.ValueType == ProcessParameterValueType.LayerId && parameter.LayerAccess == ProcessLayerAccess.Read
              from input in step.Inputs
              where string.Equals(input.Key, parameter.Name, StringComparison.OrdinalIgnoreCase) && IsLayerName(input.Value)
              select (input.Key, input.Value, PlanLayerReferences.NamesRaster(definition, parameter));

    private static LayerName? ParseName(string? value)
    {
        var separator = value?.LastIndexOf('/') ?? -1;
        var service = separator > 0 ? value![..separator].Trim() : null;
        return !string.IsNullOrEmpty(service)
            && int.TryParse(value.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var layerNumber)
                ? new LayerName(service, layerNumber)
                : null;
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

    private sealed record UnnamedInputs(int[] StorageLayerIds, HashSet<int> Numbered, JobSecurityScopeState Submitter, bool IsRaster);

    private sealed record LayerReader(MetadataV2GraphSnapshot Snapshot, ClaimsPrincipal Principal);

    private sealed record LayerName(string Service, int LayerNumber);
}
