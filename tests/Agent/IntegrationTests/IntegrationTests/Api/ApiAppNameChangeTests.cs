// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0


using System.Collections.Generic;
using NewRelic.Agent.IntegrationTestHelpers;
using NewRelic.Testing.Assertions;
using Xunit;

namespace NewRelic.Agent.IntegrationTests.Api;

// Generic on the fixture so the same assertions run in agent mode and in OTel distro mode. The distro subclass lives in
// the OtelDistro namespace, which CI does not select (it needs NR_DEV_OTEL_HOME).
public abstract class ApiAppNameChangeTestsBase<TFixture> : NewRelicIntegrationTest<TFixture>
    where TFixture : RemoteServiceFixtures.ApiAppNameChangeFixture
{

    private readonly TFixture _fixture;

    protected ApiAppNameChangeTestsBase(TFixture fixture, ITestOutputHelper output)
        : base(fixture)
    {
        _fixture = fixture;
        _fixture.TestLogger = output;
        _fixture.Actions(
            setupConfiguration: () =>
            {
                var configModifier = new NewRelicConfigModifier(_fixture.DestinationNewRelicConfigFilePath);

                CommonUtils.ModifyOrCreateXmlAttributesInNewRelicConfig(_fixture.DestinationNewRelicConfigFilePath, new[] { "configuration", "service" }, new[] { new KeyValuePair<string, string>("autoStart", "false") });
            });
        _fixture.Initialize();
    }

    [Fact]
    public void Test()
    {
        var expectedLogLineRegexes = new[]
        {
            @".+ Your New Relic Application Name\(s\): AgentApi",
            @".+ Your New Relic Application Name\(s\): AgentApi2"
        };
        var unexpectedLogLineRegexes = new[]
        {
            @".+ Your New Relic Application Name\(s\): " + _fixture.RemoteApplication.AppName
        };

        var actualLogLines = _fixture.AgentLog.GetFileLines();

        NrAssert.Multiple
        (
            () => Assertions.LogLinesExist(expectedLogLineRegexes, actualLogLines),
            () => Assertions.LogLinesNotExist(unexpectedLogLineRegexes, actualLogLines)
        );
    }
}

[Trait("Platform", "WindowsOnly")]
public class ApiAppNameChangeTests : ApiAppNameChangeTestsBase<RemoteServiceFixtures.ApiAppNameChangeFixture>
{
    public ApiAppNameChangeTests(RemoteServiceFixtures.ApiAppNameChangeFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }
}
