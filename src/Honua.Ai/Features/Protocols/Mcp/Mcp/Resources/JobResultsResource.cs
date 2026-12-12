// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Geoprocessing;
using Honua.Ai.Protocols.Mcp.Models;

namespace Honua.Ai.Protocols.Mcp.Resources;

internal sealed class JobResultsResource : IMcpResource
{
    public const string Template =
        McpResourceUris.JobsPrefix + "{jobId}" + McpResourceUris.JobResultsSuffix;

    // The artifact count cap bounds the aggregate payload so one job cannot return an unbounded blob.
    internal const int MaxArtifacts = 50;

    private readonly IGeoprocessingJobService _jobService;

    private readonly ILogger<JobResultsResource> _logger;

    public JobResultsResource(
        IGeoprocessingJobService jobService,
        ILogger<JobResultsResource> logger)
    {
        _jobService = jobService;
        _logger = logger;
    }

    public string Family => McpTelemetry.ResourceFamily.JobResults;

    public IReadOnlyList<McpResourceDescriptor> Describe() => [];

    public IReadOnlyList<McpResourceTemplateDescriptor> DescribeTemplates() => new[]
    {
        new McpResourceTemplateDescriptor
        {
            UriTemplate = Template,
            Name = "Geoprocessing job results",
            Description = "AnalysisResultPackage envelope for a terminal job, delegated through the canonical geoprocessing job service.",
            MimeType = McpResourceHelpers.JsonMimeType
        }
    };

    public bool CanHandle(string uri)
    {
        if (!uri.StartsWith(McpResourceUris.JobsPrefix, StringComparison.Ordinal) ||
            !uri.EndsWith(McpResourceUris.JobResultsSuffix, StringComparison.Ordinal))
        {
            return false;
        }

        var idSegment = uri.AsSpan(
            McpResourceUris.JobsPrefix.Length,
            uri.Length - McpResourceUris.JobsPrefix.Length - McpResourceUris.JobResultsSuffix.Length);
        return idSegment.Length > 0 && !idSegment.Contains('/');
    }

    public async Task<McpResourcesReadResult> ReadAsync(
        HttpContext httpContext,
        string uri,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("GetJobResults");
        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);

        var jobId = uri.Substring(
            McpResourceUris.JobsPrefix.Length,
            uri.Length - McpResourceUris.JobsPrefix.Length - McpResourceUris.JobResultsSuffix.Length);
        McpLog.ResourceRead(_logger, Family, uri);

        var package = await _jobService
            .GetJobResultsAsync(jobId, principal, cancellationToken)
            .ConfigureAwait(false);

        var resource = ToResource(ClientRoutes(httpContext, jobId), package);
        var result = McpResourceHelpers.SingleJsonContent(uri, resource, McpJsonContext.Default.McpJobResultsResource);
        return result;
    }

    internal static FeatureStreamRouteContext ClientRoutes(HttpContext httpContext, string jobId)
        => new(jobId, httpContext.RequestServices.GetService<IGeoprocessingOutputObjectStore>());

    // Uri is what a client may follow; ReferenceSha256 stays the digest of the stored reference, which staged import verifies.
    internal static McpJobResultsResource ToResource(FeatureStreamRouteContext routes, AnalysisResultPackage package) => new()
    {
        JobId = routes.JobId,
        ResultPackageId = package.ResultPackageId,
        Status = package.Status.ToString(),
        Summary = new McpResultSummary
        {
            Title = package.Summary.Title,
            Description = package.Summary.Description
        },
        TotalArtifactCount = package.Artifacts.Count,
        ArtifactsTruncated = package.Artifacts.Count > MaxArtifacts,
        Artifacts = package.Artifacts
            .Take(MaxArtifacts)
            .Select((artifact, index) => new McpArtifactRef
            {
                ArtifactId = artifact.ArtifactId,
                Kind = artifact.Kind.ToString(),
                Label = artifact.Label,
                Uri = GeoprocessingFeatureStreamResults.IsFeatureStream(artifact)
                    ? GeoprocessingFeatureStreamResults.ResolveContentRoute(artifact, index, routes)
                    : artifact.Uri,
                ReferenceSha256 = artifact.Uri is null
                    ? null
                    : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(artifact.Uri))),
                ContentType = GeoprocessingFeatureStreamResults.IsFeatureStream(artifact)
                    ? GeoprocessingFeatureStreamResults.MediaType
                    : artifact.ContentType,
                Metadata = artifact.Metadata
            })
            .ToList(),
        WorkspaceRefs = package.WorkspaceRefs
            .Select(workspace => new McpWorkspaceRef
            {
                WorkspaceId = workspace.WorkspaceId,
                Kind = workspace.Kind.ToString(),
                Label = workspace.Label,
                Uri = workspace.Uri,
                ExpiresAt = workspace.ExpiresAt,
                ResourceUri = McpResourceUris.WorkspaceUri(workspace.WorkspaceId)
            })
            .ToList(),
        MapId = package.MapId,
        AppId = package.AppId,
        Assumptions = package.Assumptions,
        Provenance = new McpProvenance
        {
            Sources = package.Provenance.Sources
                .Select(source => new McpProvenanceSource
                {
                    SourceId = source.SourceId,
                    Version = source.Version,
                    Description = source.Description
                })
                .ToList(),
            ProcessDefinitions = package.Provenance.ProcessDefinitions,
            Assumptions = package.Provenance.Assumptions,
            ClarificationsAsked = package.Provenance.ClarificationsAsked,
            ClarificationsAnswered = package.Provenance.ClarificationsAnswered,
            ExecutedAt = package.Provenance.ExecutedAt,
            GeneratedArtifactIds = package.Provenance.GeneratedArtifactIds,
            ReleaseLockDigest = package.Provenance.ReleaseLockDigest,
            RuntimeImageDigest = package.Provenance.RuntimeImageDigest,
            WeightsSha256 = package.Provenance.WeightsSha256,
            ComputeDevice = package.Provenance.ComputeDevice,
        },
        Errors = package.Errors
            .Select(error => new McpGeoprocessingError
            {
                Kind = error.Kind.ToString(),
                Message = error.Message,
                StepId = error.StepId,
                Violations = error.Violations?
                    .Select(violation => new McpValidationViolation
                    {
                        Code = violation.Code,
                        Message = violation.Message,
                        FieldPath = violation.FieldPath
                    })
                    .ToList()
            })
            .ToList()
    };
}
