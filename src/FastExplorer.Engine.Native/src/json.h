// Minimal JSON writer used for every message the engine emits.
// MIT License. Copyright (c) FastExplorer contributors.

#pragma once

#include "common.h"

#include <cstring>

namespace fe::json {

// Appends a JSON string literal. Text is UTF-16 internally; transcode once and
// escape what JSON requires.
inline void WriteString(std::string& out, const wchar_t* text)
{
    out.push_back('"');
    if (text != nullptr && *text != L'\0')
    {
        const int need = ::WideCharToMultiByte(CP_UTF8, 0, text, -1, nullptr, 0, nullptr, nullptr);
        if (need > 1)
        {
            std::string utf8(static_cast<size_t>(need), '\0');
            ::WideCharToMultiByte(CP_UTF8, 0, text, -1, utf8.data(), need, nullptr, nullptr);
            // -1 above includes the terminator; drop it from the literal.
            for (size_t i = 0; i + 1 < utf8.size(); ++i)
            {
                const unsigned char c = static_cast<unsigned char>(utf8[i]);
                switch (c)
                {
                case '"': out += "\\\""; break;
                case '\\': out += "\\\\"; break;
                case '\b': out += "\\b"; break;
                case '\f': out += "\\f"; break;
                case '\n': out += "\\n"; break;
                case '\r': out += "\\r"; break;
                case '\t': out += "\\t"; break;
                default:
                    if (c < 0x20)
                    {
                        char escaped[8];
                        std::snprintf(escaped, sizeof(escaped), "\\u%04x", static_cast<unsigned>(c));
                        out += escaped;
                    }
                    else
                    {
                        out.push_back(static_cast<char>(c));
                    }
                }
            }
        }
    }
    out.push_back('"');
}

inline void WriteString(std::string& out, const std::wstring& text) { WriteString(out, text.c_str()); }
inline void WriteString(std::string& out, const char* text)
{
    const std::wstring wide = (text == nullptr) ? std::wstring() : std::wstring(text, text + std::strlen(text));
    WriteString(out, wide.c_str());
}

inline void WriteBool(std::string& out, bool value) { out += value ? "true" : "false"; }
inline void WriteNumber(std::string& out, unsigned long long value) { out += std::to_string(value); }
inline void WriteNumber(std::string& out, long long value) { out += std::to_string(value); }

// Converts UTF-16 text to UTF-8 bytes (no quoting or escaping).
inline std::string ToUtf8(const std::wstring& text)
{
    if (text.empty())
    {
        return {};
    }
    const int need = ::WideCharToMultiByte(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), nullptr, 0,
        nullptr, nullptr);
    if (need <= 0)
    {
        return {};
    }
    std::string out(static_cast<size_t>(need), '\0');
    ::WideCharToMultiByte(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), out.data(), need, nullptr, nullptr);
    return out;
}

inline std::wstring FromUtf8(const std::string& text)
{
    if (text.empty())
    {
        return {};
    }
    const int need = ::MultiByteToWideChar(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), nullptr, 0);
    if (need <= 0)
    {
        return {};
    }
    std::wstring wide(static_cast<size_t>(need), L'\0');
    ::MultiByteToWideChar(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), wide.data(), need);
    return wide;
}

} // namespace fe::json
