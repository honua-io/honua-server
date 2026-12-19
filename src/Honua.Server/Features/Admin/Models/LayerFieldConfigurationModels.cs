// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Core.Features.Metadata.Domain.V2;
using PermanentFilterLanguages = Honua.Core.Features.Metadata.Domain.V2.MetadataV2PermanentFilterLanguages;

namespace Honua.Server.Features.Admin.Models;

public sealed class LayerFieldConfigurationUpdateRequest
{
    public IReadOnlyList<LayerFieldConfigurationUpdateItem> Fields { get; init => field = value ?? Array.Empty<LayerFieldConfigurationUpdateItem>(); } = Array.Empty<LayerFieldConfigurationUpdateItem>();
}

// An omitted alias or domain keeps the stored value; an explicit null clears it.
public sealed class LayerFieldConfigurationUpdateItem
{
    private readonly string? _alias;
    private readonly bool _aliasSpecified;
    private readonly MetadataV2FieldDomain? _domain;
    private readonly bool _domainSpecified;

    public required string Name { get; init; }

    public string? Alias
    {
        get => _alias;
        init
        {
            _alias = value;
            _aliasSpecified = true;
        }
    }

    public MetadataV2FieldDomain? Domain
    {
        get => _domain;
        init
        {
            _domain = value;
            _domainSpecified = true;
        }
    }

    public bool? Hidden { get; init; }

    [JsonIgnore]
    public bool AliasSpecified => _aliasSpecified;

    [JsonIgnore]
    public bool DomainSpecified => _domainSpecified;
}

public sealed class LayerFieldConfigurationResponse
{
    public int StorageLayerId { get; init; }

    // Deprecated wire alias of StorageLayerId; published clients still read layerId.
    public int LayerId => StorageLayerId;

    public IReadOnlyList<LayerFieldConfigurationItem> Fields { get; init; } = Array.Empty<LayerFieldConfigurationItem>();
}

public sealed class LayerFieldConfigurationItem
{
    public required string Name { get; init; }

    public required string Type { get; init; }

    public string? Alias { get; init; }

    public MetadataV2FieldDomain? Domain { get; init; }

    public bool Hidden { get; init; }
}

public sealed class LayerSyncSchemaRequest
{
    // Source columns the layer does not publish yet, published as fields by this sync.
    public IReadOnlyList<string> AddFields { get; init; } = Array.Empty<string>();
}

public sealed class LayerSyncSchemaResponse
{
    public int StorageLayerId { get; init; }

    public IReadOnlyList<string> AddedFields { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> RemovedFields { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> UpdatedFields { get; init; } = Array.Empty<string>();

    // Source columns the layer does not publish; name them in addFields to publish them.
    public IReadOnlyList<string> UnpublishedSourceColumns { get; init; } = Array.Empty<string>();

    public IReadOnlyList<LayerFieldConfigurationItem> Fields { get; init; } = Array.Empty<LayerFieldConfigurationItem>();
}

public sealed class LayerFilterConfigurationUpdateRequest
{
    public LayerPermanentFilterConfiguration? PermanentFilter { get; init; }
}

public sealed class LayerFilterConfigurationResponse
{
    public int StorageLayerId { get; init; }

    // Deprecated wire alias of StorageLayerId; published clients still read layerId.
    public int LayerId => StorageLayerId;

    public LayerPermanentFilterConfiguration? PermanentFilter { get; init; }
}

public sealed class LayerPermanentFilterConfiguration
{
    public required string Expression { get; init; }

    public string Language { get; init; } = PermanentFilterLanguages.GeoServicesSql;
}
