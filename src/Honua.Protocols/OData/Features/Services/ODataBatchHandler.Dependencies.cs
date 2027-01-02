// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal sealed partial class ODataBatchHandler
{
    private static bool HasDependencies(ImmutableArray<ODataBatchRequestItem> requests)
        => requests.Any(r => r.DependsOn is { Length: > 0 });

    private static string? FindDuplicateRequestId(ImmutableArray<ODataBatchRequestItem> requests)
        => requests.GroupBy(static request => request.Id, StringComparer.Ordinal)
            .FirstOrDefault(static group => group.Count() > 1)?.Key;

    private static List<ODataBatchResponseItem> CreateAtomicDependencyErrors(
        ImmutableArray<ODataBatchRequestItem> requests)
    {
        const string message = "dependsOn is not supported for atomicity groups.";
        return requests.Select(r => CreateErrorResponse(r.Id, 400, "InvalidRequest", message)).ToList();
    }

    // Earlier segments of the batch have already answered the ids in completed, so a request may depend
    // on them. Generated ids of parts without a Content-ID can repeat a client id from another segment.
    internal static DependencyOrderResult OrderRequestsByDependencies(
        ImmutableArray<ODataBatchRequestItem> requests,
        Dictionary<string, ODataBatchResponseItem> completed,
        IEnumerable<string>? completedGroups = null)
    {
        var graph = new DependencyGraph(requests, completed, completedGroups);
        graph.IndexRequests();
        graph.ValidateAndLinkDependencies();
        graph.PropagateInvalidDependencies();
        return graph.TopologicalSort();
    }

    private sealed class DependencyGraph(
        ImmutableArray<ODataBatchRequestItem> requests,
        Dictionary<string, ODataBatchResponseItem> completed,
        IEnumerable<string>? completedGroups)
    {
        private readonly HashSet<string>? _groupSet = completedGroups is null
            ? null
            : new HashSet<string>(completedGroups, StringComparer.Ordinal);
        private readonly Dictionary<string, ODataBatchResponseItem> _errorsById = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ODataBatchRequestItem> _requestById = new(StringComparer.Ordinal);
        private readonly List<string> _orderedIds = new(requests.Length);
        private readonly HashSet<string> _invalid = new(StringComparer.Ordinal);
        private readonly Queue<string> _invalidQueue = new();
        private readonly Dictionary<string, List<string>> _dependents = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _indegree = new(StringComparer.Ordinal);

        public void IndexRequests()
        {
            foreach (var request in requests)
            {
                if (!_requestById.TryAdd(request.Id, request))
                {
                    MarkInvalid(request.Id, $"Duplicate request id '{request.Id}'.");
                    continue;
                }

                _orderedIds.Add(request.Id);
                _indegree[request.Id] = 0;
                _dependents[request.Id] = [];
            }
        }

        public void ValidateAndLinkDependencies()
        {
            foreach (var request in requests)
            {
                if (_invalid.Contains(request.Id) || request.DependsOn is not { Length: > 0 } deps)
                {
                    continue;
                }

                LinkRequestDependencies(request.Id, deps);
            }
        }

        private void LinkRequestDependencies(string requestId, string[] deps)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var dependencyId in deps)
            {
                if (!seen.Add(dependencyId))
                {
                    continue;
                }

                if (DescribeDependencyError(requestId, dependencyId) is { } error)
                {
                    MarkInvalid(requestId, error);
                    return;
                }

                if (_requestById.ContainsKey(dependencyId))
                {
                    _indegree[requestId]++;
                    _dependents[dependencyId].Add(requestId);
                }
            }
        }

        private string? DescribeDependencyError(string requestId, string dependencyId)
        {
            if (string.IsNullOrWhiteSpace(dependencyId))
            {
                return "dependsOn contains an empty request id.";
            }

            if (string.Equals(dependencyId, requestId, StringComparison.Ordinal))
            {
                return "dependsOn cannot reference the same request id.";
            }

            var known = _requestById.ContainsKey(dependencyId)
                || completed.ContainsKey(dependencyId)
                || _groupSet?.Contains(dependencyId) == true;
            return !known
                ? $"dependsOn references unknown request id '{dependencyId}'."
                : _invalid.Contains(dependencyId)
                    ? $"dependsOn references invalid request id '{dependencyId}'."
                    : null;
        }

        public void PropagateInvalidDependencies()
        {
            while (_invalidQueue.Count > 0)
            {
                var failedId = _invalidQueue.Dequeue();
                if (!_dependents.TryGetValue(failedId, out var children))
                {
                    continue;
                }

                foreach (var childId in children)
                {
                    if (!_invalid.Contains(childId))
                    {
                        MarkInvalid(childId, $"dependsOn references invalid request id '{failedId}'.");
                    }
                }
            }
        }

        public DependencyOrderResult TopologicalSort()
        {
            var validIds = _orderedIds.Where(id => !_invalid.Contains(id)).ToList();
            var queue = new Queue<string>(validIds.Where(id => _indegree[id] == 0));
            var ordered = new List<ODataBatchRequestItem>(validIds.Count);
            var processed = new HashSet<string>(StringComparer.Ordinal);
            while (queue.Count > 0)
            {
                var id = queue.Dequeue();
                processed.Add(id);
                ordered.Add(_requestById[id]);
                EnqueueReadyDependents(id, queue);
            }

            foreach (var id in validIds.Where(id => !processed.Contains(id)))
            {
                _errorsById[id] = CreateErrorResponse(id, 400, "InvalidRequest", "dependsOn contains a cyclic dependency.");
            }

            return new DependencyOrderResult(ordered.ToImmutableArray(), _errorsById);
        }

        private void EnqueueReadyDependents(string id, Queue<string> queue)
        {
            foreach (var dependent in _dependents[id].Where(child => !_invalid.Contains(child)))
            {
                _indegree[dependent]--;
                if (_indegree[dependent] == 0)
                {
                    queue.Enqueue(dependent);
                }
            }
        }

        private void MarkInvalid(string requestId, string message)
        {
            _errorsById[requestId] = CreateErrorResponse(requestId, 400, "InvalidRequest", message);
            if (_invalid.Add(requestId))
            {
                _invalidQueue.Enqueue(requestId);
            }
        }
    }

    internal sealed record DependencyOrderResult(
        ImmutableArray<ODataBatchRequestItem> OrderedRequests,
        Dictionary<string, ODataBatchResponseItem> ErrorsById);

    internal static bool TryResolveContentIdReferences(
        ODataBatchRequestItem request,
        IReadOnlyDictionary<string, ODataBatchResponseItem> responsesById,
        out ODataBatchRequestItem resolvedRequest,
        out string? errorMessage)
    {
        errorMessage = null;
        if (!TryResolveRequestUrl(request.Url, responsesById, out var resolvedUrl, out errorMessage))
        {
            resolvedRequest = request;
            return false;
        }

        if (!TryResolveBodyReferences(request.Body, responsesById, out var resolvedBody, out errorMessage))
        {
            resolvedRequest = request;
            return false;
        }

        resolvedRequest = request with { Url = resolvedUrl, Body = resolvedBody };

        return true;
    }

    private static bool TryResolveRequestUrl(
        string url,
        IReadOnlyDictionary<string, ODataBatchResponseItem> responsesById,
        out string resolvedUrl,
        out string? errorMessage)
    {
        resolvedUrl = url ?? string.Empty;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(url))
        {
            errorMessage = "Batch request URL cannot be null or empty.";
            return false;
        }

        var trimmed = url.Trim();
        if (!trimmed.StartsWith('$'))
        {
            return TryNormalizeClientBatchTargetUrl(trimmed, out resolvedUrl, out errorMessage);
        }

        var delimiterIndex = trimmed.IndexOfAny(['/', '?']);
        var referenceId = delimiterIndex >= 0 ? trimmed[1..delimiterIndex] : trimmed[1..];
        var suffix = delimiterIndex >= 0 ? trimmed[delimiterIndex..] : string.Empty;

        if (!TryResolveContentIdTarget(referenceId, responsesById, out var targetUrl, out errorMessage))
        {
            return false;
        }

        resolvedUrl = $"{NormalizeBatchTargetUrl(targetUrl)}{suffix}";
        return true;
    }

    private static bool TryResolveBodyReferences(
        Dictionary<string, object?>? body,
        IReadOnlyDictionary<string, ODataBatchResponseItem> responsesById,
        out Dictionary<string, object?>? resolvedBody,
        out string? errorMessage)
    {
        errorMessage = null;
        if (body == null)
        {
            resolvedBody = null;
            return true;
        }

        resolvedBody = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in body)
        {
            var resolution = IsODataContentIdReferenceProperty(key)
                ? ResolveReferenceBodyValue(value, responsesById)
                : ResolveNestedBodyValue(value, responsesById);
            if (!resolution.Succeeded)
            {
                errorMessage = resolution.ErrorMessage;
                return false;
            }

            resolvedBody[key] = resolution.Value;
        }

        return true;
    }

    private enum BodyValueResolutionStatus
    {
        Unchanged,
        Resolved,
        Failed
    }

    private readonly record struct BodyValueResolution
    {
        public required BodyValueResolutionStatus Status { get; init; }
        public object? Value { get; init; }
        public string? ErrorMessage { get; init; }

        public bool Succeeded => Status != BodyValueResolutionStatus.Failed;
        public bool Changed => Status == BodyValueResolutionStatus.Resolved;

        public static BodyValueResolution Unchanged(object? value)
            => new() { Status = BodyValueResolutionStatus.Unchanged, Value = value };

        public static BodyValueResolution Resolved(object? value)
            => new() { Status = BodyValueResolutionStatus.Resolved, Value = value };

        public static BodyValueResolution Failed(string error)
            => new() { Status = BodyValueResolutionStatus.Failed, ErrorMessage = error };
    }

    private static bool IsODataContentIdReferenceProperty(string propertyName)
        => propertyName.Equals("@odata.id", StringComparison.OrdinalIgnoreCase) ||
           propertyName.EndsWith("@odata.bind", StringComparison.OrdinalIgnoreCase);

    private static BodyValueResolution ResolveReferenceBodyValue(
        object? value,
        IReadOnlyDictionary<string, ODataBatchResponseItem> responsesById)
        => value switch
        {
            JsonElement element => ResolveJsonReferenceValue(element, responsesById),
            string stringValue => ResolveReferenceString(stringValue, responsesById),
            IDictionary<string, object?> dictionary => ResolveDictionaryBodyValue(dictionary, responsesById),
            IEnumerable<object?> list => ResolveReferenceListBodyValue(list, responsesById),
            _ => BodyValueResolution.Unchanged(value)
        };

    private static BodyValueResolution ResolveNestedBodyValue(
        object? value,
        IReadOnlyDictionary<string, ODataBatchResponseItem> responsesById)
        => value switch
        {
            JsonElement element => ResolveJsonContainerValue(element, responsesById),
            IDictionary<string, object?> dictionary => ResolveDictionaryBodyValue(dictionary, responsesById),
            IEnumerable<object?> list => ResolveNestedListBodyValue(list, responsesById),
            _ => BodyValueResolution.Unchanged(value)
        };

    private static BodyValueResolution ResolveDictionaryBodyValue(
        IDictionary<string, object?> dictionary,
        IReadOnlyDictionary<string, ODataBatchResponseItem> responsesById)
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, nestedValue) in dictionary)
        {
            var resolution = IsODataContentIdReferenceProperty(key)
                ? ResolveReferenceBodyValue(nestedValue, responsesById)
                : ResolveNestedBodyValue(nestedValue, responsesById);
            if (!resolution.Succeeded)
            {
                return resolution;
            }

            result[key] = resolution.Value;
        }

        return BodyValueResolution.Resolved(result);
    }

    private static BodyValueResolution ResolveReferenceListBodyValue(
        IEnumerable<object?> list,
        IReadOnlyDictionary<string, ODataBatchResponseItem> responsesById)
    {
        var resolvedItems = new List<object?>();
        foreach (var item in list)
        {
            var resolution = ResolveReferenceBodyValue(item, responsesById);
            if (!resolution.Succeeded)
            {
                return resolution;
            }

            resolvedItems.Add(resolution.Value);
        }

        return BodyValueResolution.Resolved(resolvedItems.ToArray());
    }

    private static BodyValueResolution ResolveNestedListBodyValue(
        IEnumerable<object?> list,
        IReadOnlyDictionary<string, ODataBatchResponseItem> responsesById)
    {
        var resolvedItems = new List<object?>();
        foreach (var item in list)
        {
            var resolution = ResolveNestedBodyValue(item, responsesById);
            if (!resolution.Succeeded)
            {
                return resolution;
            }

            resolvedItems.Add(resolution.Value);
        }

        return BodyValueResolution.Resolved(resolvedItems.ToArray());
    }

    private static BodyValueResolution ResolveJsonReferenceValue(
        JsonElement element,
        IReadOnlyDictionary<string, ODataBatchResponseItem> responsesById)
        => element.ValueKind switch
        {
            JsonValueKind.String when element.GetString() is { } text =>
                ResolveJsonStringReference(element, text, responsesById),
            JsonValueKind.Object => ResolveJsonObject(element, responsesById),
            JsonValueKind.Array => ResolveJsonReferenceArray(element, responsesById),
            _ => BodyValueResolution.Unchanged(element)
        };

    private static BodyValueResolution ResolveJsonContainerValue(
        JsonElement element,
        IReadOnlyDictionary<string, ODataBatchResponseItem> responsesById)
        => element.ValueKind switch
        {
            JsonValueKind.Object => ResolveJsonObject(element, responsesById),
            JsonValueKind.Array => ResolveJsonContainerArray(element, responsesById),
            _ => BodyValueResolution.Unchanged(element)
        };

    private static BodyValueResolution ResolveJsonStringReference(
        JsonElement originalElement,
        string text,
        IReadOnlyDictionary<string, ODataBatchResponseItem> responsesById)
    {
        var resolution = ResolveReferenceString(text, responsesById);
        if (!resolution.Succeeded)
        {
            return resolution;
        }

        return resolution.Changed ? resolution : BodyValueResolution.Unchanged(originalElement);
    }

    private static BodyValueResolution ResolveJsonObject(
        JsonElement element,
        IReadOnlyDictionary<string, ODataBatchResponseItem> responsesById)
    {
        var changed = false;
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in element.EnumerateObject())
        {
            var resolution = IsODataContentIdReferenceProperty(property.Name)
                ? ResolveJsonReferenceValue(property.Value, responsesById)
                : ResolveJsonContainerValue(property.Value, responsesById);
            if (!resolution.Succeeded)
            {
                return resolution;
            }

            changed |= resolution.Changed;
            result[property.Name] = resolution.Value;
        }

        return changed ? BodyValueResolution.Resolved(result) : BodyValueResolution.Unchanged(element);
    }

    private static BodyValueResolution ResolveJsonReferenceArray(
        JsonElement element,
        IReadOnlyDictionary<string, ODataBatchResponseItem> responsesById)
    {
        var changed = false;
        var items = new List<object?>();
        foreach (var item in element.EnumerateArray())
        {
            var resolution = ResolveJsonReferenceValue(item, responsesById);
            if (!resolution.Succeeded)
            {
                return resolution;
            }

            changed |= resolution.Changed;
            items.Add(resolution.Value);
        }

        return changed ? BodyValueResolution.Resolved(items.ToArray()) : BodyValueResolution.Unchanged(element);
    }

    private static BodyValueResolution ResolveJsonContainerArray(
        JsonElement element,
        IReadOnlyDictionary<string, ODataBatchResponseItem> responsesById)
    {
        var changed = false;
        var items = new List<object?>();
        foreach (var item in element.EnumerateArray())
        {
            var resolution = ResolveJsonContainerValue(item, responsesById);
            if (!resolution.Succeeded)
            {
                return resolution;
            }

            changed |= resolution.Changed;
            items.Add(resolution.Value);
        }

        return changed ? BodyValueResolution.Resolved(items.ToArray()) : BodyValueResolution.Unchanged(element);
    }

    private static BodyValueResolution ResolveReferenceString(
        string stringValue,
        IReadOnlyDictionary<string, ODataBatchResponseItem> responsesById)
    {
        if (!stringValue.StartsWith('$') ||
            stringValue.Contains('/', StringComparison.Ordinal) ||
            stringValue.Contains('?', StringComparison.Ordinal))
        {
            return BodyValueResolution.Unchanged(stringValue);
        }

        return TryResolveContentIdTarget(stringValue[1..], responsesById, out var targetUrl, out var errorMessage)
            ? BodyValueResolution.Resolved(targetUrl)
            : BodyValueResolution.Failed(errorMessage ?? "Invalid Content-ID reference.");
    }

    private static bool TryResolveContentIdTarget(
        string referenceId,
        IReadOnlyDictionary<string, ODataBatchResponseItem> responsesById,
        out string targetUrl,
        out string? errorMessage)
    {
        targetUrl = string.Empty;
        errorMessage = null;

        if (!responsesById.TryGetValue(referenceId, out var referencedResponse))
        {
            errorMessage = $"Unknown Content-ID reference '${referenceId}'.";
            return false;
        }

        if (referencedResponse.Status >= 400)
        {
            errorMessage = $"Content-ID reference '${referenceId}' points to a failed request.";
            return false;
        }

        if (referencedResponse.Headers != null &&
            (referencedResponse.Headers.TryGetValue("EntityId", out var entityId) ||
             referencedResponse.Headers.TryGetValue("OData-EntityId", out entityId)) &&
            !string.IsNullOrWhiteSpace(entityId))
        {
            targetUrl = NormalizeBatchTargetUrl(entityId);
            return true;
        }

        if (referencedResponse.Headers != null &&
            referencedResponse.Headers.TryGetValue("Location", out var location) &&
            !string.IsNullOrWhiteSpace(location))
        {
            targetUrl = NormalizeBatchTargetUrl(location);
            return true;
        }

        if (ToJsonObject(referencedResponse.Body) is { } body &&
            body.TryGetProperty("LayerId", out var layerId) &&
            body.TryGetProperty("ObjectId", out var objectId))
        {
            targetUrl = $"/odata/Features(LayerId={layerId},ObjectId={objectId})";
            return true;
        }

        errorMessage = $"Content-ID reference '${referenceId}' does not identify an entity resource.";
        return false;
    }

    private static JsonElement? ToJsonObject(object? body) => body switch
    {
        JsonElement { ValueKind: JsonValueKind.Object } element => element,
        Dictionary<string, object?> dictionary => JsonSerializer.SerializeToElement(dictionary, ODataJsonContext.Default.DictionaryStringObject),
        _ => null
    };
}
