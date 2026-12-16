// FastExplorer copy engine — shared declarations.
// MIT License. Copyright (c) FastExplorer contributors.

#pragma once

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
// We call the W (Unicode) entry points explicitly; the generic aliases are unused.
#ifndef UNICODE
#define UNICODE
#endif
#ifndef _UNICODE
#define _UNICODE
#endif

#include <windows.h>
#include <winternl.h>

#undef GetCurrentTime

#include <atomic>
#include <cstdint>
#include <cstdio>
#include <memory>
#include <mutex>
#include <string>
#include <utility>
#include <vector>

namespace fe {

using u8 = std::uint8_t;
using u32 = std::uint32_t;
using u64 = std::uint64_t;

constexpr wchar_t kEngineName[] = L"FastExplorer.Engine";
constexpr wchar_t kEngineVersion[] = L"0.1.0";

} // namespace fe
