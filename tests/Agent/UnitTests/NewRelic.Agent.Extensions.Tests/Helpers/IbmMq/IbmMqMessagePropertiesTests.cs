// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using NewRelic.Agent.Extensions.Helpers.IbmMq;
using NewRelic.Agent.Extensions.Logging;
using NUnit.Framework;
using Telerik.JustMock;

namespace Agent.Extensions.Tests.Helpers.IbmMq;

public class FakeClassicMessage
{
    private readonly Dictionary<string, string> _properties = new Dictionary<string, string>();

    public int GetStringPropertyCalls { get; private set; }
    public int GetPropertyNamesCalls { get; private set; }
    public bool ThrowOnGet { get; set; }
    public bool ThrowOnSet { get; set; }
    public bool ThrowOnNames { get; set; }

    public FakeClassicMessage()
    {
    }

    public FakeClassicMessage(string name, string value)
    {
        _properties[name] = value;
    }

    public IEnumerator GetPropertyNames(string pattern)
    {
        Assert.That(pattern, Is.EqualTo("%"));
        GetPropertyNamesCalls++;
        if (ThrowOnNames)
        {
            throw new InvalidOperationException("names failed");
        }

        return ((IEnumerable)_properties.Keys.ToList()).GetEnumerator();
    }

    public string GetStringProperty(string name)
    {
        GetStringPropertyCalls++;
        if (ThrowOnGet || !_properties.TryGetValue(name, out var value))
        {
            throw new InvalidOperationException("MQRC_PROPERTY_NOT_AVAILABLE");
        }

        return value;
    }

    public string GetStringProperty(string name, object options)
    {
        throw new NotSupportedException("The exact-overload lookup must not pick this overload.");
    }

    public void SetStringProperty(string name, string value)
    {
        if (ThrowOnSet)
        {
            throw new InvalidOperationException("set failed");
        }

        _properties[name] = value;
    }

    public string Peek(string name)
    {
        return _properties.TryGetValue(name, out var value) ? value : null;
    }
}

public class FakeXmsMessage
{
    private readonly Dictionary<string, string> _properties = new Dictionary<string, string>();

    public bool ThrowOnSet { get; set; }
    public int PropertyNamesReads { get; private set; }

    public FakeXmsMessage()
    {
    }

    public FakeXmsMessage(string name, string value)
    {
        _properties[name] = value;
    }

    public IEnumerator PropertyNames
    {
        get
        {
            PropertyNamesReads++;
            return ((IEnumerable)_properties.Keys.ToList()).GetEnumerator();
        }
    }

    public string GetStringProperty(string name)
    {
        return _properties.TryGetValue(name, out var value) ? value : null;
    }

    public void SetStringProperty(string name, string value)
    {
        if (ThrowOnSet)
        {
            throw new InvalidOperationException("set failed");
        }

        _properties[name] = value;
    }
}

public class FakeNullNamesMessage
{
    public IEnumerator PropertyNames => null;

    public string GetStringProperty(string name) => "unused";

    public void SetStringProperty(string name, string value)
    {
    }
}

public class FakeBrokenMessage
{
}

[TestFixture]
public class IbmMqMessagePropertiesTests
{
    private int _debugCount;

    [SetUp]
    public void SetUp()
    {
        _debugCount = 0;
        var logger = Mock.Create<ILogger>();
        Mock.Arrange(() => logger.Debug(Arg.IsAny<string>(), Arg.IsAny<object[]>())).DoInstead(() => _debugCount++);
        Log.Initialize(logger);
    }

    [TearDown]
    public void TearDown()
    {
        // Log is a process-wide static facade; do not leak the mock into other fixtures.
        Log.Initialize(new NoOpLogger());
    }

    private static IEnumerable<string> Read(IbmMqMessageProperties properties, object message, string key)
    {
        return properties.GetHeaderValues(properties.CreateCarrier(message), key);
    }

    [Test]
    public void GetHeaderValues_Classic_ReturnsTheValue()
    {
        var message = new FakeClassicMessage("traceparent", "00-abc-def-01");

        var values = Read(IbmMqMessageProperties.Classic, message, "traceparent");

        Assert.That(values.ToArray(), Is.EqualTo(new[] { "00-abc-def-01" }));
    }

    [Test]
    public void GetHeaderValues_MatchesKeysCaseInsensitively()
    {
        var message = new FakeClassicMessage("TraceParent", "00-abc-def-01");

        var values = Read(IbmMqMessageProperties.Classic, message, "traceparent");

        Assert.That(values.ToArray(), Is.EqualTo(new[] { "00-abc-def-01" }));
    }

    [Test]
    public void GetHeaderValues_ReadsThePropertyUnderItsStoredName()
    {
        var message = new FakeClassicMessage("TraceParent", "00-abc-def-01");

        Read(IbmMqMessageProperties.Classic, message, "traceparent");

        Assert.That(message.GetStringPropertyCalls, Is.EqualTo(1));
    }

    [Test]
    public void GetHeaderValues_Classic_DoesNotReadAMissingProperty()
    {
        var message = new FakeClassicMessage("traceparent", "00-abc-def-01");

        var values = Read(IbmMqMessageProperties.Classic, message, "newrelic");

        Assert.Multiple(() =>
        {
            Assert.That(values, Is.Empty);
            Assert.That(message.GetStringPropertyCalls, Is.EqualTo(0));
        });
    }

    [Test]
    public void GetHeaderValues_Classic_ListsThePropertyNamesOncePerCarrier()
    {
        var message = new FakeClassicMessage("traceparent", "00-abc-def-01");
        var properties = IbmMqMessageProperties.Classic;
        var carrier = properties.CreateCarrier(message);

        var traceParent = properties.GetHeaderValues(carrier, "traceparent");
        var traceState = properties.GetHeaderValues(carrier, "tracestate");
        var newRelic = properties.GetHeaderValues(carrier, "newrelic");

        Assert.Multiple(() =>
        {
            Assert.That(traceParent.ToArray(), Is.EqualTo(new[] { "00-abc-def-01" }));
            Assert.That(traceState, Is.Empty);
            Assert.That(newRelic, Is.Empty);
            Assert.That(message.GetPropertyNamesCalls, Is.EqualTo(1));
        });
    }

    [Test]
    public void GetHeaderValues_Classic_ListsThePropertyNamesAgainForANewCarrier()
    {
        var message = new FakeClassicMessage("traceparent", "00-abc-def-01");
        var properties = IbmMqMessageProperties.Classic;

        properties.GetHeaderValues(properties.CreateCarrier(message), "traceparent");
        properties.GetHeaderValues(properties.CreateCarrier(message), "traceparent");

        Assert.That(message.GetPropertyNamesCalls, Is.EqualTo(2));
    }

    [Test]
    public void GetHeaderValues_Xms_ListsThePropertyNamesOncePerCarrier()
    {
        var message = new FakeXmsMessage("newrelic", "payload");
        var properties = IbmMqMessageProperties.Xms;
        var carrier = properties.CreateCarrier(message);

        var traceParent = properties.GetHeaderValues(carrier, "traceparent");
        var newRelic = properties.GetHeaderValues(carrier, "newrelic");

        Assert.Multiple(() =>
        {
            Assert.That(traceParent, Is.Empty);
            Assert.That(newRelic.ToArray(), Is.EqualTo(new[] { "payload" }));
            Assert.That(message.PropertyNamesReads, Is.EqualTo(1));
        });
    }

    [Test]
    public void GetHeaderValues_DoesNotListAgain_WhenTheNamesCannotBeListed()
    {
        var message = new FakeClassicMessage("traceparent", "00-abc-def-01") { ThrowOnNames = true };
        var properties = IbmMqMessageProperties.Classic;
        var carrier = properties.CreateCarrier(message);

        var traceParent = properties.GetHeaderValues(carrier, "traceparent");
        var newRelic = properties.GetHeaderValues(carrier, "newrelic");

        Assert.Multiple(() =>
        {
            Assert.That(traceParent, Is.Empty);
            Assert.That(newRelic, Is.Empty);
            Assert.That(message.GetPropertyNamesCalls, Is.EqualTo(1));
        });
    }

    [Test]
    public void GetHeaderValues_Xms_ReturnsTheValue()
    {
        var message = new FakeXmsMessage("newrelic", "eyJ2IjpbMCwxXX0=");

        var values = Read(IbmMqMessageProperties.Xms, message, "newrelic");

        Assert.That(values.ToArray(), Is.EqualTo(new[] { "eyJ2IjpbMCwxXX0=" }));
    }

    [Test]
    public void GetHeaderValues_Xms_ReturnsEmpty_WhenMissing()
    {
        var message = new FakeXmsMessage("traceparent", "00-abc-def-01");

        var values = Read(IbmMqMessageProperties.Xms, message, "newrelic");

        Assert.That(values, Is.Empty);
    }

    [Test]
    public void GetHeaderValues_Xms_ReturnsEmpty_WhenTheValueIsNull()
    {
        var message = new FakeXmsMessage("newrelic", null);

        var values = Read(IbmMqMessageProperties.Xms, message, "newrelic");

        Assert.That(values, Is.Empty);
    }

    [Test]
    public void GetHeaderValues_ReturnsEmpty_WhenTheMessageHasNoProperties()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Read(IbmMqMessageProperties.Classic, new FakeClassicMessage(), "traceparent"), Is.Empty);
            Assert.That(Read(IbmMqMessageProperties.Xms, new FakeXmsMessage(), "traceparent"), Is.Empty);
        });
    }

    [Test]
    public void GetHeaderValues_ReturnsEmpty_WhenThePropertyNamesAreNull()
    {
        var values = Read(IbmMqMessageProperties.Xms, new FakeNullNamesMessage(), "traceparent");

        Assert.That(values, Is.Empty);
    }

    [Test]
    public void GetHeaderValues_ReturnsEmpty_WhenTheReadThrows()
    {
        var message = new FakeClassicMessage("traceparent", "00-abc-def-01") { ThrowOnGet = true };

        var values = Read(IbmMqMessageProperties.Classic, message, "traceparent");

        Assert.Multiple(() =>
        {
            Assert.That(values, Is.Empty);
            Assert.That(message.GetStringPropertyCalls, Is.EqualTo(1));
        });
    }

    [Test]
    public void GetHeaderValues_ReturnsEmpty_ForAnUnsupportedMessageType()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Read(IbmMqMessageProperties.Classic, new FakeBrokenMessage(), "traceparent"), Is.Empty);
            Assert.That(Read(IbmMqMessageProperties.Xms, new FakeBrokenMessage(), "traceparent"), Is.Empty);
            Assert.That(Read(IbmMqMessageProperties.Classic, null, "traceparent"), Is.Empty);
            Assert.That(IbmMqMessageProperties.Classic.GetHeaderValues(null, "traceparent"), Is.Empty);
        });
    }

    [Test]
    public void GetHeaderValues_LogsAnUnsupportedMessageTypeOncePerRuntimeType()
    {
        var properties = IbmMqMessageProperties.Classic;

        Read(properties, new FakeBrokenMessage(), "traceparent");
        Read(properties, new FakeBrokenMessage(), "newrelic");

        Assert.That(_debugCount, Is.EqualTo(1));
    }

    [Test]
    public void SetHeader_Classic_SetsTheProperty()
    {
        var message = new FakeClassicMessage();

        IbmMqMessageProperties.Classic.SetHeader(message, "traceparent", "00-abc-def-01");

        Assert.That(message.Peek("traceparent"), Is.EqualTo("00-abc-def-01"));
    }

    [Test]
    public void SetHeader_Xms_SetsTheProperty()
    {
        var message = new FakeXmsMessage();

        IbmMqMessageProperties.Xms.SetHeader(message, "newrelic", "payload");

        Assert.That(Read(IbmMqMessageProperties.Xms, message, "newrelic").ToArray(), Is.EqualTo(new[] { "payload" }));
    }

    [Test]
    public void SetHeader_OverwritesAnExistingValue()
    {
        var message = new FakeClassicMessage("traceparent", "old");

        IbmMqMessageProperties.Classic.SetHeader(message, "traceparent", "new");

        Assert.That(message.Peek("traceparent"), Is.EqualTo("new"));
    }

    [Test]
    public void SetHeader_DoesNotThrow_WhenTheSetterThrows()
    {
        var message = new FakeClassicMessage { ThrowOnSet = true };

        Assert.DoesNotThrow(() => IbmMqMessageProperties.Classic.SetHeader(message, "traceparent", "value"));
    }

    [Test]
    public void SetHeader_LogsASetterFailureOncePerRuntimeType()
    {
        var message = new FakeXmsMessage { ThrowOnSet = true };

        IbmMqMessageProperties.Xms.SetHeader(message, "traceparent", "value");
        IbmMqMessageProperties.Xms.SetHeader(message, "newrelic", "value");

        Assert.That(_debugCount, Is.EqualTo(1));
    }

    [Test]
    public void SetHeader_DoesNotThrow_ForAnUnsupportedMessageType()
    {
        Assert.Multiple(() =>
        {
            Assert.DoesNotThrow(() => IbmMqMessageProperties.Classic.SetHeader(new FakeBrokenMessage(), "traceparent", "value"));
            Assert.DoesNotThrow(() => IbmMqMessageProperties.Classic.SetHeader(null, "traceparent", "value"));
        });
    }

    [Test]
    public void GetHeaderValues_Classic_ResolvesTheExactOverload()
    {
        var message = new FakeClassicMessage("traceparent", "value");

        var values = Read(IbmMqMessageProperties.Classic, message, "traceparent");

        Assert.That(values.Single(), Is.EqualTo("value"));
    }
}
