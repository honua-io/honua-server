// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Protocols.OData.Services;

// A batch part may name its target by the service's full address (OData Protocol 11.7.7.1). Only this
// service's own address, public or taken from the request, is reduced to a local path; any other stays as sent.
internal sealed class ODataBatchOwnAddress
{
    private const string ServicePath = "/odata/";
    private const string SchemeDelimiter = "://";

    private readonly List<Uri> _baseAddresses = [];

    public ODataBatchOwnAddress(HttpRequest request, string publicBaseUrl)
    {
        ArgumentNullException.ThrowIfNull(request);
        AddBaseAddress(publicBaseUrl);
        if (request.Host.HasValue)
        {
            AddBaseAddress($"{request.Scheme}{SchemeDelimiter}{request.Host}{request.PathBase}");
        }
    }

    public string ToLocalUrl(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        var trimmed = url.Trim();
        return _baseAddresses.Select(address => LocalUrlUnder(address, trimmed)).FirstOrDefault(static local => local is not null)
            ?? url;
    }

    private void AddBaseAddress(string address)
    {
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            _baseAddresses.Add(uri);
        }
    }

    private static string? LocalUrlUnder(Uri baseAddress, string url)
    {
        var basePath = baseAddress.AbsolutePath.TrimEnd('/');
        return PathOnOriginOf(baseAddress, url) is { } path
            && path.StartsWith(basePath + ServicePath, StringComparison.OrdinalIgnoreCase)
                ? path[basePath.Length..]
                : null;
    }

    private static string? PathOnOriginOf(Uri baseAddress, string url)
    {
        if (url.StartsWith('/'))
        {
            return url;
        }

        var schemeEnd = url.IndexOf(SchemeDelimiter, StringComparison.Ordinal);
        if (schemeEnd < 0 || !Uri.TryCreate(url, UriKind.Absolute, out var target) || !HasSameOrigin(target, baseAddress))
        {
            return null;
        }

        var pathStart = url.IndexOf('/', schemeEnd + SchemeDelimiter.Length);
        return pathStart < 0 ? null : url[pathStart..];
    }

    private static bool HasSameOrigin(Uri left, Uri right)
        => Uri.Compare(left, right, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;
}
