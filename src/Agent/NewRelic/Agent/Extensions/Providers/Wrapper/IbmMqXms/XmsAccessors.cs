// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using NewRelic.Agent.Extensions.Helpers.IbmMq;

namespace NewRelic.Providers.Wrapper.IbmMqXms;

internal static class XmsAccessors
{
    public static readonly IbmMqMemberAccessor<object> ProducerSession = new("IBM.XMS.Client.Impl.XmsMessageProducerImpl", "session_", IbmMqMemberKind.Field);
    public static readonly IbmMqMemberAccessor<object> ConsumerSession = new("IBM.XMS.Client.Impl.XmsMessageConsumerImpl", "session_", IbmMqMemberKind.Field);
    public static readonly IbmMqMemberAccessor<object> ConsumerDestination = new("IBM.XMS.Client.Impl.XmsMessageConsumerImpl", "destination_", IbmMqMemberKind.Field);
    public static readonly IbmMqMemberAccessor<object> SessionConnection = new("IBM.XMS.Client.Impl.XmsSessionImpl", "connection_", IbmMqMemberKind.Field);
    public static readonly IbmMqMemberAccessor<object> ProviderConnection = new("IBM.XMS.Client.Impl.XmsConnectionImpl", "providerConnection_", IbmMqMemberKind.Field);
    public static readonly IbmMqMemberAccessor<object> Phconn = new("IBM.XMS.Client.WMQ.WmqConnection", "phconn", IbmMqMemberKind.Field);
    public static readonly IbmMqMemberAccessor<object> HConn = new("IBM.WMQ.Nmqi.Phconn", "HConn", IbmMqMemberKind.Property);
    public static readonly IbmMqMemberAccessor<object> ListenerConsumer = new("IBM.XMS.Client.Impl.XmsProviderMessageListener", "enclosingInstance_", IbmMqMemberKind.Field);

    // fallbackKey is the XMS connection, so a session with no readable hconn (v6 mode) still caches its failure once.
    public static object GetHconn(object session, out object fallbackKey)
    {
        fallbackKey = null;
        if (!SessionConnection.TryGet(session, out var connection) || connection == null)
        {
            return null;
        }

        fallbackKey = connection;
        if (!ProviderConnection.TryGet(connection, out var providerConnection)
            || !Phconn.TryGet(providerConnection, out var phconn)
            || !HConn.TryGet(phconn, out var hconn))
        {
            return null;
        }

        return hconn;
    }
}
