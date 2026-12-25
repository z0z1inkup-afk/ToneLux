#pragma once

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif

#include <windows.h>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cwchar>
#include <string>
#include <algorithm>

namespace ToneLux::TaskbarTap
{
    // {7E5A9C12-4F8B-4A6D-9B3E-2C1D8F7A6E51}
    inline constexpr CLSID CLSID_ToneLuxTaskbarTap = {
        0x7e5a9c12, 0x4f8b, 0x4a6d, { 0x9b, 0x3e, 0x2c, 0x1d, 0x8f, 0x7a, 0x6e, 0x51 }
    };

    inline constexpr const wchar_t* kBridgePipePrefix = L"\\\\.\\pipe\\ToneLux.TaskbarTap.Bridge.";
    inline constexpr const wchar_t* kHostPipePrefix = L"\\\\.\\pipe\\";

    inline std::wstring GetBridgePipeName(DWORD explorerPid)
    {
        return std::wstring(kBridgePipePrefix) + std::to_wstring(explorerPid);
    }

    enum class AppearanceMode : int
    {
        Normal = 0,
        Opaque = 1,
        Clear = 2,
        Blur = 3,
        Acrylic = 4
    };

    struct TaskbarStyleCommand
    {
        std::string cmd;
        int64_t hwnd = 0;
        int mode = 0;
        uint8_t a = 0;
        uint8_t r = 0;
        uint8_t g = 0;
        uint8_t b = 0;
        bool border = true;
        int blurRadius = 12;
        std::string rawJson;
    };

    inline std::wstring GetLogFilePath()
    {
        wchar_t localAppData[MAX_PATH] = {};
        DWORD len = GetEnvironmentVariableW(L"LOCALAPPDATA", localAppData, MAX_PATH);
        if (len == 0 || len >= MAX_PATH)
        {
            return L"";
        }
        std::wstring dir = std::wstring(localAppData) + L"\\ToneLux";
        CreateDirectoryW(dir.c_str(), nullptr);
        return dir + L"\\TaskbarTap.log";
    }

    inline void TapLog(const char* moduleTag, const char* fmt, ...)
    {
        std::wstring path = GetLogFilePath();
        if (path.empty()) return;

        HANDLE hFile = CreateFileW(
            path.c_str(),
            FILE_APPEND_DATA,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            nullptr,
            OPEN_ALWAYS,
            FILE_ATTRIBUTE_NORMAL,
            nullptr);
        if (hFile == INVALID_HANDLE_VALUE) return;

        LARGE_INTEGER fileSize = {};
        if (GetFileSizeEx(hFile, &fileSize) && fileSize.QuadPart > 512 * 1024)
        {
            CloseHandle(hFile);
            hFile = CreateFileW(
                path.c_str(),
                GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                nullptr,
                CREATE_ALWAYS,
                FILE_ATTRIBUTE_NORMAL,
                nullptr);
            if (hFile == INVALID_HANDLE_VALUE) return;
        }

        SYSTEMTIME st = {};
        GetLocalTime(&st);

        char header[128];
        int hLen = snprintf(
            header, sizeof(header),
            "[%04d-%02d-%02d %02d:%02d:%02d.%03d] [%s] [pid:%lu] ",
            st.wYear, st.wMonth, st.wDay,
            st.wHour, st.wMinute, st.wSecond, st.wMilliseconds,
            moduleTag ? moduleTag : "TAP",
            static_cast<unsigned long>(GetCurrentProcessId()));

        char body[1024];
        va_list args;
        va_start(args, fmt);
        int bLen = vsnprintf(body, sizeof(body) - 2, fmt, args);
        va_end(args);

        if (bLen < 0) bLen = 0;
        if (bLen >= static_cast<int>(sizeof(body) - 2)) bLen = static_cast<int>(sizeof(body) - 3);
        body[bLen++] = '\r';
        body[bLen++] = '\n';

        DWORD written = 0;
        if (hLen > 0) WriteFile(hFile, header, static_cast<DWORD>(hLen), &written, nullptr);
        if (bLen > 0) WriteFile(hFile, body, static_cast<DWORD>(bLen), &written, nullptr);
        CloseHandle(hFile);
    }

    namespace JsonLite
    {
        inline void SkipWs(const std::string& s, size_t& pos)
        {
            while (pos < s.size() && (s[pos] == ' ' || s[pos] == '\t' || s[pos] == '\r' || s[pos] == '\n'))
            {
                ++pos;
            }
        }

        inline bool FindKeyValuePos(const std::string& json, const char* key, size_t& outPos)
        {
            std::string needle = std::string("\"") + key + "\"";
            size_t found = json.find(needle);
            while (found != std::string::npos)
            {
                size_t p = found + needle.size();
                SkipWs(json, p);
                if (p < json.size() && json[p] == ':')
                {
                    ++p;
                    SkipWs(json, p);
                    outPos = p;
                    return true;
                }
                found = json.find(needle, found + 1);
            }
            return false;
        }

        inline bool TryGetString(const std::string& json, const char* key, std::string& outVal)
        {
            size_t p = 0;
            if (!FindKeyValuePos(json, key, p) || p >= json.size() || json[p] != '"')
            {
                return false;
            }
            ++p;
            outVal.clear();
            while (p < json.size() && json[p] != '"')
            {
                if (json[p] == '\\' && p + 1 < json.size())
                {
                    ++p;
                }
                outVal.push_back(json[p++]);
            }
            return true;
        }

        inline bool TryGetInt64(const std::string& json, const char* key, int64_t& outVal)
        {
            size_t p = 0;
            if (!FindKeyValuePos(json, key, p) || p >= json.size())
            {
                return false;
            }
            const char* start = json.c_str() + p;
            char* end = nullptr;
            long long v = _strtoi64(start, &end, 10);
            if (end == start) return false;
            outVal = static_cast<int64_t>(v);
            return true;
        }

        inline bool TryGetBool(const std::string& json, const char* key, bool& outVal)
        {
            size_t p = 0;
            if (!FindKeyValuePos(json, key, p) || p >= json.size())
            {
                return false;
            }
            if (json.compare(p, 4, "true") == 0)
            {
                outVal = true;
                return true;
            }
            if (json.compare(p, 5, "false") == 0)
            {
                outVal = false;
                return true;
            }
            return false;
        }

        inline bool ParseArgbHex(const std::string& hex, uint8_t& a, uint8_t& r, uint8_t& g, uint8_t& b)
        {
            size_t start = (!hex.empty() && hex[0] == '#') ? 1 : 0;
            std::string s = hex.substr(start);
            if (s.size() == 6)
            {
                char* end = nullptr;
                unsigned long rgb = strtoul(s.c_str(), &end, 16);
                if (end != s.c_str() + 6) return false;
                a = 255;
                r = static_cast<uint8_t>((rgb >> 16) & 0xFF);
                g = static_cast<uint8_t>((rgb >> 8) & 0xFF);
                b = static_cast<uint8_t>(rgb & 0xFF);
                return true;
            }
            if (s.size() == 8)
            {
                char* end = nullptr;
                unsigned long argb = strtoul(s.c_str(), &end, 16);
                if (end != s.c_str() + 8) return false;
                a = static_cast<uint8_t>((argb >> 24) & 0xFF);
                r = static_cast<uint8_t>((argb >> 16) & 0xFF);
                g = static_cast<uint8_t>((argb >> 8) & 0xFF);
                b = static_cast<uint8_t>(argb & 0xFF);
                return true;
            }
            return false;
        }

        inline bool ParseCommand(const std::string& line, TaskbarStyleCommand& outCmd)
        {
            outCmd = {};
            outCmd.rawJson = line;
            if (!TryGetString(line, "cmd", outCmd.cmd) || outCmd.cmd.empty())
            {
                return false;
            }

            TryGetInt64(line, "hwnd", outCmd.hwnd);

            int64_t modeVal = 0;
            if (TryGetInt64(line, "mode", modeVal))
            {
                outCmd.mode = static_cast<int>(std::clamp<int64_t>(modeVal, 0, 4));
            }

            std::string argb;
            if (TryGetString(line, "argb", argb))
            {
                ParseArgbHex(argb, outCmd.a, outCmd.r, outCmd.g, outCmd.b);
            }

            TryGetBool(line, "border", outCmd.border);

            int64_t radius = 12;
            if (TryGetInt64(line, "blurRadius", radius))
            {
                outCmd.blurRadius = static_cast<int>(std::clamp<int64_t>(radius, 0, 40));
            }
            return true;
        }

        inline std::string EscapeJson(const std::string& s)
        {
            std::string out;
            out.reserve(s.size() + 8);
            for (char c : s)
            {
                if (c == '\\' || c == '"')
                {
                    out.push_back('\\');
                    out.push_back(c);
                }
                else if (c == '\r') out += "\\r";
                else if (c == '\n') out += "\\n";
                else if (c == '\t') out += "\\t";
                else out.push_back(c);
            }
            return out;
        }
    }
}
