// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

namespace MultiFunctionApplicationHelpers.NetStandardLibraries.LogInstrumentation;

/// <summary>
/// Implemented only by adapters whose framework has a concept of a named event (Microsoft.Extensions.Logging's EventId).
/// </summary>
internal interface INamedEventLoggingAdapter
{
    void InfoWithEventName(string message, string eventName);
}
