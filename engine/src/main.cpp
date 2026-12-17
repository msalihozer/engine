#include "broadcast/service/engine_runner.hpp"
#include "broadcast/core/logger.hpp"

#ifdef _WIN32
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#endif

#include <atomic>
#include <chrono>
#include <csignal>
#include <filesystem>
#include <iostream>
#include <string>
#include <thread>
#include <vector>

namespace {

std::atomic<bool> g_stop_requested{false};
std::string g_config_path;
std::wstring g_service_name = L"BroadcastEngineService";

#ifdef _WIN32
SERVICE_STATUS g_svc_status{};
SERVICE_STATUS_HANDLE g_svc_status_handle = nullptr;
HANDLE g_svc_stop_event = nullptr;

void ReportServiceStatus(DWORD current_state, DWORD win32_exit_code, DWORD wait_hint) {
    static DWORD check_point = 1;
    g_svc_status.dwCurrentState = current_state;
    g_svc_status.dwWin32ExitCode = win32_exit_code;
    g_svc_status.dwWaitHint = wait_hint;
    g_svc_status.dwControlsAccepted = (current_state == SERVICE_START_PENDING) ? 0 : (SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN);
    g_svc_status.dwCheckPoint = (current_state == SERVICE_RUNNING || current_state == SERVICE_STOPPED) ? 0 : check_point++;
    if (g_svc_status_handle) {
        SetServiceStatus(g_svc_status_handle, &g_svc_status);
    }
}

void WINAPI ServiceCtrlHandler(DWORD ctrl_code) {
    if (ctrl_code == SERVICE_CONTROL_STOP || ctrl_code == SERVICE_CONTROL_SHUTDOWN) {
        ReportServiceStatus(SERVICE_STOP_PENDING, NO_ERROR, 10000);
        g_stop_requested.store(true, std::memory_order_release);
        if (g_svc_stop_event) SetEvent(g_svc_stop_event);
    }
}

void WINAPI ServiceMain(DWORD /*argc*/, LPWSTR* /*argv*/) {
    g_svc_status_handle = RegisterServiceCtrlHandlerW(g_service_name.c_str(), ServiceCtrlHandler);
    if (!g_svc_status_handle) return;

    g_svc_status.dwServiceType = SERVICE_WIN32_OWN_PROCESS;
    g_svc_status.dwServiceSpecificExitCode = 0;
    ReportServiceStatus(SERVICE_START_PENDING, NO_ERROR, 5000);

    g_svc_stop_event = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    broadcast::EngineRunner runner;
    if (!runner.Start(g_config_path, false)) {
        ReportServiceStatus(SERVICE_STOPPED, ERROR_SERVICE_SPECIFIC_ERROR, 0);
        if (g_svc_stop_event) CloseHandle(g_svc_stop_event);
        return;
    }

    ReportServiceStatus(SERVICE_RUNNING, NO_ERROR, 0);
    if (g_svc_stop_event) {
        WaitForSingleObject(g_svc_stop_event, INFINITE);
        CloseHandle(g_svc_stop_event);
    }

    runner.Stop();
    ReportServiceStatus(SERVICE_STOPPED, NO_ERROR, 0);
}

BOOL WINAPI ConsoleCtrlHandler(DWORD ctrl_type) {
    if (ctrl_type == CTRL_C_EVENT || ctrl_type == CTRL_BREAK_EVENT || ctrl_type == CTRL_CLOSE_EVENT) {
        g_stop_requested.store(true, std::memory_order_release);
        return TRUE;
    }
    return FALSE;
}
#endif

} // namespace

int main(int argc, char** argv) {
    bool force_console = false;
    bool force_service = false;

    for (int i = 1; i < argc; ++i) {
        std::string arg = argv[i];
        if (arg == "--console") {
            force_console = true;
        } else if (arg == "--service") {
            force_service = true;
        } else if ((arg == "--config" || arg == "-c") && i + 1 < argc) {
            g_config_path = argv[++i];
        } else if (arg == "--service-name" && i + 1 < argc) {
            std::string sn = argv[++i];
            if (!sn.empty()) {
                g_service_name.assign(sn.begin(), sn.end());
            }
        } else if (arg == "--help" || arg == "-h") {
            std::cout << "BroadcastEngineService - 1080i50 MXF Broadcast Playout & Ingest Engine\n"
                      << "Usage:\n"
                      << "  BroadcastEngineService.exe --console [--config <path>] [--service-name <name>]\n"
                      << "  BroadcastEngineService.exe --service [--config <path>] [--service-name <name>]\n";
            return 0;
        }
    }

#ifdef _WIN32
    // Per-service single-instance guard (allows HD=BroadcastEngineService + WAY=BroadcastEngineServiceWay side-by-side!)
    std::wstring mutex_name = L"Global\\" + g_service_name + L"_SingleInstance_v1";
    HANDLE single_instance_mutex = CreateMutexW(nullptr, TRUE, mutex_name.c_str());
    if (!single_instance_mutex || GetLastError() == ERROR_ALREADY_EXISTS) {
        std::cerr << "[FATAL] Another instance of this service is ALREADY running! "
                  << "Refusing to start a duplicate instance on the same channel.\n";
        if (single_instance_mutex) CloseHandle(single_instance_mutex);
        return 2;
    }

    // Resolve default config path next to executable (prefers installed config\engine.json over engine.default.json)
    wchar_t exe_buf[MAX_PATH];
    std::filesystem::path exe_dir;
    if (GetModuleFileNameW(nullptr, exe_buf, MAX_PATH) > 0) {
        exe_dir = std::filesystem::path(exe_buf).parent_path();
    }

    if (g_config_path.empty()) {
        std::vector<std::filesystem::path> candidates = {
            exe_dir / "config" / "engine.json",
            std::filesystem::path("config") / "engine.json",
            exe_dir / "config" / "engine.default.json",
            std::filesystem::path("config") / "engine.default.json",
            exe_dir / "engine.json",
            exe_dir / "engine.default.json"
        };
        for (const auto& c : candidates) {
            if (std::filesystem::exists(c)) {
                g_config_path = c.string();
                break;
            }
        }
        if (g_config_path.empty()) {
            g_config_path = (exe_dir / "config" / "engine.json").string();
        }
    } else if (!std::filesystem::exists(g_config_path) && !exe_dir.empty()) {
        auto candidate = exe_dir / g_config_path;
        if (std::filesystem::exists(candidate)) {
            g_config_path = candidate.string();
        }
    }

    if (force_service || (!force_console && GetConsoleWindow() == nullptr)) {
        std::vector<wchar_t> svc_name_buf(g_service_name.begin(), g_service_name.end());
        svc_name_buf.push_back(L'\0');
        SERVICE_TABLE_ENTRYW table[] = {
            { svc_name_buf.data(), ServiceMain },
            { nullptr, nullptr }
        };
        if (StartServiceCtrlDispatcherW(table)) {
            return 0;
        }
        // Fallback to console mode if launched interactively without SCM
    }

    SetConsoleCtrlHandler(ConsoleCtrlHandler, TRUE);
#endif

    broadcast::EngineRunner runner;
    if (!runner.Start(g_config_path, true)) {
        std::cerr << "Failed to start BroadcastEngineService.\n";
        return 1;
    }

    std::cout << "Press Ctrl+C to stop BroadcastEngineService...\n";
    while (!g_stop_requested.load(std::memory_order_acquire) && runner.IsRunning()) {
        std::this_thread::sleep_for(std::chrono::milliseconds(100));
    }

    runner.Stop();
    return 0;
}
