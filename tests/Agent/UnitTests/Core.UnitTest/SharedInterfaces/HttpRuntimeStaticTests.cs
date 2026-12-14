// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using NUnit.Framework;
#if NETFRAMEWORK
using Implementation = NewRelic.Agent.Core.SharedInterfaces.Web.HttpRuntimeStatic;
#else
using Implementation = NewRelic.Agent.Core.SharedInterfaces.Web.Core.HttpRuntimeStatic;
#endif

namespace NewRelic.Agent.Core.Tests.SharedInterfaces;

[TestFixture]
public class HttpRuntimeStaticTests
{
    [Test]
    public void AppDomainAppId_IsNullOutsideAnAspNetFrameworkApp()
    {
        Assert.That(new Implementation().AppDomainAppId, Is.Null);
    }
}
