// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Authentication;

// No configured identity provider has usable discovery metadata, so no bearer token can be validated against one.
internal sealed class OidcDiscoveryUnavailableException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);
