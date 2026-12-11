/*
* Copyright 2020 New Relic Corporation. All rights reserved.
* SPDX-License-Identifier: Apache-2.0
*/
#pragma once

#include <cstdio>
#include <memory>

#ifndef PAL_STDCPP_COMPAT
#include <Windows.h>
#endif

// Owning wrappers for the OS resources the Continuous Profiler opens and closes within one function: the resource
// is released when the wrapper goes out of scope, on every return path. Outside the suspend window only (closing
// is a syscall).
namespace NewRelic { namespace Profiler { namespace ContinuousProfiler
{
    struct FileCloser
    {
        void operator()(std::FILE* file) const noexcept
        {
            std::fclose(file);
        }
    };

    // A std::FILE* closed with fclose. Empty (nullptr) when fopen failed.
    using ScopedFile = std::unique_ptr<std::FILE, FileCloser>;

#ifndef PAL_STDCPP_COMPAT
    struct HandleCloser
    {
        void operator()(HANDLE handle) const noexcept
        {
            ::CloseHandle(handle);
        }
    };

    // A Windows HANDLE closed with CloseHandle. Empty (nullptr) when the open failed. For APIs that report
    // failure as nullptr (OpenThread), not INVALID_HANDLE_VALUE (CreateFile).
    using ScopedHandle = std::unique_ptr<void, HandleCloser>;
#endif
}}}
