// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Configuration;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal sealed partial class ODataBatchHandler
{
    private const string AbsoluteBatchRequestUrlMessage = "A batch request URL must address this service.";
    private const string ODataProtocol = "OData";

    private readonly IFeatureWriter _featureWriter;
    private readonly IGeometryService _geometryService;
    private readonly ICrsRegistry _crsRegistry;
    private readonly FeatureMutationValidator _mutationValidator;
    private readonly EditLimits _editLimits;
    private readonly IETagService _etagService;
    private readonly IEditParameterAdapter<ODataEditRequest> _editParameterAdapter;
    private readonly IEditProcessor _editProcessor;
    private readonly Honua.Infrastructure.Events.FeatureMutationEventService _mutationEventService;
    private readonly ILogger _logger;
    private readonly Dictionary<int, AxisOrder> _axisOrderCache = new();

    public ODataBatchHandler(
        ODataBatchDependencies dependencies,
        IETagService etagService,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        _featureWriter = dependencies.FeatureWriter;
        _geometryService = dependencies.GeometryService;
        _crsRegistry = dependencies.CrsRegistry;
        _mutationValidator = dependencies.MutationValidator;
        _editLimits = dependencies.EditLimits;
        _etagService = etagService ?? throw new ArgumentNullException(nameof(etagService));
        _editParameterAdapter = dependencies.EditParameterAdapter;
        _editProcessor = dependencies.EditProcessor;
        _mutationEventService = dependencies.MutationEventService;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    private sealed record ODataBatchLayerContext
    {
        public required int PublicLayerId { get; init; }
        public required int StorageLayerId { get; init; }
        public required int Srid { get; init; }
        public MetadataV2Layer? Publication { get; init; }
        public required MetadataV2Object Resource { get; init; }
        public MetadataV2Service? Service { get; init; }
        public required IFeatureReader Reader { get; init; }
        public MetadataV2Object? CallerSchema { get; init; }
    }

    internal readonly record struct BatchExecutionResult(
        ODataBatchResponse Response,
        ImmutableArray<ODataBatchRequestItem> ResolvedRequests);

    private sealed record BatchRun(HttpContext Context, string BaseUrl)
    {
        public bool StopOnError { get; init; }

        public List<ODataBatchResponseItem> Responses { get; } = [];

        public Dictionary<string, ODataBatchResponseItem> ResponsesById { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, bool> GroupSucceeded { get; } = new(StringComparer.Ordinal);

        public List<ODataBatchRequestItem> ResolvedRequests { get; } = [];

        public void Record(ODataBatchResponseItem response)
        {
            Responses.Add(response);
            ResponsesById[response.Id] = response;
        }
    }

    private sealed record BatchSegment(string? AtomicityGroup, ImmutableArray<ODataBatchRequestItem> Requests)
    {
        public bool GroupIsSplit { get; init; }
    }

    // Both batch formats run requests in request order: a multipart batch requires it, and a JSON
    // batch only lets dependsOn name preceding requests and keeps each atomicity group adjacent.
    public async Task<ODataBatchResponse> ProcessBatchAsync(
        HttpContext context,
        ODataBatchRequest batchRequest,
        string baseUrl,
        CancellationToken cancellationToken)
    {
        return (await ProcessBatchWithResolvedRequestsAsync(context, batchRequest, baseUrl, cancellationToken)).Response;
    }

    internal async Task<BatchExecutionResult> ProcessBatchWithResolvedRequestsAsync(
        HttpContext context,
        ODataBatchRequest batchRequest,
        string baseUrl,
        CancellationToken cancellationToken)
    {
        var run = new BatchRun(context, baseUrl) { StopOnError = batchRequest.StopOnError };
        var ownAddress = new ODataBatchOwnAddress(context.Request, baseUrl);
        var requests = batchRequest.Requests
            .Select(request => request with { Headers = WithInheritedVersions(request.Headers, context.Request.Headers) })
            .Select(request => request.Url is null ? request : request with { Url = ownAddress.ToLocalUrl(request.Url) })
            .ToImmutableArray();
        foreach (var segment in SplitIntoSegments(requests))
        {
            var failed = segment.AtomicityGroup is null
                ? await ProcessNonAtomicSegmentAsync(run, segment.Requests, cancellationToken)
                : await ProcessAtomicSegmentAndRecordAsync(run, segment, cancellationToken);
            if (run.StopOnError && failed)
            {
                break;
            }
        }

        return new BatchExecutionResult(
            new ODataBatchResponse
            {
                Responses = run.Responses.ToArray()
            },
            run.ResolvedRequests.ToImmutableArray());
    }

    private async Task<bool> ProcessAtomicSegmentAndRecordAsync(
        BatchRun run, BatchSegment segment, CancellationToken cancellationToken)
    {
        run.ResolvedRequests.AddRange(segment.Requests);
        var segmentRequestsById = BuildRequestQueueById(segment.Requests);
        var groupResponses = await ProcessAtomicSegmentAsync(run, segment, cancellationToken);
        var allSucceeded = true;
        foreach (var response in groupResponses)
        {
            if (response.Status >= 400)
            {
                allSucceeded = false;
            }

            run.Record(response with
            {
                AtomicityGroup = segment.AtomicityGroup,
                ResolvedRequest = DequeueRequest(segmentRequestsById, response.Id)
            });
        }

        run.GroupSucceeded[segment.AtomicityGroup!] = allSucceeded;
        return !allSucceeded;
    }

    internal static Dictionary<string, Queue<ODataBatchRequestItem>> BuildRequestQueueById(
        ImmutableArray<ODataBatchRequestItem> requests)
    {
        var queues = new Dictionary<string, Queue<ODataBatchRequestItem>>(StringComparer.Ordinal);
        foreach (var request in requests)
        {
            if (request.Id is null)
            {
                continue;
            }

            if (!queues.TryGetValue(request.Id, out var queue))
            {
                queue = new Queue<ODataBatchRequestItem>();
                queues[request.Id] = queue;
            }

            queue.Enqueue(request);
        }

        return queues;
    }

    internal static ODataBatchRequestItem? DequeueRequest(
        Dictionary<string, Queue<ODataBatchRequestItem>> queues,
        string? requestId)
    {
        if (requestId is null || !queues.TryGetValue(requestId, out var queue) || queue.Count == 0)
        {
            return null;
        }

        return queue.Dequeue();
    }

    // A group split by other requests is refused whole, before any of its parts run.
    private static List<BatchSegment> SplitIntoSegments(ImmutableArray<ODataBatchRequestItem> requests)
    {
        var segments = new List<BatchSegment>();
        foreach (var request in requests)
        {
            if (segments.Count > 0 && segments[^1].AtomicityGroup == request.AtomicityGroup)
            {
                segments[^1] = segments[^1] with { Requests = segments[^1].Requests.Add(request) };
                continue;
            }

            segments.Add(new BatchSegment(request.AtomicityGroup, [request]));
        }

        var splitGroups = segments.Where(static segment => segment.AtomicityGroup is not null)
            .GroupBy(static segment => segment.AtomicityGroup, StringComparer.Ordinal)
            .Where(static group => group.Count() > 1)
            .Select(static group => group.Key)
            .ToHashSet(StringComparer.Ordinal);
        return [.. segments.Select(segment => segment with
        {
            GroupIsSplit = segment.AtomicityGroup is { } group && splitGroups.Contains(group),
        })];
    }

    private async Task<ImmutableArray<ODataBatchResponseItem>> ProcessAtomicSegmentAsync(
        BatchRun run, BatchSegment segment, CancellationToken cancellationToken)
    {
        if (segment.GroupIsSplit)
        {
            return [.. segment.Requests.Select(request => CreateErrorResponse(
                request.Id, 400, "InvalidRequest", $"Requests in atomicity group '{segment.AtomicityGroup}' must be adjacent."))];
        }

        return HasDependencies(segment.Requests)
            ? [.. CreateAtomicDependencyErrors(segment.Requests)]
            : await ProcessAtomicGroupAsync(run.Context, segment.Requests, run.BaseUrl, cancellationToken);
    }

    private async Task<bool> ProcessNonAtomicSegmentAsync(
        BatchRun run, ImmutableArray<ODataBatchRequestItem> requests, CancellationToken cancellationToken)
    {
        var anyFailed = false;
        var dependencyOrder = OrderRequestsByDependencies(requests, run.ResponsesById, run.GroupSucceeded.Keys);
        foreach (var request in requests.DistinctBy(static request => request.Id, StringComparer.Ordinal))
        {
            if (dependencyOrder.ErrorsById.TryGetValue(request.Id, out var dependencyError))
            {
                run.Record(dependencyError with { ResolvedRequest = request });
                anyFailed = true;
            }
        }

        if (run.StopOnError && anyFailed)
        {
            return true;
        }

        foreach (var request in dependencyOrder.OrderedRequests)
        {
            var response = await ProcessOrderedRequestAsync(run, request, cancellationToken);
            run.Record(response);
            if (response.Status >= 400)
            {
                anyFailed = true;
                if (run.StopOnError)
                {
                    break;
                }
            }
        }

        return anyFailed;
    }

    private async Task<ODataBatchResponseItem> ProcessOrderedRequestAsync(
        BatchRun run, ODataBatchRequestItem request, CancellationToken cancellationToken)
    {
        if (request.If.HasValue && request.If.Value.ValueKind is not (System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined))
        {
            run.ResolvedRequests.Add(request);
            return CreateErrorResponse(
                request.Id,
                400,
                "InvalidRequest",
                "Conditional 'if' members in batch requests are not supported.") with
            {
                ResolvedRequest = request
            };
        }

        var failedDependency = request.DependsOn?.FirstOrDefault(dependency =>
            (run.ResponsesById.TryGetValue(dependency, out var dependencyResponse) && dependencyResponse.Status >= 400)
            || (run.GroupSucceeded.TryGetValue(dependency, out var succeeded) && !succeeded));
        if (!string.IsNullOrWhiteSpace(failedDependency))
        {
            run.ResolvedRequests.Add(request);
            return CreateErrorResponse(
                request.Id,
                424,
                "DependencyFailed",
                $"Request depends on failed request id '{failedDependency}'.") with
            {
                ResolvedRequest = request
            };
        }

        if (!TryResolveContentIdReferences(request, run.ResponsesById, out var resolvedRequest, out var resolutionError))
        {
            run.ResolvedRequests.Add(request);
            return CreateErrorResponse(
                request.Id,
                400,
                "InvalidRequest",
                resolutionError ?? "Invalid Content-ID reference.") with
            {
                ResolvedRequest = request
            };
        }

        run.ResolvedRequests.Add(resolvedRequest);
        var response = await ProcessSingleRequestAsync(run.Context, resolvedRequest, run.BaseUrl, cancellationToken);
        return response with { ResolvedRequest = resolvedRequest };
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 3100, Level = LogLevel.Warning, Message = "Batch request {RequestId} failed to parse.")]
        public static partial void BatchRequestParseFailed(ILogger logger, string requestId, Exception exception);

        [LoggerMessage(EventId = 3102, Level = LogLevel.Error, Message = "Batch atomic group failed.")]
        public static partial void BatchAtomicGroupFailed(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 3103, Level = LogLevel.Warning, Message = "Batch single request {RequestId} failed.")]
        public static partial void BatchSingleRequestFailed(ILogger logger, string requestId, Exception exception);
    }
}
