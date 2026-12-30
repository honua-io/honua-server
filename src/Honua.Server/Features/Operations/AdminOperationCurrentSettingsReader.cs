// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Operations.Domain;

namespace Honua.Server.Features.Operations;

// Reads the live resource behind a paired admin *.get/*.set operation so proposal review shows current beside new values.
internal static partial class AdminOperationCurrentSettingsReader
{
    private sealed record EnrichmentTarget
    {
        public required AdminApiOperationCatalog.Definition GetDefinition { get; init; }

        public required OperationDescriptor SetDescriptor { get; init; }

        public required OperationRequest Request { get; init; }

        public required string BoundPath { get; init; }

        public required IHttpClientFactory HttpClientFactory { get; init; }
    }

    private sealed record CurrentSettingsFetch
    {
        public required IHttpClientFactory HttpClientFactory { get; init; }

        public required HttpContext Context { get; init; }

        public required OperationProposal Proposal { get; init; }

        public required string RelativePath { get; init; }
    }

    private static readonly string[] StoredDiffHeaderPrefixes =
        ["Mode: ", "Target operation: ", "Tenant: ", "connectionId: ", "serviceName: ", "field: "];

    public static async Task<IReadOnlyList<string>> EnrichDiffAsync(
        OperationProposal proposal,
        IReadOnlyList<string> storedDiff,
        HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(storedDiff);
        ArgumentNullException.ThrowIfNull(context);

        if (ResolveTarget(proposal, context) is not { } target)
        {
            return storedDiff;
        }

        var currentValues = await FetchCurrentValuesAsync(
                new CurrentSettingsFetch
                {
                    HttpClientFactory = target.HttpClientFactory,
                    Context = context,
                    Proposal = proposal,
                    RelativePath = target.BoundPath,
                },
                context.RequestAborted)
            .ConfigureAwait(false);

        var headerLines = ExtractHeaderLines(storedDiff);
        var settingsRequest = StripRouteTokens(target.Request, target.GetDefinition.Path);
        var changeContext = currentValues is not null
            ? new AdminOperationChangeContext { CurrentValues = currentValues }
            : new AdminOperationChangeContext { CurrentValuesUnavailable = true };
        var writer = new ReviewContentWriter();
        var comparisonLines = AdminOperationChangeComparison.BuildLines(
            new AdminOperationChangeComparisonRequest
            {
                Descriptor = target.SetDescriptor,
                Request = settingsRequest,
                Context = changeContext,
                FormatValue = (name, value, schema) => ShowWithoutCredentials(writer, name, AdminOperationReview.DisplayValue(name, value, schema)),
            });
        return [.. headerLines, .. comparisonLines.Select(ReviewText.Escape)];
    }

    private static string ShowWithoutCredentials(ReviewContentWriter writer, string name, string value)
    {
        try
        {
            return writer.ShowSettingValue(name, value);
        }
        catch (RegexMatchTimeoutException)
        {
            return CredentialText.Marker;
        }
    }

    private static EnrichmentTarget? ResolveTarget(OperationProposal proposal, HttpContext context)
    {
        if (proposal.Status is not (OperationProposalStatus.Planned or OperationProposalStatus.AwaitingApproval)
            || proposal.OperationId is not { } operationId
            || FindPairedGet(operationId) is not { } getDefinition
            || FindDescriptor(operationId) is not { } setDescriptor
            || context.Connection.LocalPort <= 0
            || context.RequestServices.GetService<IHttpClientFactory>() is not { } httpClientFactory
            || ReadPayload(proposal.Plan.ExecutionPayload) is not { } payload)
        {
            return null;
        }

        var request = payload.ToOperationRequest();
        return BindPath(getDefinition.Path, request) is { } path
            ? new EnrichmentTarget
            {
                GetDefinition = getDefinition,
                SetDescriptor = setDescriptor,
                Request = request,
                BoundPath = path,
                HttpClientFactory = httpClientFactory,
            }
            : null;
    }

    private static OperationRequest StripRouteTokens(OperationRequest request, string pathTemplate)
    {
        var routeTokens = ExtractRouteTokens(pathTemplate);
        return routeTokens.Count == 0
            ? request
            : request with
            {
                Parameters = request.Parameters
                    .Where(pair => !routeTokens.Contains(pair.Key))
                    .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal),
            };
    }

    internal static HashSet<string> ExtractRouteTokens(string template)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        var start = template.IndexOf('{', StringComparison.Ordinal);
        while (start >= 0)
        {
            var end = template.IndexOf('}', start + 1);
            if (end < 0)
            {
                break;
            }

            tokens.Add(template[(start + 1)..end]);
            start = template.IndexOf('{', end + 1);
        }

        return tokens;
    }

    internal static AdminApiOperationCatalog.Definition? FindPairedGet(string setOperationId)
    {
        if (!setOperationId.EndsWith(".set", StringComparison.Ordinal))
        {
            return null;
        }

        var setDefinition = AdminApiOperationCatalog.Definitions
            .FirstOrDefault(definition => string.Equals(definition.OperationId, setOperationId, StringComparison.Ordinal));
        if (setDefinition is null || setDefinition.RawBody)
        {
            return null;
        }

        var getOperationId = string.Concat(setOperationId.AsSpan(0, setOperationId.Length - ".set".Length), ".get");
        return AdminApiOperationCatalog.Definitions.FirstOrDefault(definition =>
            string.Equals(definition.OperationId, getOperationId, StringComparison.Ordinal)
            && definition.Method == HttpMethod.Get
            && string.Equals(definition.Path, setDefinition.Path, StringComparison.Ordinal));
    }

    internal static Dictionary<string, string?>? ParseCurrentObject(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || ResolveSettingsObject(document.RootElement) is not { } settingsObject)
            {
                return null;
            }

            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var property in settingsObject.EnumerateObject())
            {
                values[property.Name] = property.Value.ValueKind switch
                {
                    JsonValueKind.String => property.Value.GetString(),
                    JsonValueKind.Null => null,
                    _ => property.Value.GetRawText(),
                };
            }

            return values;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonElement? ResolveSettingsObject(JsonElement root)
    {
        if (!root.TryGetProperty("success", out var successProperty)
            || successProperty.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return root;
        }

        if (root.TryGetProperty("data", out var dataProperty))
        {
            return successProperty.ValueKind == JsonValueKind.True
                && dataProperty.ValueKind == JsonValueKind.Object
                ? dataProperty
                : null;
        }

        return successProperty.ValueKind == JsonValueKind.False
            || root.TryGetProperty("message", out _)
            || root.TryGetProperty("timestamp", out _)
            ? null
            : root;
    }

    private static OperationDescriptor? FindDescriptor(string operationId)
        => AdminApiOperationCatalog.Descriptors
            .FirstOrDefault(descriptor => string.Equals(descriptor.OperationId, operationId, StringComparison.Ordinal));

    private static AdminApiOperationApprovalPayload? ReadPayload(string? executionPayload)
    {
        if (string.IsNullOrWhiteSpace(executionPayload))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(
                executionPayload,
                AdminApiOperationApprovalJsonContext.Default.AdminApiOperationApprovalPayload);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? BindPath(string template, OperationRequest request)
    {
        var path = template;
        var start = path.IndexOf('{', StringComparison.Ordinal);
        while (start >= 0)
        {
            var end = path.IndexOf('}', start + 1);
            if (end < 0)
            {
                return null;
            }

            var token = path[(start + 1)..end];
            var value = token switch
            {
                "connectionId" => request.ConnectionId ?? request.Parameters.GetValueOrDefault(token),
                "serviceName" => request.ServiceName ?? request.Parameters.GetValueOrDefault(token),
                _ => request.Parameters.GetValueOrDefault(token),
            };
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            path = string.Concat(path.AsSpan(0, start), Uri.EscapeDataString(value), path.AsSpan(end + 1));
            start = path.IndexOf('{', StringComparison.Ordinal);
        }

        return path;
    }

    private static List<string> ExtractHeaderLines(IReadOnlyList<string> storedDiff)
        => storedDiff
            .TakeWhile(static line => StoredDiffHeaderPrefixes.Any(prefix => line.StartsWith(prefix, StringComparison.Ordinal)))
            .ToList();
}
