// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using NewRelic.Agent.Api;
using NewRelic.Agent.Api.Experimental;
using NewRelic.Agent.Extensions.Helpers;
using NewRelic.Agent.Extensions.Providers.Wrapper;
using NewRelic.Agent.Extensions.SystemExtensions;
using NewRelic.Reflection;

namespace NewRelic.Providers.Wrapper.RabbitMq;

public class RabbitMqHelper
{
    private const string TempQueuePrefix = "amq.";
    private const string BasicPropertiesType = "RabbitMQ.Client.Framing.BasicProperties";
    public const string AssemblyName = "RabbitMQ.Client";
    public const string TypeName = "RabbitMQ.Client.Framing.Impl.Model";
    public const string MessagingSystemName = "rabbitmq";

    private static readonly ConditionalWeakTable<object, RabbitMqConnectionIdentity> _identityCache = new();
    private static readonly ConditionalWeakTable<object, RabbitMqConnectionIdentity>.CreateValueCallback _readIdentityCallback = ReadConnectionIdentity;
    private static readonly ConcurrentDictionary<Type, Func<object, IDictionary<string, object>>> _serverPropertiesGetters = new();
    private static readonly ConcurrentDictionary<Type, Func<object, object>> _factoryGetters = new();
    private static readonly ConcurrentDictionary<Type, Func<object, string>> _virtualHostGetters = new();

    private static Func<object, object> _sessionGetter;
    private static Func<object, object> _connectionGetter;
    private static Func<object, object> _endpointGetter;
    private static Func<object, string> _hostnameGetter;
    private static Func<object, int> _portGetter;

    private static Func<object, object> _getHeadersFunc;

    private static int? _version;
    private static bool _hasGetServerFailed = false;
    private static bool _hasGetConnectionIdentityFailed;

    private static Func<object, string> _basicGetExchangeGetter;
    private static Func<object, string> _basicGetRoutingKeyGetter;
    private static bool _hasGetBasicGetResultFailed;

    public static IDictionary<string, object> GetHeaders(object properties)
    {
        var func = _getHeadersFunc ?? (_getHeadersFunc = VisibilityBypasser.Instance.GeneratePropertyAccessor<object>(properties.GetType(), "Headers"));
        return func(properties) as IDictionary<string, object>;
    }

    public static void SetHeaders(object properties, IDictionary<string, object> headers)
    {
        // Unlike the GetHeaders function, we can't cache this action.  It is only valid for the specific Properties object instance provided.
        var action = VisibilityBypasser.Instance.GeneratePropertySetter<IDictionary<string, object>>(properties, "Headers");

        action(headers);
    }

    public static MessageBrokerDestinationType GetBrokerDestinationType(string queueNameOrRoutingKey)
    {
        if (queueNameOrRoutingKey.StartsWith(TempQueuePrefix))
            return MessageBrokerDestinationType.TempQueue;

        return queueNameOrRoutingKey.Contains(".") ? MessageBrokerDestinationType.Topic : MessageBrokerDestinationType.Queue;
    }

    public static string ResolveDestinationName(MessageBrokerDestinationType destinationType,
        string queueNameOrRoutingKey)
    {
        return (destinationType == MessageBrokerDestinationType.TempQueue ||
                destinationType == MessageBrokerDestinationType.TempTopic)
            ? null
            : queueNameOrRoutingKey;
    }

    public static ISegment CreateSegmentForPublishWrappers(InstrumentedMethodCall instrumentedMethodCall, ITransaction transaction, int basicPropertiesIndex, IAgent agent)
    {
        // ATTENTION: We have validated that the use of dynamic here is appropriate based on the visibility of the data we're working with.
        // If we implement newer versions of the API or new methods we'll need to re-evaluate.
        // never null. Headers property can be null.
        var basicProperties = instrumentedMethodCall.MethodCall.MethodArguments.ExtractAs<dynamic>(basicPropertiesIndex);

        var routingKey = instrumentedMethodCall.MethodCall.MethodArguments.ExtractNotNullAs<string>(1);
        var destType = GetBrokerDestinationType(routingKey);
        var destName = ResolveDestinationName(destType, routingKey);

        var segment = transaction.StartMessageBrokerSegment(
            instrumentedMethodCall.MethodCall,
            destType,
            MessageBrokerAction.Produce,
            MessageBrokerVendorConstants.RabbitMQ,
            destName,
            messagingSystemName: MessagingSystemName,
            serverAddress: GetServerAddress(instrumentedMethodCall, agent),
            serverPort: GetServerPort(instrumentedMethodCall, agent),
            routingKey: routingKey);

        AddProduceClusterData(instrumentedMethodCall, segment, agent, routingKey);

        //If the RabbitMQ version doesn't provide the BasicProperties parameter we just bail.
        if (basicProperties.GetType().FullName != BasicPropertiesType)
        {
            return segment;
        }

        var setHeaders = new Action<dynamic, string, string>((carrier, key, value) =>
        {
            var headers = carrier.Headers as IDictionary<string, object>;

            if (headers == null)
            {
                headers = new Dictionary<string, object>();
                carrier.Headers = headers;
            }
            else if (headers is IReadOnlyDictionary<string, object>)
            {
                headers = new Dictionary<string, object>(headers);
                carrier.Headers = headers;
            }

            headers[key] = value;
        });

        transaction.InsertDistributedTraceHeaders(basicProperties, setHeaders);

        return segment;
    }

    public static ISegment CreateSegmentForPublishWrappers6Plus(InstrumentedMethodCall instrumentedMethodCall, ITransaction transaction, int basicPropertiesIndex, IAgent agent)
    {
        var basicProperties = instrumentedMethodCall.MethodCall.MethodArguments.ExtractAs<object>(basicPropertiesIndex);

        var routingKey = instrumentedMethodCall.MethodCall.MethodArguments.ExtractNotNullAs<string>(1);
        var destType = GetBrokerDestinationType(routingKey);
        var destName = ResolveDestinationName(destType, routingKey);

        var segment = transaction.StartMessageBrokerSegment(
            instrumentedMethodCall.MethodCall,
            destType,
            MessageBrokerAction.Produce,
            MessageBrokerVendorConstants.RabbitMQ,
            destName,
            messagingSystemName: MessagingSystemName,
            serverAddress: GetServerAddress(instrumentedMethodCall, agent),
            serverPort: GetServerPort(instrumentedMethodCall, agent),
            routingKey: routingKey);

        AddProduceClusterData(instrumentedMethodCall, segment, agent, routingKey);

        //If the RabbitMQ version doesn't provide the BasicProperties parameter we just bail.
        if (basicProperties.GetType().FullName != BasicPropertiesType)
        {
                
            return segment;
        }

        var setHeaders = new Action<object, string, string>((carrier, key, value) =>
        {
            var headers = GetHeaders(carrier);

            if (headers == null)
            {
                headers = new Dictionary<string, object>();
                SetHeaders(carrier, headers);
            }
            else if (headers is IReadOnlyDictionary<string, object>)
            {
                headers = new Dictionary<string, object>(headers);
                SetHeaders(carrier, headers);
            }

            headers[key] = value;
        });

        transaction.InsertDistributedTraceHeaders(basicProperties, setHeaders);

        return segment;
    }

    public static void AddProduceClusterData(InstrumentedMethodCall instrumentedMethodCall, ISegment segment, IAgent agent, string routingKey)
    {
        if (!agent.Configuration.RabbitMqClusterMetricsEnabled)
        {
            return;
        }

        var exchange = instrumentedMethodCall.MethodCall.MethodArguments.ExtractAs<string>(0);

        var identity = GetConnectionIdentity(instrumentedMethodCall, agent);

        if (segment.GetExperimentalApi().SegmentData is IRabbitMqSegmentData data)
        {
            data.ClusterName = identity?.ClusterName;
            data.VirtualHostName = identity?.VirtualHost;
            data.ExchangeName = exchange;
            data.RabbitMqRoutingKey = routingKey;
            data.SemanticConventionsDestinationName = RabbitMqSemanticConventions.GetProduceDestinationName(exchange, routingKey);
        }

        RabbitMqClusterMetricsHelper.RecordProduce(agent, identity?.ClusterName, identity?.VirtualHost, exchange, routingKey);
    }

    public static int GetRabbitMQVersion(InstrumentedMethodCall methodCall)
    {
        return GetRabbitMQVersion(methodCall.MethodCall.Method.Type);
    }

    public static int GetRabbitMQVersion(Type type)
    {
        if (_version.HasValue)
        {
            return _version.Value;
        }

        var fullName = type.Assembly.ManifestModule.Assembly.FullName;
        var versionString = "Version=";
        _version = Int32.Parse(fullName.Substring(fullName.IndexOf(versionString) + versionString.Length, 1));
        return _version.Value;
    }

    public static string GetServerAddress(InstrumentedMethodCall instrumentedMethodCall, IAgent agent)
    {
        if (_hasGetServerFailed)
        {
            return null;
        }

        try
        {
            _sessionGetter ??= VisibilityBypasser.Instance.GeneratePropertyAccessor<object>(instrumentedMethodCall.MethodCall.InvocationTarget.GetType(), "Session");
            var session = _sessionGetter(instrumentedMethodCall.MethodCall.InvocationTarget);

            _connectionGetter ??= VisibilityBypasser.Instance.GeneratePropertyAccessor<object>(session.GetType(), "Connection");
            var connection = _connectionGetter(session);

            _endpointGetter ??= VisibilityBypasser.Instance.GeneratePropertyAccessor<object>(connection.GetType(), "Endpoint");
            var endpoint = _endpointGetter(connection);

            _hostnameGetter ??= VisibilityBypasser.Instance.GeneratePropertyAccessor<string>(endpoint.GetType(), "HostName");
            return _hostnameGetter(endpoint);
        }
        catch (Exception exception)
        {
            agent.Logger.Warn(exception, "Unable to get RabbitMQ server address/port due to differences in the expected types. Server address/port attributes will not be available.");
            _hasGetServerFailed = true;
            return null;
        }
    }

    public static int? GetServerPort(InstrumentedMethodCall instrumentedMethodCall, IAgent agent)
    {
        if (_hasGetServerFailed)
        {
            return null;
        }

        try
        {
            _sessionGetter ??= VisibilityBypasser.Instance.GeneratePropertyAccessor<object>(instrumentedMethodCall.MethodCall.InvocationTarget.GetType(), "Session");
            var session = _sessionGetter(instrumentedMethodCall.MethodCall.InvocationTarget);

            _connectionGetter ??= VisibilityBypasser.Instance.GeneratePropertyAccessor<object>(session.GetType(), "Connection");
            var connection = _connectionGetter(session);

            _endpointGetter ??= VisibilityBypasser.Instance.GeneratePropertyAccessor<object>(connection.GetType(), "Endpoint");
            var endpoint = _endpointGetter(connection);

            _portGetter ??= VisibilityBypasser.Instance.GeneratePropertyAccessor<int>(endpoint.GetType(), "Port");
            return _portGetter(endpoint);
        }
        catch (Exception exception)
        {
            agent.Logger.Warn(exception, "Unable to get RabbitMQ server address/port due to differences in the expected types. Server address/port attributes will not be available.");
            _hasGetServerFailed = true;
            return null;
        }
    }

    public static RabbitMqConnectionIdentity GetConnectionIdentity(InstrumentedMethodCall instrumentedMethodCall, IAgent agent)
    {
        if (_hasGetConnectionIdentityFailed)
        {
            return null;
        }

        try
        {
            _sessionGetter ??= VisibilityBypasser.Instance.GeneratePropertyAccessor<object>(instrumentedMethodCall.MethodCall.InvocationTarget.GetType(), "Session");
            var session = _sessionGetter(instrumentedMethodCall.MethodCall.InvocationTarget);

            _connectionGetter ??= VisibilityBypasser.Instance.GeneratePropertyAccessor<object>(session.GetType(), "Connection");
            var connection = _connectionGetter(session);

            return GetConnectionIdentity(connection, agent);
        }
        catch (Exception exception)
        {
            DisableConnectionIdentity(exception, agent);
            return null;
        }
    }

    public static RabbitMqConnectionIdentity GetConnectionIdentity(object connection, IAgent agent)
    {
        if (connection == null || _hasGetConnectionIdentityFailed)
        {
            return null;
        }

        try
        {
            return _identityCache.GetValue(connection, _readIdentityCallback);
        }
        catch (Exception exception)
        {
            DisableConnectionIdentity(exception, agent);
            return null;
        }
    }

    // The vhost is the factory's VirtualHost when the connection is first used, so a factory
    // reused with a changed VirtualHost reports the later value.
    private static RabbitMqConnectionIdentity ReadConnectionIdentity(object connection)
    {
        var connectionType = connection.GetType();

        var serverPropertiesGetter = _serverPropertiesGetters.GetOrAdd(connectionType, type =>
            VisibilityBypasser.Instance.GeneratePropertyAccessor<IDictionary<string, object>>(type, "ServerProperties"));
        var clusterName = RabbitMqServerProperties.GetClusterName(serverPropertiesGetter(connection));

        var factoryGetter = _factoryGetters.GetOrAdd(connectionType, type =>
            VisibilityBypasser.Instance.GenerateFieldReadAccessor<object>(type, GetRabbitMQVersion(type) <= 5 ? "m_factory" : "_factory"));
        var factory = factoryGetter(connection);

        string virtualHost = null;
        if (factory != null)
        {
            var virtualHostGetter = _virtualHostGetters.GetOrAdd(factory.GetType(), BuildVirtualHostGetter);
            virtualHost = virtualHostGetter?.Invoke(factory);
        }

        return new RabbitMqConnectionIdentity(clusterName, string.IsNullOrEmpty(virtualHost) ? null : virtualHost);
    }

    // A factory type with no readable VirtualHost (for example a custom IConnectionFactory) gets no vhost; other factories are unaffected.
    private static Func<object, string> BuildVirtualHostGetter(Type factoryType)
    {
        try
        {
            return VisibilityBypasser.Instance.GeneratePropertyAccessor<string>(factoryType, "VirtualHost");
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static bool TryGetBasicGetResultDetails(object basicGetResult, IAgent agent, out string exchange, out string routingKey)
    {
        exchange = null;
        routingKey = null;

        if (basicGetResult == null || _hasGetBasicGetResultFailed)
        {
            return false;
        }

        try
        {
            var resultType = basicGetResult.GetType();
            _basicGetExchangeGetter ??= VisibilityBypasser.Instance.GeneratePropertyAccessor<string>(resultType, "Exchange");
            _basicGetRoutingKeyGetter ??= VisibilityBypasser.Instance.GeneratePropertyAccessor<string>(resultType, "RoutingKey");

            exchange = _basicGetExchangeGetter(basicGetResult);
            routingKey = _basicGetRoutingKeyGetter(basicGetResult);
            return true;
        }
        catch (Exception exception)
        {
            agent.Logger.Warn(exception, "Unable to read the exchange and routing key from the RabbitMQ BasicGet result due to differences in the expected types. The consume destination name will use the queue name.");
            _hasGetBasicGetResultFailed = true;
            exchange = null;
            routingKey = null;
            return false;
        }
    }

    private static void DisableConnectionIdentity(Exception exception, IAgent agent)
    {
        agent.Logger.Warn(exception, "Unable to get the RabbitMQ cluster name and virtual host due to differences in the expected types. Cluster name and vhost attributes will not be available.");
        _hasGetConnectionIdentityFailed = true;
    }
}
