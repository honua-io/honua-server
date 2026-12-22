// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal sealed record PublishResultSource
{
    public required string JobId { get; init; }

    public required string ResultPackageId { get; init; }

    public required ArtifactRef Artifact { get; init; }

    public string? ConnectionId { get; init; }
}

internal sealed record MaterializedResultTable
{
    public required string ConnectionId { get; init; }

    public required string Schema { get; init; }

    public required string Table { get; init; }

    public required int Srid { get; init; }
}

// A job result held inline in the job record becomes a server-owned table in the default
// operational schema, in the CRS the producer reported, before it is published as a layer. The
// published layer requires sign-in, so a result whose inputs not every signed-in user may read
// is refused rather than published to a wider audience than its inputs.
internal static class PublishResultMaterializer
{
    private const string TargetId = "publish-result";

    private const string AudienceProbeActor = "publish-result-audience";

    // The materialized table is shared by every approver of the result, so the import ledger
    // that guards it is scoped to the server rather than to whoever approved this publish.
    internal const string ImportLedgerActor = "publish-result-materializer";

    public static bool IsInlineArtifact(ArtifactRef artifact)
        => ServerJobArtifactImporter.SupportsImportEnvelope(artifact.Uri)
            || (artifact.Kind == ArtifactKind.FeatureLayer
                && artifact.Metadata.TryGetValue("customArtifact", out var flag)
                && string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase)
                && (string.Equals(artifact.ContentType, "application/geo+json", StringComparison.OrdinalIgnoreCase)
                    || artifact.Metadata.GetValueOrDefault("name")?.EndsWith(".geojson", StringComparison.OrdinalIgnoreCase) == true));

    public static async Task EnsureAudienceNotWidenedAsync(
        HttpContext httpContext,
        ExecutionJobRecord job,
        CancellationToken cancellationToken)
    {
        var services = httpContext.RequestServices;
        var lineage = JobInputLayers.Read(job, services.GetRequiredService<IProcessCatalog>());
        if (!lineage.IsComplete)
        {
            throw new GeoprocessingPreconditionFailedException(
                "This result was computed from a managed dataset whose readers cannot be checked, so it is not published "
                + "as a layer every signed-in user may read. Ingest it with honua_ingest_job_artifact and publish it with "
                + "an access policy that matches its inputs.");
        }

        var authorizer = services.GetRequiredService<ILayerAccessAuthorizer>();
        var signedInUser = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, AudienceProbeActor)], authenticationType: AudienceProbeActor));
        foreach (var layerId in lineage.Layers)
        {
            var decision = await authorizer
                .AuthorizeLayerAsync(signedInUser, layerId, AuthorizationOperation.Query, cancellationToken)
                .ConfigureAwait(false);
            if (!decision.IsAllowed)
            {
                throw new GeoprocessingPreconditionFailedException(
                    "This result was computed from a layer that not every signed-in user may read, and a published "
                    + "result layer is readable by every signed-in user. Ingest it with honua_ingest_job_artifact and "
                    + "publish it with an access policy that matches its inputs.");
            }

            if (await HasRowOrFieldPolicyAsync(services, layerId, cancellationToken).ConfigureAwait(false))
            {
                throw new GeoprocessingPreconditionFailedException(
                    "This result was computed from a layer with row-level security or field-masking policies, "
                    + "and publishing it would drop those restrictions. Ingest it with honua_ingest_job_artifact "
                    + "and publish it with an access policy that matches its inputs.");
            }
        }
    }

    private static async Task<bool> HasRowOrFieldPolicyAsync(
        IServiceProvider services,
        int layerId,
        CancellationToken cancellationToken)
    {
        if (services.GetService<IRlsPolicyStore>() is null
            && services.GetService<IFieldMaskPolicyStore>() is null)
        {
            return false;
        }

        var graphProvider = services.GetService<IMetadataV2GraphProvider>();
        if (graphProvider is null)
        {
            return true;
        }

        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var names = snapshot.Graph.StorageBindings
            .Where(binding => binding.StorageLayerId == layerId)
            .Select(binding => snapshot.Index.ResourcesById.GetValueOrDefault(binding.ResourceId)?.Metadata.Name)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (await ImmutableArchiveReadPolicy.AnyPolicyTargetsLayerAsync(services, name, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }

        return names.Count == 0;
    }

    public static async Task<MaterializedResultTable> MaterializeAsync(
        HttpContext httpContext,
        PublishResultSource source,
        CancellationToken cancellationToken)
    {
        var services = httpContext.RequestServices;
        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        var connectionId = await ResolveConnectionIdAsync(services, source.ConnectionId, cancellationToken).ConfigureAwait(false);
        var context = new ServerJobArtifactImportContext(
            principal, services.GetRequiredService<IGeoprocessingJobService>(), services.GetRequiredService<IFileImportService>())
        {
            Services = services,
        };
        var probe = ImportCommand(httpContext, source, targetSrid: null);
        var producer = await ServerJobArtifactImporter.PreviewAsync(probe, context, cancellationToken).ConfigureAwait(false);
        var command = ImportCommand(httpContext, source, producer.SourceSrid);
        var preview = await ServerJobArtifactImporter.PreviewAsync(command, context, cancellationToken).ConfigureAwait(false);
        var receipt = await ServerJobArtifactImporter.ImportAsync(
            command with { StagePreview = preview },
            principal,
            context.Jobs,
            context.Imports,
            services.GetRequiredService<IServerJobArtifactImportLedger>(),
            services,
            cancellationToken).ConfigureAwait(false);
        return new MaterializedResultTable
        {
            ConnectionId = connectionId,
            Schema = receipt.Schema,
            Table = receipt.Table,
            Srid = receipt.TargetSrid,
        };
    }

    internal static ServerJobArtifactImportCommand ImportCommand(HttpContext httpContext, PublishResultSource source, int? targetSrid)
    {
        var tenant = httpContext.RequestServices.GetService<ITenantContext>();
        if (tenant is null || !tenant.RequireTenantId(out var tenantId, out _))
        {
            throw new GeoprocessingValidationException("A tenant is required to publish a job result.");
        }

        var intentId = "publish-result-" + Digest($"{source.JobId}\n{source.Artifact.ArtifactId}")[..24];
        var schema = ImportTargetSchemaPolicy.GetOperationalSchemas(httpContext.RequestServices.GetService<IConfiguration>())[0];
        return new ServerJobArtifactImportCommand(
            intentId,
            tenantId,
            ImportLedgerActor,
            schema,
            StagedImportOperation.DestinationTable(tenantId, TargetId, intentId),
            new DatasetImportServerJobArtifactReference(
                TargetId, source.JobId, source.ResultPackageId, source.Artifact.ArtifactId, Digest(source.Artifact.Uri!)),
            targetSrid ?? 4326,
            SourceSrid: null);
    }

    public static async Task<string> ResolveConnectionIdAsync(
        IServiceProvider services,
        string? requested,
        CancellationToken cancellationToken)
    {
        var catalog = services.GetService<IConfiguration>()?["ConnectionStrings:DefaultConnection"];
        if (requested is not null)
        {
            return Guid.TryParse(requested, out var id)
                && await CatalogConnectionDiscovery.IsCatalogConnectionAsync(services, id, cancellationToken).ConfigureAwait(false)
                ? id.ToString("D")
                : throw new GeoprocessingValidationException("connectionId must name an active registered connection to the catalog database.");
        }

        var match = await CatalogConnectionDiscovery.FindUniqueAsync(services, catalog, cancellationToken).ConfigureAwait(false);
        return match.Connection?.ConnectionId.ToString("D")
            ?? throw new GeoprocessingPreconditionFailedException(match.Ambiguous
                ? "More than one registered connection points at the catalog database; pass connectionId to choose one."
                : "No registered connection points at the catalog database, so the result cannot be published as a layer.");
    }

    private static string Digest(string value)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
