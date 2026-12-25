// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;

namespace Honua.ControlPlane;

internal sealed record EcsTaskAddress(string ClusterArn, string TaskArn, string? ServiceName)
{
    public string Region => ClusterArn.Split(':')[3];

    public string? ServiceArn => ServiceName is null
        ? null
        : ClusterArn.Replace(":cluster/", ":service/", StringComparison.Ordinal) + "/" + ServiceName;

    // The metadata endpoint names the cluster by ARN or by short name; the task ARN carries the rest.
    internal static EcsTaskAddress? From(JsonElement task)
    {
        var cluster = Text(task, "Cluster");
        var taskArn = Text(task, "TaskARN");
        var parts = taskArn?.Split(':', 6) ?? [];
        if (cluster is null || taskArn is null || parts.Length != 6)
        {
            return null;
        }

        var clusterArn = cluster.StartsWith("arn:", StringComparison.Ordinal)
            ? cluster
            : string.Join(':', parts.Take(5)) + ":cluster/" + cluster;
        return new EcsTaskAddress(clusterArn, taskArn, Text(task, "ServiceName"));
    }

    private static string? Text(JsonElement task, string name)
        => task.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && value.GetString() is { Length: > 0 } text ? text : null;
}

internal interface IEcsServingTask
{
    // Null when this process does not run as an ECS task.
    Task<EcsTaskAddress?> GetAddressAsync(CancellationToken cancellationToken);
}

internal sealed class EcsServingTask : IEcsServingTask
{
    private static readonly HttpClient _metadata = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(5),
    };

    private EcsTaskAddress? _address;

    public async Task<EcsTaskAddress?> GetAddressAsync(CancellationToken cancellationToken)
        => _address ??= await ReadAsync(cancellationToken).ConfigureAwait(false);

    internal static async Task<EcsTaskAddress?> ReadAsync(CancellationToken cancellationToken)
    {
        var endpoint = Environment.GetEnvironmentVariable("ECS_CONTAINER_METADATA_URI_V4");
        if (!Uri.TryCreate(endpoint + "/task", UriKind.Absolute, out var taskEndpoint)
            || taskEndpoint.Scheme != Uri.UriSchemeHttp
            || taskEndpoint.Host != "169.254.170.2"
            || !taskEndpoint.IsDefaultPort
            || taskEndpoint.UserInfo.Length != 0)
        {
            return null;
        }

        using var stream = await _metadata.GetStreamAsync(taskEndpoint, cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        return EcsTaskAddress.From(document.RootElement);
    }
}
