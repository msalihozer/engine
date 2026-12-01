#pragma once

#include <deque>
#include <fstream>
#include <mutex>
#include <string>
#include <vector>

namespace broadcast {

enum class LogLevel {
    Trace = 0,
    Debug = 1,
    Info = 2,
    Warn = 3,
    Error = 4,
    Fatal = 5
};

enum class LogCategory {
    Playout = 0,
    Video = 1,
    Audio = 2,
    Hardware = 3,
    System = 4
};

struct LogEntry {
    std::string timestamp;
    LogLevel level = LogLevel::Info;
    LogCategory category = LogCategory::System;
    std::string component;
    std::string message;
};

class Logger {
public:
    static Logger& Instance();

    void Initialize(const std::string& log_dir, LogLevel min_level = LogLevel::Info, bool console_output = true);
    void Shutdown();

    void Log(LogLevel level, const std::string& component, const std::string& message);
    std::vector<LogEntry> GetRecentEntries(
        size_t limit = 250,
        const std::string& category_filter = "",
        LogLevel min_level = LogLevel::Trace) const;
    size_t GetAlarmCount() const;
    std::string GetCurrentDayDir() const;

    static const char* LevelToString(LogLevel level);
    static LogLevel LevelFromString(const std::string& s);
    static const char* CategoryToString(LogCategory cat);
    static LogCategory InferCategory(const std::string& component);

private:
    Logger() = default;
    void RotateFilesIfNeeded(const std::string& date_str);
    void CloseAllFilesLocked();

    mutable std::mutex mutex_;
    std::string log_dir_;
    std::string current_date_;
    std::string current_day_dir_;
    std::ofstream file_all_;
    std::ofstream file_alarms_;
    std::ofstream file_playout_;
    std::ofstream file_av_;
    std::ofstream file_hardware_;
    LogLevel min_level_ = LogLevel::Info;
    bool console_output_ = true;
    std::deque<LogEntry> recent_;
    std::deque<LogEntry> alarms_;
    static constexpr size_t kMaxRecent = 2000;
    static constexpr size_t kMaxAlarms = 500;
};

#define BC_LOG_TRACE(comp, msg) ::broadcast::Logger::Instance().Log(::broadcast::LogLevel::Trace, comp, msg)
#define BC_LOG_DEBUG(comp, msg) ::broadcast::Logger::Instance().Log(::broadcast::LogLevel::Debug, comp, msg)
#define BC_LOG_INFO(comp, msg)  ::broadcast::Logger::Instance().Log(::broadcast::LogLevel::Info,  comp, msg)
#define BC_LOG_WARN(comp, msg)  ::broadcast::Logger::Instance().Log(::broadcast::LogLevel::Warn,  comp, msg)
#define BC_LOG_ERROR(comp, msg) ::broadcast::Logger::Instance().Log(::broadcast::LogLevel::Error, comp, msg)
#define BC_LOG_FATAL(comp, msg) ::broadcast::Logger::Instance().Log(::broadcast::LogLevel::Fatal, comp, msg)

} // namespace broadcast
