// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using NewRelic.Agent.Api;
using NewRelic.Agent.Api.Experimental;
using NewRelic.Agent.Extensions.Logging;

namespace NewRelic.Agent.Extensions.Helpers.IbmMq;

public enum IbmMqOperation
{
    Produce,
    Consume
}

public sealed class IbmMqQueueManagerInfo
{
    public string Id { get; }

    public string Name { get; }

    public IbmMqQueueManagerInfo(string id, string name)
    {
        Id = id;
        Name = name;
    }
}

public static class IbmMqQueueManagerHelper
{
    private const string ReadFailedMetricName = "MessageBroker/IBMMQ/QueueManagerId/DotNet/ReadFailed";
    private const string IdAttributeName = "messaging.ibmmq.queue_manager.id";
    private const string NameAttributeName = "messaging.ibmmq.queue_manager.name";

    private static readonly IbmMqMemberAccessor<object> _sessionAccessor = new("IBM.WMQ.Nmqi.ManagedHconn", "session", IbmMqMemberKind.Field);
    private static readonly IbmMqMemberAccessor<object> _parentConnectionAccessor = new("IBM.WMQ.Nmqi.MQSession", "parentConnection", IbmMqMemberKind.Field);
    private static readonly IbmMqMemberAccessor<byte[]> _remoteQmidAccessor = new("IBM.WMQ.Nmqi.MQFAPConnection", "remoteQMID", IbmMqMemberKind.Field);
    private static readonly IbmMqMemberAccessor<string> _remoteQmgrNameAccessor = new("IBM.WMQ.Nmqi.MQFAPConnection", "RemoteQmgrName", IbmMqMemberKind.Property);

    private static readonly ConditionalWeakTable<object, IbmMqQueueManagerInfo> _cache = new();
    private static readonly IbmMqQueueManagerInfo _noQueueManagerId = new(null, null);
    private static readonly object _resolveLock = new();

    private static int _keylessFailureReported;

    public static IbmMqQueueManagerInfo GetQueueManagerInfo(IAgent agent, object hconn, object fallbackKey)
    {
        if (!agent.Configuration.IbmMqQueueManagerMetricsEnabled)
        {
            return null;
        }

        var hasSession = _sessionAccessor.TryGet(hconn, out var session) && session != null;
        var key = hasSession ? session : hconn ?? fallbackKey;
        if (key == null)
        {
            if (Interlocked.Exchange(ref _keylessFailureReported, 1) == 0)
            {
                Fail(agent, "no cache key");
            }

            return null;
        }

        if (_cache.TryGetValue(key, out var cached))
        {
            return ToResult(cached);
        }

        lock (_resolveLock)
        {
            if (_cache.TryGetValue(key, out cached))
            {
                return ToResult(cached);
            }

            var resolved = Resolve(agent, session);
            _cache.Add(key, resolved ?? _noQueueManagerId);
            return resolved;
        }
    }

    public static void AddQueueManagerAttributes(ISegment segment, IbmMqQueueManagerInfo info)
    {
        if (info == null)
        {
            return;
        }

        segment.AddAgentAttribute(IdAttributeName, info.Id);
        if (info.Name != null)
        {
            segment.AddAgentAttribute(NameAttributeName, info.Name);
        }
    }

    public static void RecordRelationshipMetric(IAgent agent, IbmMqDestination destination, IbmMqOperation operation, IbmMqQueueManagerInfo info)
    {
        // A "/" in the queue manager ID would split the metric name, so the ID is reported only as an attribute.
        if (info == null || !destination.IsRelationshipEligible || info.Id.IndexOf('/') >= 0)
        {
            return;
        }

        var operationName = operation == IbmMqOperation.Produce ? "Produce" : "Consume";
        agent.RecordCountMetric($"MessageBroker/IBMMQ/QueueManager/{info.Id}/{operationName}/Queue/{destination.Name}");
    }

    private static IbmMqQueueManagerInfo ToResult(IbmMqQueueManagerInfo cached)
    {
        return ReferenceEquals(cached, _noQueueManagerId) ? null : cached;
    }

    private static IbmMqQueueManagerInfo Resolve(IAgent agent, object session)
    {
        if (session == null)
        {
            return Fail(agent, "no session");
        }

        if (!_parentConnectionAccessor.TryGet(session, out var connection) || connection == null)
        {
            return Fail(agent, "no connection");
        }

        if (!_remoteQmidAccessor.TryGet(connection, out var bytes) || bytes == null || IsAllZero(bytes))
        {
            return Fail(agent, "QMID not available");
        }

        var id = IbmMqHelper.TrimValue(Encoding.ASCII.GetString(bytes));
        if (id == null)
        {
            return Fail(agent, "QMID not valid");
        }

        var name = _remoteQmgrNameAccessor.TryGet(connection, out var rawName) ? IbmMqHelper.TrimValue(rawName) : null;
        return new IbmMqQueueManagerInfo(id, name);
    }

    private static bool IsAllZero(byte[] bytes)
    {
        foreach (var value in bytes)
        {
            if (value != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static IbmMqQueueManagerInfo Fail(IAgent agent, string reason)
    {
        agent.GetExperimentalApi().RecordSupportabilityMetric(ReadFailedMetricName);
        Log.Debug("IBM MQ queue manager ID not read: {0}", reason);
        return null;
    }
}
