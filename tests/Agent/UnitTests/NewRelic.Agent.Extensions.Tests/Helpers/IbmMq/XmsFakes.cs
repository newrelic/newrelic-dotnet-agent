// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

namespace IBM.XMS.Client.Impl;

// Same full names and member names as the IBM XMS client types, so the real accessor constants match.
public class XmsDestinationImpl
{
    public string Name { get; set; }
}

public class XmsTemporaryQueueImpl : XmsDestinationImpl
{
}

public class XmsTemporaryTopicImpl : XmsDestinationImpl
{
}
