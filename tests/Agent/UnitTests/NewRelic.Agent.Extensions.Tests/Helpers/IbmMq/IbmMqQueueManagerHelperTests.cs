// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using IBM.WMQ.Nmqi;
using NewRelic.Agent.Api;
using NewRelic.Agent.Configuration;
using NewRelic.Agent.Extensions.Helpers.IbmMq;
using NewRelic.Agent.Extensions.Logging;
using NUnit.Framework;
using Telerik.JustMock;

namespace Agent.Extensions.Tests.Helpers.IbmMq;

[TestFixture]
public class IbmMqQueueManagerHelperTests
{
    private const string ReadFailedMetric = "MessageBroker/IBMMQ/QueueManagerId/DotNet/ReadFailed";
    private const string QmidText = "QM1_2026-12-09_10.00.00";

    private IAgent _agent;
    private IConfiguration _configuration;
    private bool _enabled;
    private List<string> _debugMessages;

    [SetUp]
    public void SetUp()
    {
        MQFAPConnection.NameReads = 0;
        _enabled = true;
        _debugMessages = new List<string>();

        _configuration = Mock.Create<IConfiguration>();
        Mock.Arrange(() => _configuration.IbmMqQueueManagerMetricsEnabled).Returns(() => _enabled);
        _agent = Mock.Create<IAgent>();
        Mock.Arrange(() => _agent.Configuration).Returns(_configuration);

        var logger = Mock.Create<ILogger>();
        Mock.Arrange(() => logger.Debug(Arg.IsAny<string>(), Arg.IsAny<object[]>()))
            .DoInstead((string message, object[] args) =>
            {
                lock (_debugMessages)
                {
                    _debugMessages.Add(message + "|" + string.Join("|", args ?? Array.Empty<object>()));
                }
            });
        Log.Initialize(logger);
    }

    [TearDown]
    public void TearDown()
    {
        // Log is a process-wide static facade; do not leak the mock into other fixtures.
        Log.Initialize(new NoOpLogger());
    }

    private static byte[] PaddedQmid(string text, byte padding = (byte)' ')
    {
        var bytes = new byte[48];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = padding;
        }

        Encoding.ASCII.GetBytes(text).CopyTo(bytes, 0);
        return bytes;
    }

    private static (ManagedHconn Hconn, MQSession Session, MQFAPConnection Connection) CreateHconn(byte[] qmid, string name)
    {
        var connection = new MQFAPConnection();
        connection.SetRemoteQmid(qmid);
        connection.SetName(name);
        var session = new MQSession();
        session.SetParentConnection(connection);
        var hconn = new ManagedHconn();
        hconn.SetSession(session);
        return (hconn, session, connection);
    }

    private static ManagedHconn CreateHconn(string qmidText, string name = "DOTNETQM")
    {
        return CreateHconn(PaddedQmid(qmidText), name).Hconn;
    }

    private int QmidDebugCount()
    {
        lock (_debugMessages)
        {
            return _debugMessages.Count(m => m.StartsWith("IBM MQ queue manager ID not read", StringComparison.Ordinal));
        }
    }

    private string QmidDebugReason()
    {
        lock (_debugMessages)
        {
            return _debugMessages.Single(m => m.StartsWith("IBM MQ queue manager ID not read", StringComparison.Ordinal));
        }
    }

    private void AssertReadFailedCount(Occurs occurs)
    {
        Mock.Assert(() => _agent.RecordSupportabilityMetric(ReadFailedMetric, Arg.IsAny<long>()), occurs);
    }

    [Test]
    public void GetQueueManagerInfo_ReadsNothing_WhenTheSettingIsOff()
    {
        _enabled = false;
        var hconn = CreateHconn(QmidText);

        var off = IbmMqQueueManagerHelper.GetQueueManagerInfo(_agent, hconn, null);
        var readsWhileOff = MQFAPConnection.NameReads;
        _enabled = true;
        var on = IbmMqQueueManagerHelper.GetQueueManagerInfo(_agent, hconn, null);

        Assert.Multiple(() =>
        {
            Assert.That(off, Is.Null);
            Assert.That(readsWhileOff, Is.EqualTo(0));
            Assert.That(on, Is.Not.Null);
            Assert.That(on.Id, Is.EqualTo(QmidText));
            Assert.That(MQFAPConnection.NameReads, Is.EqualTo(1));
        });
        AssertReadFailedCount(Occurs.Never());
    }

    [Test]
    public void GetQueueManagerInfo_ReturnsTheTrimmedIdAndName()
    {
        var hconn = CreateHconn(QmidText, "DOTNETQM" + new string(' ', 44));

        var info = IbmMqQueueManagerHelper.GetQueueManagerInfo(_agent, hconn, null);

        Assert.Multiple(() =>
        {
            Assert.That(info.Id, Is.EqualTo(QmidText));
            Assert.That(info.Name, Is.EqualTo("DOTNETQM"));
        });
        AssertReadFailedCount(Occurs.Never());
    }

    [Test]
    public void GetQueueManagerInfo_TrimsTrailingSpacesAndNuls()
    {
        var hconn = CreateHconn(PaddedQmid(QmidText, 0), "DOTNETQM").Hconn;

        var info = IbmMqQueueManagerHelper.GetQueueManagerInfo(_agent, hconn, null);

        Assert.That(info.Id, Is.EqualTo(QmidText));
    }

    [Test]
    public void GetQueueManagerInfo_CachesPerSession()
    {
        var (hconn, _, connection) = CreateHconn(PaddedQmid(QmidText), "DOTNETQM");

        var first = IbmMqQueueManagerHelper.GetQueueManagerInfo(_agent, hconn, null);
        connection.SetRemoteQmid(PaddedQmid("OTHER_2026-01-01_00.00.00"));
        var second = IbmMqQueueManagerHelper.GetQueueManagerInfo(_agent, hconn, null);

        Assert.Multiple(() =>
        {
            Assert.That(second, Is.SameAs(first));
            Assert.That(second.Id, Is.EqualTo(QmidText));
            Assert.That(MQFAPConnection.NameReads, Is.EqualTo(1));
        });
    }

    [Test]
    public void GetQueueManagerInfo_ResolvesAgain_WhenTheSessionReferenceChanges()
    {
        var (hconn, _, _) = CreateHconn(PaddedQmid(QmidText), "DOTNETQM");
        var first = IbmMqQueueManagerHelper.GetQueueManagerInfo(_agent, hconn, null);

        var (_, newSession, _) = CreateHconn(PaddedQmid("OTHER_2026-01-01_00.00.00"), "OTHERQM");
        hconn.SetSession(newSession);
        var second = IbmMqQueueManagerHelper.GetQueueManagerInfo(_agent, hconn, null);

        Assert.Multiple(() =>
        {
            Assert.That(first.Id, Is.EqualTo(QmidText));
            Assert.That(second.Id, Is.EqualTo("OTHER_2026-01-01_00.00.00"));
            Assert.That(second.Name, Is.EqualTo("OTHERQM"));
        });
    }

    public static IEnumerable FailingHconns()
    {
        yield return new TestCaseData(new Func<object>(() => CreateHconn(new byte[48], "QM").Hconn), "QMID not available")
            .SetName("all-zero QMID");
        yield return new TestCaseData(new Func<object>(() => CreateHconn((byte[])null, "QM").Hconn), "QMID not available")
            .SetName("null QMID array");
        yield return new TestCaseData(new Func<object>(() => CreateHconn(PaddedQmid(string.Empty), "QM").Hconn), "QMID not valid")
            .SetName("QMID of only spaces");
        yield return new TestCaseData(new Func<object>(() =>
            {
                var session = new MQSession();
                var hconn = new ManagedHconn();
                hconn.SetSession(session);
                return hconn;
            }), "no connection")
            .SetName("null parentConnection");
        yield return new TestCaseData(new Func<object>(() =>
            {
                var hconn = new ManagedHconn();
                hconn.SetSession(new object());
                return hconn;
            }), "no connection")
            .SetName("session without parentConnection");
        yield return new TestCaseData(new Func<object>(() =>
            {
                var session = new MQSession();
                session.SetParentConnection(new object());
                var hconn = new ManagedHconn();
                hconn.SetSession(session);
                return hconn;
            }), "QMID not available")
            .SetName("connection without remoteQMID");
        yield return new TestCaseData(new Func<object>(() => new ManagedHconn()), "no session")
            .SetName("null session");
        yield return new TestCaseData(new Func<object>(() => new UnmanagedHconn()), "no session")
            .SetName("unmanaged hconn");
    }

    [TestCaseSource(nameof(FailingHconns))]
    public void GetQueueManagerInfo_CountsReadFailedOncePerKey(Func<object> createHconn, string reason)
    {
        var hconn = createHconn();

        var first = IbmMqQueueManagerHelper.GetQueueManagerInfo(_agent, hconn, null);
        var second = IbmMqQueueManagerHelper.GetQueueManagerInfo(_agent, hconn, null);

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.Null);
            Assert.That(second, Is.Null);
            Assert.That(QmidDebugCount(), Is.EqualTo(1));
            Assert.That(QmidDebugReason(), Does.EndWith("|" + reason));
        });
        AssertReadFailedCount(Occurs.Once());
    }

    [Test]
    public void GetQueueManagerInfo_UsesTheFallbackKey_WhenHconnIsNull()
    {
        var fallback = new object();

        var first = IbmMqQueueManagerHelper.GetQueueManagerInfo(_agent, null, fallback);
        var second = IbmMqQueueManagerHelper.GetQueueManagerInfo(_agent, null, fallback);

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.Null);
            Assert.That(second, Is.Null);
            Assert.That(QmidDebugReason(), Does.EndWith("|no session"));
        });
        AssertReadFailedCount(Occurs.Once());
    }

    // The keyless failure flag is process-wide: this is the only test that makes an enabled call with no key.
    [Test]
    public void GetQueueManagerInfo_CountsReadFailedOncePerProcess_WhenThereIsNoKey()
    {
        var first = IbmMqQueueManagerHelper.GetQueueManagerInfo(_agent, null, null);
        var firstCount = QmidDebugCount();
        var second = IbmMqQueueManagerHelper.GetQueueManagerInfo(_agent, null, null);

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.Null);
            Assert.That(second, Is.Null);
            Assert.That(firstCount, Is.EqualTo(1));
            Assert.That(QmidDebugCount(), Is.EqualTo(1));
            Assert.That(QmidDebugReason(), Does.EndWith("|no cache key"));
        });
        AssertReadFailedCount(Occurs.Once());
    }

    [Test]
    public void GetQueueManagerInfo_RecordsNothing_WhenThereIsNoKeyAndTheSettingIsOff()
    {
        _enabled = false;

        var info = IbmMqQueueManagerHelper.GetQueueManagerInfo(_agent, null, null);

        Assert.Multiple(() =>
        {
            Assert.That(info, Is.Null);
            Assert.That(QmidDebugCount(), Is.EqualTo(0));
        });
        AssertReadFailedCount(Occurs.Never());
    }

    [Test]
    public void GetQueueManagerInfo_ReturnsTheInfo_WhenTheIdContainsASlash()
    {
        var hconn = CreateHconn(PaddedQmid("QM1/ABC"), "DOTNETQM").Hconn;

        var info = IbmMqQueueManagerHelper.GetQueueManagerInfo(_agent, hconn, null);

        Assert.Multiple(() =>
        {
            Assert.That(info.Id, Is.EqualTo("QM1/ABC"));
            Assert.That(info.Name, Is.EqualTo("DOTNETQM"));
            Assert.That(QmidDebugCount(), Is.EqualTo(0));
        });
        AssertReadFailedCount(Occurs.Never());
    }

    [Test]
    public void GetQueueManagerInfo_KeepsTheId_WhenTheNameGetterThrows()
    {
        var hconn = CreateHconn(PaddedQmid(QmidText), null).Hconn;

        var info = IbmMqQueueManagerHelper.GetQueueManagerInfo(_agent, hconn, null);

        Assert.Multiple(() =>
        {
            Assert.That(info.Id, Is.EqualTo(QmidText));
            Assert.That(info.Name, Is.Null);
        });
        AssertReadFailedCount(Occurs.Never());
    }

    [Test]
    public void GetQueueManagerInfo_CountsReadFailedOnce_UnderConcurrency()
    {
        var hconn = CreateHconn(new byte[48], "QM").Hconn;
        var failures = 0;
        Mock.Arrange(() => _agent.RecordSupportabilityMetric(ReadFailedMetric, Arg.IsAny<long>()))
            .DoInstead(() => Interlocked.Increment(ref failures));
        using var start = new ManualResetEventSlim(false);

        var tasks = Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
        {
            start.Wait();
            return IbmMqQueueManagerHelper.GetQueueManagerInfo(_agent, hconn, null);
        })).ToArray();
        start.Set();
        Task.WaitAll(tasks);

        Assert.Multiple(() =>
        {
            Assert.That(tasks.All(t => t.Result == null), Is.True);
            Assert.That(failures, Is.EqualTo(1));
        });
    }

    [Test]
    public void AddQueueManagerAttributes_AddsIdAndName()
    {
        var segment = Mock.Create<ISegment>();
        var info = IbmMqQueueManagerHelper.GetQueueManagerInfo(_agent, CreateHconn(QmidText), null);

        IbmMqQueueManagerHelper.AddQueueManagerAttributes(segment, info);

        Mock.Assert(() => segment.AddAgentAttribute("messaging.ibmmq.queue_manager.id", QmidText), Occurs.Once());
        Mock.Assert(() => segment.AddAgentAttribute("messaging.ibmmq.queue_manager.name", "DOTNETQM"), Occurs.Once());
    }

    [Test]
    public void AddQueueManagerAttributes_AddsOnlyId_WhenNameIsNull()
    {
        var segment = Mock.Create<ISegment>();
        var info = IbmMqQueueManagerHelper.GetQueueManagerInfo(_agent, CreateHconn(QmidText, null), null);

        IbmMqQueueManagerHelper.AddQueueManagerAttributes(segment, info);

        Mock.Assert(() => segment.AddAgentAttribute("messaging.ibmmq.queue_manager.id", QmidText), Occurs.Once());
        Mock.Assert(() => segment.AddAgentAttribute("messaging.ibmmq.queue_manager.name", Arg.IsAny<object>()), Occurs.Never());
    }

    [Test]
    public void AddQueueManagerAttributes_AddsNothing_ForNull()
    {
        var segment = Mock.Create<ISegment>();

        IbmMqQueueManagerHelper.AddQueueManagerAttributes(segment, null);

        Mock.Assert(() => segment.AddAgentAttribute(Arg.IsAny<string>(), Arg.IsAny<object>()), Occurs.Never());
    }

    [TestCase(IbmMqOperation.Produce, "Produce")]
    [TestCase(IbmMqOperation.Consume, "Consume")]
    public void RecordRelationshipMetric_RecordsTheOperation(IbmMqOperation operation, string segmentName)
    {
        var info = IbmMqQueueManagerHelper.GetQueueManagerInfo(_agent, CreateHconn("QM1"), null);

        IbmMqQueueManagerHelper.RecordRelationshipMetric(_agent, IbmMqDestination.ForQueue("ORDERS.IN  "), operation, info);

        Mock.Assert(() => _agent.RecordCountMetric($"MessageBroker/IBMMQ/QueueManager/QM1/{segmentName}/Queue/ORDERS.IN", Arg.IsAny<long>()), Occurs.Once());
    }

    [Test]
    public void RecordRelationshipMetric_RecordsNothing_WhenTheIdContainsASlash()
    {
        var info = IbmMqQueueManagerHelper.GetQueueManagerInfo(_agent, CreateHconn(PaddedQmid("QM1/ABC"), "QM").Hconn, null);

        IbmMqQueueManagerHelper.RecordRelationshipMetric(_agent, IbmMqDestination.ForQueue("ORDERS.IN"), IbmMqOperation.Produce, info);

        Mock.Assert(() => _agent.RecordCountMetric(Arg.IsAny<string>(), Arg.IsAny<long>()), Occurs.Never());
    }

    public static IEnumerable IneligibleDestinations()
    {
        yield return new TestCaseData(IbmMqDestination.TemporaryQueue, true).SetName("temporary queue");
        yield return new TestCaseData(IbmMqDestination.ForTopic("T"), true).SetName("topic");
        yield return new TestCaseData(IbmMqDestination.ForQueue("A/B"), true).SetName("queue name with a slash");
        yield return new TestCaseData(IbmMqDestination.ForQueue(""), true).SetName("empty queue name");
        yield return new TestCaseData(IbmMqDestination.ForQueue("ORDERS.IN"), false).SetName("null info");
    }

    [TestCaseSource(nameof(IneligibleDestinations))]
    public void RecordRelationshipMetric_RecordsNothing(IbmMqDestination destination, bool hasInfo)
    {
        var info = hasInfo ? IbmMqQueueManagerHelper.GetQueueManagerInfo(_agent, CreateHconn("QM1"), null) : null;

        IbmMqQueueManagerHelper.RecordRelationshipMetric(_agent, destination, IbmMqOperation.Produce, info);

        Mock.Assert(() => _agent.RecordCountMetric(Arg.IsAny<string>(), Arg.IsAny<long>()), Occurs.Never());
    }
}
