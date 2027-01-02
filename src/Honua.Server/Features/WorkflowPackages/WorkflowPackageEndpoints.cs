// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Orchestration.Domain;
using Honua.Core.Features.WorkflowPackages.Abstractions;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin;

namespace Honua.Server.Features.WorkflowPackages;

internal static class WorkflowPackageEndpoints
{
    public static void MapWorkflowPackageEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/console")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Console", "Workflow Packages")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        group.MapGet("/workflow-node-registry", HandleGetNodeRegistry)
            .WithName("GetWorkflowNodeRegistry")
            .WithSummary("Get the server-owned workflow node registry")
            .Produces<ApiResponse<WorkflowNodeRegistrySnapshot>>();

        group.MapGet("/workflow-node-registry/{nodeTypeId}", HandleGetNode)
            .WithName("GetWorkflowNodeDefinition")
            .WithSummary("Get a workflow node definition")
            .Produces<ApiResponse<WorkflowNodeDefinition>>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/workflow-packages", HandleListPackages)
            .WithName("ListWorkflowPackages")
            .WithSummary("List workflow package drafts")
            .Produces<ApiResponse<WorkflowPackageListResponse>>();

        group.MapPost("/workflow-packages", HandleSavePackage)
            .WithName("CreateWorkflowPackage")
            .WithSummary("Create or replace a workflow package draft")
            .Accepts<SaveWorkflowPackageRequest>("application/json")
            .Produces<ApiResponse<WorkflowPackage>>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status409Conflict);

        group.MapGet("/workflow-packages/{packageId}", HandleGetPackage)
            .WithName("GetWorkflowPackage")
            .WithSummary("Get a workflow package draft")
            .Produces<ApiResponse<WorkflowPackage>>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapPut("/workflow-packages/{packageId}", HandleUpdatePackage)
            .WithName("UpdateWorkflowPackage")
            .WithSummary("Replace a workflow package draft (supports If-Match)")
            .Accepts<SaveWorkflowPackageRequest>("application/json")
            .Produces<ApiResponse<WorkflowPackage>>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status412PreconditionFailed);

        group.MapGet("/workflow-packages/{packageId}/versions", HandleListVersions)
            .WithName("ListWorkflowPackageVersions")
            .WithSummary("List immutable workflow package versions")
            .Produces<ApiResponse<WorkflowPackageVersionListResponse>>();

        group.MapPost("/workflow-packages/{packageId}/versions", HandleCreateVersion)
            .WithName("CreateWorkflowPackageVersion")
            .WithSummary("Create an immutable workflow package version")
            .Produces<ApiResponse<WorkflowPackageVersion>>(StatusCodes.Status201Created)
            .Produces<ApiResponse<WorkflowPackageValidationResult>>(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/workflow-packages/{packageId}/versions/{packageVersion:int}", HandleGetVersion)
            .WithName("GetWorkflowPackageVersion")
            .WithSummary("Get an immutable workflow package version")
            .Produces<ApiResponse<WorkflowPackageVersion>>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapPost("/workflow-packages/{packageId}/versions/{packageVersion:int}/validate", HandleValidateVersion)
            .WithName("ValidateWorkflowPackageVersion")
            .WithSummary("Validate a workflow package version")
            .Produces<ApiResponse<WorkflowPackageValidationResult>>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapPost("/workflow-packages/{packageId}/versions/{packageVersion:int}/dry-run", HandleDryRunVersion)
            .WithName("DryRunWorkflowPackageVersion")
            .WithSummary("Dry-run a workflow package version")
            .Produces<ApiResponse<WorkflowDryRunResult>>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapPost("/workflow-packages/{packageId}/versions/{packageVersion:int}/publish", HandlePublishVersion)
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessGrants)
            .WithName("PublishWorkflowPackageVersion")
            .WithSummary("Publish a workflow package version to a job, schedule, or process endpoint target")
            .Accepts<PublishWorkflowPackageRequest>("application/json")
            .Produces<ApiResponse<WorkflowPublication>>()
            .Produces<ApiResponse<WorkflowPackageValidationResult>>(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status503ServiceUnavailable);

        group.MapGet("/workflow-publications", HandleListPublications)
            .WithName("ListWorkflowPublications")
            .WithSummary("List workflow package publications")
            .Produces<ApiResponse<WorkflowPublicationListResponse>>();

        group.MapDelete("/workflow-publications/{publicationId}", HandleDeletePublication)
            .WithName("DeleteWorkflowPublication")
            .WithSummary("Delete a workflow package publication and its schedule definition")
            .Produces<ApiResponse<WorkflowPublication>>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapPost("/workflow-publications/{publicationId}/status", HandleSetPublicationStatus)
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessGrants)
            .WithName("SetWorkflowPublicationStatus")
            .WithSummary("Enable or disable a workflow package publication and its schedule definition")
            .Accepts<SetWorkflowPublicationStatusRequest>("application/json")
            .Produces<ApiResponse<WorkflowPublication>>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapPost("/workflow-publications/{publicationId}/runs", HandleRunPublication)
            .WithName("RunWorkflowPublication")
            .WithSummary("Start a run from a workflow package publication")
            .Accepts<RunWorkflowPublicationRequest>("application/json")
            .Produces<ApiResponse<WorkflowPublicationRunResult>>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> HandleGetNodeRegistry(
        HttpContext context,
        IWorkflowNodeRegistry registry,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);
        var snapshot = await registry.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        context.Response.Headers.ETag = $"\"{snapshot.RegistryVersion}\"";
        return TypedResults.Ok(ApiResponse<WorkflowNodeRegistrySnapshot>.CreateSuccess(snapshot));
    }

    private static async Task<IResult> HandleGetNode(
        HttpContext context,
        string nodeTypeId,
        IWorkflowNodeRegistry registry,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);
        var node = await registry.GetNodeAsync(nodeTypeId, cancellationToken).ConfigureAwait(false);
        return node == null
            ? NotFound(context, $"Workflow node type '{nodeTypeId}' was not found.")
            : TypedResults.Ok(ApiResponse<WorkflowNodeDefinition>.CreateSuccess(node));
    }

    private static async Task<IResult> HandleListPackages(
        HttpContext context,
        WorkflowPackageService service,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);
        var packages = await service.ListPackagesAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(ApiResponse<WorkflowPackageListResponse>.CreateSuccess(new WorkflowPackageListResponse
        {
            Items = packages.ToArray()
        }));
    }

    private static async Task<IResult> HandleSavePackage(
        HttpContext context,
        SaveWorkflowPackageRequest request,
        WorkflowPackageService service)
    {
        var cancellationToken = context.RequestAborted;
        SetNoStore(context);
        if (ValidateSaveRequest(request) is { } validationError)
        {
            return BadRequest(context, validationError);
        }

        var idempotencyRead = AdminPreconditions.ReadIdempotencyKey(context);
        if (idempotencyRead.Error is not null)
        {
            return idempotencyRead.Error;
        }

        if (string.IsNullOrWhiteSpace(request.PackageId) && idempotencyRead.Key is not null)
        {
            return await SaveIdempotentPackageAsync(context, request, (service, idempotencyRead.Key, cancellationToken))
                .ConfigureAwait(false);
        }

        if (await ValidateRequestedPackageIdAsync(context, request, (service, cancellationToken)).ConfigureAwait(false) is { } idError)
        {
            return idError;
        }

        return await SaveNonIdempotentPackageAsync(context, request, (service, cancellationToken)).ConfigureAwait(false);
    }

    private static async Task<IResult?> ValidateRequestedPackageIdAsync(
        HttpContext context,
        SaveWorkflowPackageRequest request,
        (WorkflowPackageService Service, CancellationToken CancellationToken) target)
    {
        if (string.IsNullOrWhiteSpace(request.PackageId))
        {
            return null;
        }

        var trimmedId = request.PackageId.Trim();
        return !WorkflowPackageRequestLimits.IsValidIdentifier(trimmedId)
            && await target.Service.GetPackageAsync(trimmedId, target.CancellationToken).ConfigureAwait(false) is null
                ? BadRequest(context, WorkflowPackageRequestLimits.IdentifierRule("packageId"))
                : null;
    }

    private static async Task<IResult> SaveNonIdempotentPackageAsync(
        HttpContext context,
        SaveWorkflowPackageRequest request,
        (WorkflowPackageService Service, CancellationToken CancellationToken) target)
    {
        try
        {
            var package = await target.Service.SavePackageAsync(request, context.User, target.CancellationToken).ConfigureAwait(false);
            context.Response.Headers.ETag = AdminPreconditions.ComputeWorkflowPackageETag(package);
            return TypedResults.Created(
                $"/api/v1/console/workflow-packages/{package.PackageId}",
                ApiResponse<WorkflowPackage>.CreateSuccess(package));
        }
        catch (WorkflowPackageIdInUseException ex)
        {
            LogEndpointFailure(context, "package.save", ex);
            return Conflict(context, "The generated workflow package id is already in use, so nothing was saved. Send the request again.");
        }
        catch (ArgumentException ex)
        {
            LogEndpointFailure(context, "package.save", ex);
            return BadRequest(context, "The workflow package request is invalid.");
        }
    }

    internal const string IdempotencyHashMetadataKey = "honua.idempotency.requestHash";

    private static async Task<IResult> SaveIdempotentPackageAsync(
        HttpContext context,
        SaveWorkflowPackageRequest request,
        (WorkflowPackageService Service, string Key, CancellationToken CancellationToken) target)
    {
        var actorHash = AdminPreconditions.HashActor(context);
        var packageId = $"pkg-idem-{AdminPreconditions.HashSha256Hex($"{actorHash}|{target.Key}")[..32]}";
        var requestHash = ComputeWorkflowRequestHash(request);
        var metadata = new Dictionary<string, string>(request.Metadata ?? new Dictionary<string, string>(), StringComparer.Ordinal)
        {
            [IdempotencyHashMetadataKey] = requestHash
        };
        var created = await target.Service.TryCreateIdempotentPackageAsync(
            request with { PackageId = packageId, Metadata = metadata }, context.User, target.CancellationToken).ConfigureAwait(false);
        var resolved = created ?? await target.Service.GetPackageAsync(packageId, target.CancellationToken).ConfigureAwait(false);
        if (resolved is null)
        {
            return Conflict(context, "The idempotent workflow package could not be created or read back.");
        }

        if (created is null
            && (!resolved.Metadata.TryGetValue(IdempotencyHashMetadataKey, out var storedHash)
                || !string.Equals(storedHash, requestHash, StringComparison.Ordinal)))
        {
            return Conflict(context, "Idempotency-Key was already used with a different workflow package request.");
        }

        context.Response.Headers.ETag = AdminPreconditions.ComputeWorkflowPackageETag(resolved);
        return TypedResults.Created(
            $"/api/v1/console/workflow-packages/{resolved.PackageId}",
            ApiResponse<WorkflowPackage>.CreateSuccess(resolved));
    }

    private static string ComputeWorkflowRequestHash(SaveWorkflowPackageRequest request)
    {
        var graphHash = WorkflowPackageGraphHasher.Compute(request.Graph);
        var metadataKey = string.Join(
            '\n',
            (request.Metadata ?? new Dictionary<string, string>())
                .Where(static entry => !string.Equals(entry.Key, IdempotencyHashMetadataKey, StringComparison.Ordinal))
                .OrderBy(static entry => entry.Key, StringComparer.Ordinal)
                .Select(static entry => $"{entry.Key}={entry.Value}"));
        return AdminPreconditions.HashSha256Hex(
            $"{request.Name.Trim()}\n{request.Description?.Trim()}\n{request.Namespace?.Trim()}\n{graphHash}\n{metadataKey}");
    }

    private static async Task<IResult> HandleGetPackage(
        HttpContext context,
        string packageId,
        WorkflowPackageService service,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);
        var package = await service.GetPackageAsync(packageId, cancellationToken).ConfigureAwait(false);
        if (package is null)
        {
            return NotFound(context, $"Workflow package '{packageId}' was not found.");
        }

        context.Response.Headers.ETag = AdminPreconditions.ComputeWorkflowPackageETag(package);
        return TypedResults.Ok(ApiResponse<WorkflowPackage>.CreateSuccess(package));
    }

    private static async Task<IResult> HandleUpdatePackage(
        HttpContext context,
        string packageId,
        SaveWorkflowPackageRequest request,
        WorkflowPackageService service,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);
        if (!string.IsNullOrWhiteSpace(request.PackageId) &&
            !string.Equals(packageId, request.PackageId, StringComparison.Ordinal))
        {
            return BadRequest(context, "Route packageId must match request packageId.");
        }

        if (ValidateSaveRequest(request) is { } validationError)
        {
            return BadRequest(context, validationError);
        }

        var existing = await service.GetPackageAsync(packageId, cancellationToken).ConfigureAwait(false);
        if (existing == null)
        {
            return NotFound(context, $"Workflow package '{packageId}' was not found.");
        }

        var expectedIfMatch = AdminPreconditions.ReadIfMatch(context);
        if (expectedIfMatch is not null
            && !AdminPreconditions.ETagMatches(expectedIfMatch, AdminPreconditions.ComputeWorkflowPackageETag(existing)))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context, StatusCodes.Status412PreconditionFailed, "The workflow package changed since it was read. Reload and retry.");
        }

        return await SaveUpdatedPackageAsync(
                context,
                request with { PackageId = packageId },
                (service, existing.UpdatedAt, cancellationToken))
            .ConfigureAwait(false);
    }

    private static async Task<IResult> SaveUpdatedPackageAsync(
        HttpContext context,
        SaveWorkflowPackageRequest request,
        (WorkflowPackageService Service, DateTimeOffset ExpectedUpdatedAt, CancellationToken CancellationToken) target)
    {
        try
        {
            var package = await target.Service
                .TryUpdatePackageAsync(
                    request,
                    new WorkflowPackageService.PackageUpdateContext(context.User, target.ExpectedUpdatedAt),
                    target.CancellationToken)
                .ConfigureAwait(false);
            if (package is null)
            {
                return ProblemDetailsHelpers.CreateAdminProblem(
                    context, StatusCodes.Status412PreconditionFailed, "The workflow package changed since it was read. Reload and retry.");
            }

            context.Response.Headers.ETag = AdminPreconditions.ComputeWorkflowPackageETag(package);
            return TypedResults.Ok(ApiResponse<WorkflowPackage>.CreateSuccess(package));
        }
        catch (ArgumentException ex)
        {
            LogEndpointFailure(context, "package.update", ex);
            return BadRequest(context, "The workflow package request is invalid.");
        }
    }

    private static async Task<IResult> HandleListVersions(
        HttpContext context,
        string packageId,
        WorkflowPackageService service,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);
        var versions = await service.ListVersionsAsync(packageId, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(ApiResponse<WorkflowPackageVersionListResponse>.CreateSuccess(new WorkflowPackageVersionListResponse
        {
            Items = versions.ToArray()
        }));
    }

    private static async Task<IResult> HandleCreateVersion(
        HttpContext context,
        string packageId,
        WorkflowPackageService service,
        CancellationToken cancellationToken)
        => await ExecuteVersionMutationAsync(
            context,
            async () =>
            {
                var version = await service.CreateVersionAsync(packageId, context.User, cancellationToken).ConfigureAwait(false);
                return TypedResults.Created(
                    $"/api/v1/console/workflow-packages/{packageId}/versions/{version.Version}",
                    ApiResponse<WorkflowPackageVersion>.CreateSuccess(version));
            }).ConfigureAwait(false);

    private static async Task<IResult> HandleGetVersion(
        HttpContext context,
        string packageId,
        int packageVersion,
        WorkflowPackageService service,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);
        var version = await service.GetVersionAsync(packageId, packageVersion, cancellationToken).ConfigureAwait(false);
        return version == null
            ? NotFound(context, $"Workflow package '{packageId}' version {packageVersion} was not found.")
            : TypedResults.Ok(ApiResponse<WorkflowPackageVersion>.CreateSuccess(version));
    }

    private static async Task<IResult> HandleValidateVersion(
        HttpContext context,
        string packageId,
        int packageVersion,
        WorkflowPackageService service,
        CancellationToken cancellationToken)
        => await ExecuteVersionMutationAsync(
            context,
            async () =>
            {
                var result = await service.ValidateVersionAsync(packageId, packageVersion, context.User, cancellationToken)
                    .ConfigureAwait(false);
                return TypedResults.Ok(ApiResponse<WorkflowPackageValidationResult>.CreateSuccess(result));
            }).ConfigureAwait(false);

    private static async Task<IResult> HandleDryRunVersion(
        HttpContext context,
        string packageId,
        int packageVersion,
        WorkflowPackageService service,
        CancellationToken cancellationToken)
        => await ExecuteVersionMutationAsync(
            context,
            async () =>
            {
                var result = await service.DryRunVersionAsync(packageId, packageVersion, context.User, cancellationToken)
                    .ConfigureAwait(false);
                return TypedResults.Ok(ApiResponse<WorkflowDryRunResult>.CreateSuccess(result));
            }).ConfigureAwait(false);

    private static async Task<IResult> HandlePublishVersion(
        HttpContext context,
        string packageId,
        int packageVersion,
        PublishWorkflowPackageRequest request,
        WorkflowPackageService service,
        CancellationToken cancellationToken)
    {
        if (!WorkflowPackageRequestLimits.IsDefined(request.Target))
        {
            SetNoStore(context);
            return BadRequest(context, $"target value '{(int)request.Target}' is not defined.");
        }

        return await ExecuteVersionMutationAsync(
            context,
            async () =>
            {
                var publication = await service
                    .PublishVersionAsync(packageId, packageVersion, request, context.User, cancellationToken)
                    .ConfigureAwait(false);
                return TypedResults.Ok(ApiResponse<WorkflowPublication>.CreateSuccess(publication));
            }).ConfigureAwait(false);
    }

    private static async Task<IResult> HandleDeletePublication(
        HttpContext context,
        string publicationId,
        WorkflowPackageService service,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);
        try
        {
            var deleted = await service.DeletePublicationAsync(publicationId, cancellationToken).ConfigureAwait(false);
            return deleted is null
                ? NotFound(context, $"Workflow publication '{publicationId}' was not found.")
                : TypedResults.Ok(ApiResponse<WorkflowPublication>.CreateSuccess(deleted));
        }
        catch (WorkflowPublicationChangeInProgressException ex)
        {
            return Conflict(context, ex.Message);
        }
    }

    private static async Task<IResult> HandleSetPublicationStatus(
        HttpContext context,
        string publicationId,
        SetWorkflowPublicationStatusRequest request,
        WorkflowPackageService service,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);
        if (!WorkflowPackageRequestLimits.IsDefined(request.Status))
        {
            return BadRequest(context, $"status value '{(int)request.Status}' is not defined.");
        }

        try
        {
            var updated = await service.SetPublicationStatusAsync(publicationId, request.Status, cancellationToken).ConfigureAwait(false);
            return updated is null
                ? NotFound(context, $"Workflow publication '{publicationId}' was not found.")
                : TypedResults.Ok(ApiResponse<WorkflowPublication>.CreateSuccess(updated));
        }
        catch (InvalidOperationException ex) when (ex is WorkflowPublicationScheduleMissingException or WorkflowPublicationChangeInProgressException)
        {
            return Conflict(context, ex.Message);
        }
    }

    private static async Task<IResult> HandleListPublications(
        HttpContext context,
        WorkflowPackageService service,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);
        var publications = await service.ListPublicationsAsync(null, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(ApiResponse<WorkflowPublicationListResponse>.CreateSuccess(new WorkflowPublicationListResponse
        {
            Items = publications.ToArray()
        }));
    }

    private static async Task<IResult> HandleRunPublication(
        HttpContext context,
        string publicationId,
        RunWorkflowPublicationRequest? request,
        WorkflowPackageService service,
        CancellationToken cancellationToken)
        => await ExecuteVersionMutationAsync(
            context,
            async () =>
            {
                var result = await service
                    .RunPublicationAsync(
                        publicationId,
                        request ?? new RunWorkflowPublicationRequest(),
                        context.User,
                        cancellationToken)
                    .ConfigureAwait(false);
                return TypedResults.Created(
                    result.JobId == null
                        ? $"/api/v1/admin/operations/{result.WorkflowRunId}"
                        : $"/api/v1/admin/jobs/{result.JobId}",
                    ApiResponse<WorkflowPublicationRunResult>.CreateSuccess(result));
            }).ConfigureAwait(false);

    private static async Task<IResult> ExecuteVersionMutationAsync(
        HttpContext context,
        Func<Task<IResult>> action)
    {
        SetNoStore(context);
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (WorkflowPackageValidationException ex)
        {
            return Results.Json(
                ApiResponse<WorkflowPackageValidationResult>.Failure("Workflow package validation failed.", ex.Result),
                WorkflowPackagesJsonContext.Default.ApiResponseWorkflowPackageValidationResult,
                statusCode: StatusCodes.Status400BadRequest);
        }
        catch (KeyNotFoundException)
        {
            return NotFound(context, "The requested workflow package, version, or publication was not found.");
        }
        catch (GeoprocessingAuthorizationException ex)
        {
            var status = ex.RequiresAuthentication
                ? StatusCodes.Status401Unauthorized
                : StatusCodes.Status403Forbidden;
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                status,
                ProblemDetailsHelpers.GetTitle(status),
                ex.Message);
        }
        catch (GeoprocessingValidationException ex)
        {
            return BadRequest(context, ex.Message);
        }
        catch (WorkflowDefinitionValidationException ex)
        {
            return BadRequest(context, ex.Failures.Count > 0 ? string.Join("; ", ex.Failures) : ex.Message);
        }
        // A publication target whose durable store was never composed is refused with the
        // capability-unavailable receipt rather than a bare 503, so a terminal
        // agent can branch on `code`/`missingDependency` instead of parsing prose.
        catch (WorkflowPublicationDependencyUnavailableException)
        {
            return WorkflowPublicationUnavailable(context);
        }
        catch (GeoprocessingStoreUnavailableException ex)
        {
            return GeoprocessingProblemDetailsHelpers.StoreUnavailable(context, ex);
        }
        catch (GeoprocessingAdmissionException ex)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status429TooManyRequests,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status429TooManyRequests),
                ex.Message);
        }
        catch (GeoprocessingApprovalRequiredException ex)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status409Conflict,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status409Conflict),
                ex.Message);
        }
        catch (GeoprocessingIdempotencyConflictException ex)
        {
            return GeoprocessingProblemDetailsHelpers.IdempotencyConflict(context, ex);
        }
        catch (WorkflowPublicationChangeInProgressException ex)
        {
            return Conflict(context, ex.Message);
        }
        catch (WorkflowPublicationConflictException)
        {
            return Conflict(context, "A workflow publication with that identifier already exists.");
        }
        catch (WorkflowPackageGraphConflictException)
        {
            return Conflict(context, "The workflow package graph conflicts with an existing version.");
        }
        catch (InvalidOperationException ex)
        {
            return MapWorkflowInvalidOperationException(context, ex);
        }
    }

    internal static IResult MapWorkflowInvalidOperationException(HttpContext context, InvalidOperationException ex)
    {
        if (ResolveKnownWorkflowConflictDetail(ex) is { } safeDetail)
        {
            return Conflict(context, safeDetail);
        }

        LogEndpointFailure(context, "workflow.mutation", ex);
        return ProblemDetailsHelpers.CreateAdminProblem(
            context,
            StatusCodes.Status500InternalServerError,
            ProblemDetailsHelpers.GetTitle(StatusCodes.Status500InternalServerError),
            "The workflow package operation could not be completed.");
    }

    private static string? ResolveKnownWorkflowConflictDetail(InvalidOperationException ex)
    {
        var message = ex.Message;
        if (string.Equals(message, "Schedule publication requires a schedule declaration.", StringComparison.Ordinal))
        {
            return "Schedule publication requires a schedule declaration.";
        }

        if (message.StartsWith("Workflow publication '", StringComparison.Ordinal)
            && message.EndsWith("' is disabled.", StringComparison.Ordinal))
        {
            return "The workflow publication is disabled.";
        }

        if (message.StartsWith("Workflow publication '", StringComparison.Ordinal)
            && message.EndsWith("' was removed before its schedule could be armed.", StringComparison.Ordinal))
        {
            return "The workflow publication was removed before its schedule could be armed.";
        }

        return null;
    }

    private static string? ValidateSaveRequest(SaveWorkflowPackageRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return "Workflow package name is required.";
        }

        if (request.Graph is null)
        {
            return "Workflow package graph is required.";
        }

        return WorkflowPackageRequestLimits.FindMalformedGraphEntry(request.Graph)
            ?? WorkflowPackageRequestLimits.FindExceededLimit(request);
    }

    private static void LogEndpointFailure(HttpContext context, string operation, Exception ex)
    {
        var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("Honua.Server.Features.WorkflowPackages");
        if (logger is not null)
        {
            WorkflowPackageEndpointsLog.OperationFailed(logger, operation, ex);
        }
    }

    private static IResult Conflict(HttpContext context, string detail)
        => ProblemDetailsHelpers.CreateAdminProblem(
            context,
            StatusCodes.Status409Conflict,
            ProblemDetailsHelpers.GetTitle(StatusCodes.Status409Conflict),
            detail);

    private static IResult WorkflowPublicationUnavailable(HttpContext context)
        => ProblemDetailsHelpers.CreateCapabilityUnavailableProblem(
            context,
            CapabilityUnavailableCodes.DurableWorkflowPublicationDetail,
            CapabilityUnavailableCodes.WorkflowDefinitionStoreDependency,
            CapabilityUnavailableCodes.WorkflowDefinitionStoreRemediation,
            CapabilityUnavailableCodes.WorkflowDefinitionStoreRemediationRef,
            CapabilityUnavailableCodes.DurableJobsCapability);

    private static IResult BadRequest(HttpContext context, string detail)
        => ProblemDetailsHelpers.CreateAdminProblem(
            context,
            StatusCodes.Status400BadRequest,
            ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
            detail);

    private static IResult NotFound(HttpContext context, string detail)
        => ProblemDetailsHelpers.CreateAdminProblem(
            context,
            StatusCodes.Status404NotFound,
            ProblemDetailsHelpers.GetTitle(StatusCodes.Status404NotFound),
            detail);

    private static void SetNoStore(HttpContext context)
        => context.Response.Headers.CacheControl = "no-store";
}

internal static partial class WorkflowPackageEndpointsLog
{
    [LoggerMessage(EventId = 118520, Level = LogLevel.Error, Message = "Workflow package endpoint {Operation} failed.")]
    public static partial void OperationFailed(ILogger logger, string operation, Exception exception);
}
