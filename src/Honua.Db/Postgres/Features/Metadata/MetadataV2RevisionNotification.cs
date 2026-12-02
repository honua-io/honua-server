// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Db.Postgres.Features.Metadata;

internal enum MetadataV2RevisionChangeKind
{
    Publish,
    Activate,
}

internal sealed record MetadataV2RevisionScope(string Schema, string Environment);

internal sealed record MetadataV2RevisionNotification
{
    internal const string ChannelName = "honua_metadata_v2_revision";
    private const char Separator = '|';
    private const string PublishCode = "P";
    private const string ActivateCode = "A";

    internal required long Revision { get; init; }

    internal string? Etag { get; init; }

    internal MetadataV2RevisionScope? Scope { get; init; }

    internal MetadataV2RevisionChangeKind Kind { get; init; } = MetadataV2RevisionChangeKind.Publish;

    internal static MetadataV2RevisionNotification ForPublish(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2RevisionScope scope)
        => new()
        {
            Revision = snapshot.Graph.Revision,
            Etag = snapshot.Etag,
            Scope = scope,
            Kind = MetadataV2RevisionChangeKind.Publish,
        };

    internal static MetadataV2RevisionNotification ForActivation(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2RevisionScope scope)
        => new()
        {
            Revision = snapshot.Graph.Revision,
            Etag = snapshot.Etag,
            Scope = scope,
            Kind = MetadataV2RevisionChangeKind.Activate,
        };

    internal string FormatPayload()
    {
        var kindCode = Kind == MetadataV2RevisionChangeKind.Activate ? ActivateCode : PublishCode;
        var etag = Etag ?? string.Empty;
        var schema = Scope?.Schema ?? string.Empty;
        var environment = Scope?.Environment ?? string.Empty;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{Revision}{Separator}{kindCode}{Separator}{etag}{Separator}{schema}{Separator}{environment}");
    }

    internal static MetadataV2RevisionNotification? ParseOrNull(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        var trimmed = payload.Trim();
        return trimmed.IndexOf(Separator) < 0
            ? ParseBareRevision(trimmed)
            : ParseStructured(trimmed);
    }

    private static MetadataV2RevisionNotification? ParseBareRevision(string trimmed)
    {
        if (!long.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var revision)
            || revision <= 0)
        {
            return null;
        }

        return new MetadataV2RevisionNotification
        {
            Revision = revision,
            Kind = MetadataV2RevisionChangeKind.Publish,
        };
    }

    private static MetadataV2RevisionNotification? ParseStructured(string trimmed)
    {
        var parts = trimmed.Split(Separator);
        if (parts.Length < 5
            || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var revision)
            || revision <= 0)
        {
            return null;
        }

        var kind = parts[1] switch
        {
            PublishCode => MetadataV2RevisionChangeKind.Publish,
            ActivateCode => MetadataV2RevisionChangeKind.Activate,
            _ => (MetadataV2RevisionChangeKind?)null,
        };
        if (kind is null)
        {
            return null;
        }

        var etag = string.IsNullOrEmpty(parts[2]) ? null : parts[2];
        var schema = parts[3];
        var environment = string.Join(Separator, parts.Skip(4));
        var scope = !string.IsNullOrEmpty(schema) && !string.IsNullOrEmpty(environment)
            ? new MetadataV2RevisionScope(schema, environment)
            : null;

        return new MetadataV2RevisionNotification
        {
            Revision = revision,
            Etag = etag,
            Scope = scope,
            Kind = kind.Value,
        };
    }

    internal bool MatchesScope(MetadataV2RevisionScope target)
        => Scope is null
            || (string.Equals(Scope.Schema, target.Schema, StringComparison.Ordinal)
                && string.Equals(Scope.Environment, target.Environment, StringComparison.Ordinal));

    internal bool RequiresRefresh(MetadataV2GraphSnapshot? current)
    {
        if (current is null)
        {
            return false;
        }

        if (Revision > current.Graph.Revision)
        {
            return true;
        }

        if (Kind == MetadataV2RevisionChangeKind.Activate)
        {
            return Etag is null || !string.Equals(Etag, current.Etag, StringComparison.Ordinal);
        }

        return false;
    }
}
