/*
* Copyright 2020 New Relic Corporation. All rights reserved.
* SPDX-License-Identifier: Apache-2.0
*/
#include "stdafx.h"
#include "CppUnitTest.h"

#include <cstdio>
#include <string>

#include "../ContinuousProfiler/ScopedOsResource.h"

using namespace Microsoft::VisualStudio::CppUnitTestFramework;

namespace NewRelic { namespace Profiler { namespace ContinuousProfiler
{
    TEST_CLASS(ScopedOsResourceTest)
    {
    public:
        TEST_METHOD(ScopedFile_ClosesTheFileWhenItGoesOutOfScope)
        {
            const std::wstring path = TempFilePath(L"scoped-file-scope");
            {
                ScopedFile file(OpenFile(path.c_str(), L"w"));
                Assert::IsTrue(static_cast<bool>(file));
                // The CRT opens without FILE_SHARE_DELETE, so the delete fails while the file is open.
                Assert::IsFalse(::DeleteFileW(path.c_str()) != FALSE);
            }
            Assert::IsTrue(::DeleteFileW(path.c_str()) != FALSE);
        }

        TEST_METHOD(ScopedFile_ResetClosesTheFileBeforeTheScopeEnds)
        {
            const std::wstring path = TempFilePath(L"scoped-file-reset");
            ScopedFile file(OpenFile(path.c_str(), L"w"));
            Assert::IsTrue(static_cast<bool>(file));
            file.reset();
            Assert::IsFalse(static_cast<bool>(file));
            Assert::IsTrue(::DeleteFileW(path.c_str()) != FALSE);
        }

        TEST_METHOD(ScopedFile_EmptyWhenTheOpenFails)
        {
            ScopedFile file(OpenFile(L"Z:\\no-such-directory-for-continuous-profiler-test\\missing.txt", L"r"));
            Assert::IsFalse(static_cast<bool>(file));
        }

        TEST_METHOD(ScopedHandle_ClosesTheHandleWhenItGoesOutOfScope)
        {
            HANDLE raw = nullptr;
            {
                ScopedHandle handle(::OpenThread(THREAD_QUERY_LIMITED_INFORMATION, FALSE, ::GetCurrentThreadId()));
                Assert::IsTrue(static_cast<bool>(handle));
                raw = handle.get();
                DWORD flags = 0;
                Assert::IsTrue(::GetHandleInformation(raw, &flags) != FALSE);
            }
            DWORD flags = 0;
            Assert::IsFalse(::GetHandleInformation(raw, &flags) != FALSE);
            Assert::AreEqual(static_cast<DWORD>(ERROR_INVALID_HANDLE), ::GetLastError());
        }

        TEST_METHOD(ScopedHandle_EmptyWhenTheOpenFails)
        {
            // tid 0 is never a thread: OpenThread returns nullptr, and nothing is closed.
            ScopedHandle handle(::OpenThread(THREAD_QUERY_LIMITED_INFORMATION, FALSE, 0));
            Assert::IsFalse(static_cast<bool>(handle));
        }

    private:
        // _wfopen_s, returning nullptr on failure the way fopen does (the product code's Linux path uses fopen).
        static std::FILE* OpenFile(const wchar_t* path, const wchar_t* mode)
        {
            std::FILE* file = nullptr;
            return ::_wfopen_s(&file, path, mode) == 0 ? file : nullptr;
        }

        static std::wstring TempFilePath(const wchar_t* name)
        {
            wchar_t dir[MAX_PATH + 1] = { 0 };
            Assert::IsTrue(::GetTempPathW(MAX_PATH, dir) != 0);
            std::wstring path(dir);
            path += L"nr-cp-";
            path += name;
            path += L"-";
            path += std::to_wstring(::GetCurrentProcessId());
            path += L".tmp";
            ::DeleteFileW(path.c_str());
            return path;
        }
    };
}}}
