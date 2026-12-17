#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
#include <mmsystem.h>

#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <deque>
#include <mutex>
#include <string>

#pragma comment(lib, "ws2_32.lib")
#pragma comment(lib, "user32.lib")
#pragma comment(lib, "winmm.lib")

namespace {

constexpr int kDefaultDataPort = 8910;
constexpr int kDefaultCmdPort = 8911;

HMODULE g_selfModule = nullptr;
std::wstring g_payloadDir;
std::wstring g_logPath;
std::mutex g_logMutex;

DWORD g_pid = 0;
int g_dataPort = kDefaultDataPort;
int g_cmdPort = kDefaultCmdPort;
SOCKET g_dataSock = INVALID_SOCKET;
SOCKET g_cmdSock = INVALID_SOCKET;
sockaddr_in g_dataAddr{};
bool g_wsaInit = false;

std::atomic<bool> g_stopping{ false };
std::atomic<bool> g_byeSent{ false };

std::mutex g_cmdMutex;
std::deque<std::string> g_cmdQueue;

std::string g_gameName = "UnrealGame";
HANDLE g_pipeTx = INVALID_HANDLE_VALUE;
HANDLE g_pipeRx = INVALID_HANDLE_VALUE;

void InitPathsAndLog() {
    wchar_t dllPath[MAX_PATH] = {};
    if (g_selfModule && GetModuleFileNameW(g_selfModule, dllPath, MAX_PATH) > 0) {
        std::wstring p(dllPath);
        auto slash = p.find_last_of(L"\\/");
        if (slash != std::wstring::npos) {
            g_payloadDir = p.substr(0, slash);
            g_logPath = g_payloadDir + L"\\MFP_GameBridge_UE.log";
        }
    }
    if (g_logPath.empty()) {
        wchar_t tmp[MAX_PATH] = {};
        GetTempPathW(MAX_PATH, tmp);
        g_logPath = std::wstring(tmp) + L"MFP_GameBridge_UE.log";
    }

    FILE* fp = nullptr;
    if (_wfopen_s(&fp, g_logPath.c_str(), L"wb") == 0 && fp) {
        SYSTEMTIME st;
        GetLocalTime(&st);
        std::fprintf(fp, "[%04d-%02d-%02d %02d:%02d:%02d] MultiFunPlayer Unreal GameBridge starting...\r\n",
                     st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);
        std::fclose(fp);
    }
}

void LogMsg(const char* level, const char* fmt, ...) {
    std::lock_guard<std::mutex> lock(g_logMutex);
    if (g_logPath.empty()) return;

    char buf[2048];
    va_list args;
    va_start(args, fmt);
    std::vsnprintf(buf, sizeof(buf), fmt, args);
    va_end(args);

    FILE* fp = nullptr;
    if (_wfopen_s(&fp, g_logPath.c_str(), L"ab") == 0 && fp) {
        SYSTEMTIME st;
        GetLocalTime(&st);
        std::fprintf(fp, "[%02d:%02d:%02d.%03d] [%s] %s\r\n",
                     st.wHour, st.wMinute, st.wSecond, st.wMilliseconds, level, buf);
        std::fclose(fp);
    }
}

#define LOG_INFO(...) LogMsg("INFO", __VA_ARGS__)
#define LOG_WARN(...) LogMsg("WARN", __VA_ARGS__)
#define LOG_ERR(...)  LogMsg("ERROR", __VA_ARGS__)

int ReadEnvPort(const char* name, int fallback) {
    char buf[32] = {};
    DWORD n = GetEnvironmentVariableA(name, buf, sizeof(buf));
    if (n > 0 && n < sizeof(buf)) {
        int v = std::atoi(buf);
        if (v >= 1 && v <= 65535) return v;
    }
    return fallback;
}

void SendUdpRaw(const char* data, size_t len) {
    if (g_dataSock == INVALID_SOCKET || !data || len == 0) return;
    sendto(g_dataSock, data, static_cast<int>(len), 0,
           reinterpret_cast<const sockaddr*>(&g_dataAddr), sizeof(g_dataAddr));
}

void SendByeOnce() {
    if (g_byeSent.exchange(true, std::memory_order_acq_rel)) return;
    char buf[64];
    int n = std::snprintf(buf, sizeof(buf), "{\"type\":\"bye\",\"pid\":%lu}", static_cast<unsigned long>(g_pid));
    if (n > 0) SendUdpRaw(buf, static_cast<size_t>(n));
    LOG_INFO("Sent bye packet (pid=%lu)", static_cast<unsigned long>(g_pid));
}

void InitSockets() {
    WSADATA wsa{};
    if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0) {
        LOG_ERR("WSAStartup failed");
        return;
    }
    g_wsaInit = true;
    g_dataPort = ReadEnvPort("MFP_BRIDGE_DATA_PORT", kDefaultDataPort);
    g_cmdPort = ReadEnvPort("MFP_BRIDGE_CMD_PORT", kDefaultCmdPort);

    g_dataSock = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
    g_dataAddr.sin_family = AF_INET;
    g_dataAddr.sin_port = htons(static_cast<u_short>(g_dataPort));
    inet_pton(AF_INET, "127.0.0.1", &g_dataAddr.sin_addr);

    g_cmdSock = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
    if (g_cmdSock != INVALID_SOCKET) {
        u_long nonBlock = 1;
        ioctlsocket(g_cmdSock, FIONBIO, &nonBlock);
        sockaddr_in bindAddr{};
        bindAddr.sin_family = AF_INET;
        bindAddr.sin_port = htons(static_cast<u_short>(g_cmdPort));
        inet_pton(AF_INET, "127.0.0.1", &bindAddr.sin_addr);
        if (bind(g_cmdSock, reinterpret_cast<const sockaddr*>(&bindAddr), sizeof(bindAddr)) == SOCKET_ERROR) {
            LOG_WARN("Command UDP bind(%d) failed: %d", g_cmdPort, WSAGetLastError());
            closesocket(g_cmdSock);
            g_cmdSock = INVALID_SOCKET;
        }
    }

    LOG_INFO("UDP transport ready pid=%lu dataPort=%d cmdPort=%d",
             static_cast<unsigned long>(g_pid), g_dataPort, g_cmdPort);
}

struct WindowSizeCtx {
    DWORD pid;
    int bestArea;
    int width;
    int height;
};

BOOL CALLBACK EnumGameWindowProc(HWND hwnd, LPARAM lParam) {
    auto* ctx = reinterpret_cast<WindowSizeCtx*>(lParam);
    DWORD wpid = 0;
    GetWindowThreadProcessId(hwnd, &wpid);
    if (wpid != ctx->pid || !IsWindowVisible(hwnd)) return TRUE;

    RECT rc{};
    if (GetClientRect(hwnd, &rc)) {
        int w = rc.right - rc.left;
        int h = rc.bottom - rc.top;
        int area = w * h;
        if (w >= 200 && h >= 150 && area > ctx->bestArea) {
            ctx->bestArea = area;
            ctx->width = w;
            ctx->height = h;
        }
    }
    return TRUE;
}

void QueryGameClientSize(int& w, int& h) {
    WindowSizeCtx ctx{ g_pid, 0, 0, 0 };
    EnumWindows(EnumGameWindowProc, reinterpret_cast<LPARAM>(&ctx));
    w = ctx.width;
    h = ctx.height;
}

std::string DeriveGameNameUtf8() {
    wchar_t exePath[MAX_PATH] = {};
    if (GetModuleFileNameW(nullptr, exePath, MAX_PATH) == 0)
        return "UnrealGame";
    std::wstring p(exePath);
    auto slash = p.find_last_of(L"\\/");
    std::wstring name = slash != std::wstring::npos ? p.substr(slash + 1) : p;
    auto dot = name.find_last_of(L'.');
    if (dot != std::wstring::npos) name = name.substr(0, dot);
    // Strip -Win64-Shipping suffix for cleaner display
    const std::wstring suffix = L"-Win64-Shipping";
    if (name.size() > suffix.size() && name.compare(name.size() - suffix.size(), suffix.size(), suffix) == 0)
        name = name.substr(0, name.size() - suffix.size());

    int len = WideCharToMultiByte(CP_UTF8, 0, name.c_str(), static_cast<int>(name.size()), nullptr, 0, nullptr, nullptr);
    if (len <= 0) return "UnrealGame";
    std::string utf8(static_cast<size_t>(len), '\0');
    WideCharToMultiByte(CP_UTF8, 0, name.c_str(), static_cast<int>(name.size()), utf8.data(), len, nullptr, nullptr);
    return utf8;
}

DWORD WINAPI CmdListenerThreadProc(LPVOID) {
    char buf[4096];
    while (!g_stopping.load(std::memory_order_relaxed)) {
        if (g_cmdSock == INVALID_SOCKET) {
            Sleep(100);
            continue;
        }
        fd_set rfds;
        FD_ZERO(&rfds);
        FD_SET(g_cmdSock, &rfds);
        timeval tv{ 0, 25000 }; // 25ms
        int ready = select(0, &rfds, nullptr, nullptr, &tv);
        if (ready <= 0) continue;

        for (int i = 0; i < 32; ++i) {
            sockaddr_in from{};
            int fromLen = sizeof(from);
            int n = recvfrom(g_cmdSock, buf, sizeof(buf) - 1, 0,
                             reinterpret_cast<sockaddr*>(&from), &fromLen);
            if (n <= 0) break;
            // Strip newlines so line protocol stays clean
            std::string cmd;
            cmd.reserve(static_cast<size_t>(n));
            for (int k = 0; k < n; ++k) {
                if (buf[k] != '\r' && buf[k] != '\n')
                    cmd.push_back(buf[k]);
            }
            if (!cmd.empty()) {
                std::lock_guard<std::mutex> lock(g_cmdMutex);
                if (g_cmdQueue.size() < 64)
                    g_cmdQueue.push_back(std::move(cmd));
            }
        }
    }
    return 0;
}

void HandlePipeLine(const std::string& line) {
    if (line.empty()) return;

    if (line.size() > 2 && line[0] == 'S' && line[1] == ' ') {
        SendUdpRaw(line.data() + 2, line.size() - 2);
        return;
    }

    if (line[0] == 'P') {
        std::string reply;
        reply.reserve(512);
        char idLine[320];
        std::snprintf(idLine, sizeof(idLine), "I %lu %s\n", static_cast<unsigned long>(g_pid), g_gameName.c_str());
        reply += idLine;

        int w = 0, h = 0;
        QueryGameClientSize(w, h);
        char meta[96];
        std::snprintf(meta, sizeof(meta), "W %d %d %llu\n", w, h, static_cast<unsigned long long>(GetTickCount64()));
        reply += meta;

        {
            std::lock_guard<std::mutex> lock(g_cmdMutex);
            while (!g_cmdQueue.empty()) {
                reply += "C ";
                reply += g_cmdQueue.front();
                reply.push_back('\n');
                g_cmdQueue.pop_front();
            }
        }
        reply += "OK\n";

        DWORD written = 0;
        WriteFile(g_pipeRx, reply.data(), static_cast<DWORD>(reply.size()), &written, nullptr);
        FlushFileBuffers(g_pipeRx);
        return;
    }

    if (line.size() > 2 && line[0] == 'L' && line[1] == ' ') {
        LOG_INFO("[Lua] %s", line.c_str() + 2);
        return;
    }
}

DWORD WINAPI PipeServerThreadProc(LPVOID) {
    char readBuf[65536];
    std::string accum;
    accum.reserve(131072);

    while (!g_stopping.load(std::memory_order_relaxed)) {
        BOOL okTx = ConnectNamedPipe(g_pipeTx, nullptr) ? TRUE : (GetLastError() == ERROR_PIPE_CONNECTED);
        if (!okTx || g_stopping.load()) break;

        BOOL okRx = ConnectNamedPipe(g_pipeRx, nullptr) ? TRUE : (GetLastError() == ERROR_PIPE_CONNECTED);
        if (!okRx || g_stopping.load()) {
            DisconnectNamedPipe(g_pipeTx);
            break;
        }

        LOG_INFO("Lua mod connected to named pipes.");
        accum.clear();

        while (!g_stopping.load(std::memory_order_relaxed)) {
            DWORD bytesRead = 0;
            if (!ReadFile(g_pipeTx, readBuf, sizeof(readBuf), &bytesRead, nullptr) || bytesRead == 0)
                break;

            accum.append(readBuf, bytesRead);
            size_t pos = 0;
            while (true) {
                size_t nl = accum.find('\n', pos);
                if (nl == std::string::npos) break;
                size_t end = nl;
                if (end > pos && accum[end - 1] == '\r') end--;
                HandlePipeLine(accum.substr(pos, end - pos));
                pos = nl + 1;
            }
            if (pos > 0) accum.erase(0, pos);
            if (accum.size() > 512 * 1024) accum.clear();
        }

        DisconnectNamedPipe(g_pipeRx);
        DisconnectNamedPipe(g_pipeTx);
        LOG_INFO("Lua mod disconnected from named pipes.");
    }
    return 0;
}

DWORD WINAPI BootstrapThreadProc(LPVOID) {
    // 提高系统定时器精度到 1ms，避免 UE4SS LoopAsync 受默认 15.6ms 节拍限制导致骨架掉帧
    timeBeginPeriod(1);
    g_pid = GetCurrentProcessId();
    InitPathsAndLog();
    LOG_INFO("Bootstrap started pid=%lu", static_cast<unsigned long>(g_pid));

    InitSockets();

    // Use fixed local Named Pipe names so Lua never depends on CRT getenv() caching (works for both Launch and Attach!)
    const char* txName = "\\\\.\\pipe\\MFP_UE_TX";
    const char* rxName = "\\\\.\\pipe\\MFP_UE_RX";

    g_pipeTx = CreateNamedPipeA(
        txName,
        PIPE_ACCESS_INBOUND,
        PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
        PIPE_UNLIMITED_INSTANCES, 65536, 262144, 0, nullptr);
    g_pipeRx = CreateNamedPipeA(
        rxName,
        PIPE_ACCESS_OUTBOUND,
        PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
        PIPE_UNLIMITED_INSTANCES, 65536, 65536, 0, nullptr);

    if (g_pipeTx == INVALID_HANDLE_VALUE || g_pipeRx == INVALID_HANDLE_VALUE) {
        LOG_ERR("CreateNamedPipe failed: err=%lu", GetLastError());
        return 0;
    }

    g_gameName = DeriveGameNameUtf8();
    LOG_INFO("Named pipes ready (%s / %s, game=%s)", txName, rxName, g_gameName.c_str());

    HANDLE hCmd = CreateThread(nullptr, 0, CmdListenerThreadProc, nullptr, 0, nullptr);
    if (hCmd) CloseHandle(hCmd);
    HANDLE hPipe = CreateThread(nullptr, 0, PipeServerThreadProc, nullptr, 0, nullptr);
    if (hPipe) CloseHandle(hPipe);

    // Load UE4SS.dll from the same payload-ue folder (zero game-directory pollution!)
    Sleep(150);
    if (!g_payloadDir.empty()) {
        std::wstring ue4ssPath = g_payloadDir + L"\\UE4SS.dll";
        HMODULE hUe4ss = LoadLibraryW(ue4ssPath.c_str());
        if (hUe4ss) {
            LOG_INFO("Loaded UE4SS.dll cleanly from payload-ue (handle=0x%p)", hUe4ss);
        } else {
            LOG_ERR("LoadLibraryW(UE4SS.dll) failed: err=%lu", GetLastError());
        }
    }

    return 0;
}

} // namespace

BOOL APIENTRY DllMain(HMODULE hModule, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) {
        g_selfModule = hModule;
        DisableThreadLibraryCalls(hModule);
        HANDLE h = CreateThread(nullptr, 0, BootstrapThreadProc, nullptr, 0, nullptr);
        if (h) CloseHandle(h);
    } else if (reason == DLL_PROCESS_DETACH) {
        g_stopping.store(true, std::memory_order_release);
        SendByeOnce();
        timeEndPeriod(1);
    }
    return TRUE;
}
