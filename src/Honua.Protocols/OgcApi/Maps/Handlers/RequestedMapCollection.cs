// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Validation.Abstractions;

namespace Honua.Protocols.Ogc.Api.Maps.Handlers;

// Source is the published layer the caller named; without it the first one that serves maps from the storage layer is drawn.
internal readonly record struct RequestedMapCollection(int LayerId, MetadataV2ServiceLayerTriple? Source = null);
