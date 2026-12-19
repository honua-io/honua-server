// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

internal sealed class SwitchableFieldMaskSource : IFieldMaskSource
{
    private ImmutableArray<string> _masked = ImmutableArray<string>.Empty;
    private bool _refuse;

    public void Clear()
    {
        _refuse = false;
        _masked = ImmutableArray<string>.Empty;
    }

    public void SetMasked(params string[] fields)
    {
        _refuse = false;
        _masked = [.. fields];
    }

    public void Refuse() => _refuse = true;

    public Task<ImmutableArray<string>> ResolveAsync(
        MetadataV2Object resource,
        CancellationToken cancellationToken = default)
    {
        if (_refuse)
        {
            throw new ResourceAccessDeniedException();
        }

        return Task.FromResult(_masked);
    }
}

internal static class FieldMaskTestAssertions
{
    public static async Task AssertForbiddenAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        if (json.RootElement.TryGetProperty("error", out var error))
        {
            error.GetProperty("code").GetInt32().Should().Be((int)HttpStatusCode.Forbidden, body);
        }
        else
        {
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
        }
    }
}
