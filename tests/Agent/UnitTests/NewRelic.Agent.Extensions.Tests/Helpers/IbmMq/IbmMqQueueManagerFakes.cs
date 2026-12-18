// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;

namespace IBM.WMQ.Nmqi;

// Same full names and member names as the IBM MQ client types, so the real accessor constants match.
#pragma warning disable 414, 169
public class ManagedHconn
{
    protected object session;

    public void SetSession(object value)
    {
        session = value;
    }
}

public class MQSession
{
    private object parentConnection;

    public void SetParentConnection(object value)
    {
        parentConnection = value;
    }
}

public class MQFAPConnection
{
    public static int NameReads;

    private byte[] remoteQMID = new byte[48];
    private string _name;

    public string RemoteQmgrName
    {
        get
        {
            NameReads++;
            return _name ?? throw new NullReferenceException();
        }
    }

    public void SetRemoteQmid(byte[] value)
    {
        remoteQMID = value;
    }

    public void SetName(string value)
    {
        _name = value;
    }
}

public class UnmanagedHconn
{
}
#pragma warning restore 414, 169
