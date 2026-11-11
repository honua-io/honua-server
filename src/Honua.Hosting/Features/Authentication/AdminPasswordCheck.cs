// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Authentication;

internal readonly record struct AdminPasswordCheck(
    string ProvidedPassword,
    string SchemeName,
    ApiKeyAuthenticationDependencies Dependencies,
    ILogger Logger);
