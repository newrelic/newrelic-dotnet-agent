// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;

namespace NewRelic.Agent.IntegrationTests.Shared;

// The OpenAI SDK tests call the OpenAI-compatible v1 API of the Azure OpenAI test resource.
public class OpenAIConfiguration
{
    public const string Model = "integration-test-gpt-4o-mini";

    public static Uri Endpoint => new Uri(new Uri(AzureOpenAiConfiguration.Endpoint), "openai/v1");

    public static string ApiKey => AzureOpenAiConfiguration.ApiKey;
}
