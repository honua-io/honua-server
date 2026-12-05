// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Alerts.Domain;
using Microsoft.Extensions.Options;

namespace Honua.Alerts.Ops;

// The Console's public address: notices link to absolute pages under it and name the install by its host.
internal sealed record OpsConsoleAddress(Uri BaseUri)
{
    public string InstallName => BaseUri.Host;

    // Pages resolve under the base path, so a base with a query or fragment cannot hold them.
    public static OpsConsoleAddress? Parse(string? consoleBaseUrl)
        => Uri.TryCreate(consoleBaseUrl, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
            && uri.Query.Length == 0 && uri.Fragment.Length == 0
            ? new OpsConsoleAddress(new Uri(uri.AbsoluteUri.EndsWith('/') ? uri.AbsoluteUri : uri.AbsoluteUri + "/"))
            : null;

    public string Link(OpsConsolePage page) => new Uri(BaseUri, page.Path).AbsoluteUri;
}

// A notice that links to a plain-http or relative Console address cannot be opened safely, so outside Development and
// Test the address, when set, must be absolute https. When it is not set, notices say where to look instead.
internal sealed class OpsConsoleAddressValidator(IHostEnvironment environment) : IValidateOptions<AlertOptions>
{
    public ValidateOptionsResult Validate(string? name, AlertOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var configured = options.Ops.ConsoleBaseUrl;
        if (string.IsNullOrWhiteSpace(configured))
        {
            return ValidateOptionsResult.Success;
        }

        var address = OpsConsoleAddress.Parse(configured);
        var allowsHttp = environment.IsDevelopment() || environment.IsEnvironment("Test");
        return address is not null && (allowsHttp || address.BaseUri.Scheme == Uri.UriSchemeHttps)
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(
                $"Alerts:Ops:ConsoleBaseUrl must be an absolute https URL without a query or fragment, such as https://maps.example.org/console/; got '{configured}'.");
    }
}
