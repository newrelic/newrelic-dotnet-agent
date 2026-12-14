// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

#if NETFRAMEWORK
using Microsoft.Win32;
using NewRelic.Agent.Core.Utilities;

namespace NewRelic.Agent.Core.SharedInterfaces;

public interface IRegistryReader
{
    /// <summary>
    /// Reads a value under HKEY_LOCAL_MACHINE. Returns null when the key or the value does not exist. Exceptions propagate.
    /// </summary>
    object GetLocalMachineValue(string subKey, string valueName);
}

[NrExcludeFromCodeCoverage]
public class RegistryReader : IRegistryReader
{
    public object GetLocalMachineValue(string subKey, string valueName)
    {
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Default);
        using var key = baseKey.OpenSubKey(subKey);
        return key?.GetValue(valueName);
    }
}
#endif
