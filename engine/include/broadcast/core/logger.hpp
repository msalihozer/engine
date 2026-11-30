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

struct LogEntry {
    std::string timestamp;
    LogLevel level = LogLevel::Info;
    std::string component;
    std::string message;
};

class Logger {
public:
    static Logger& Instance();

    void Initialize(const std::string& log_dir, LogLevel min_level = LogLevel::Info, bool console_output = true);
    void Shutdown();

    void Log(LogLevel level, const std::string& component, const std::string& message);
    std::vector<LogEntry> GetRecentEntries(size_t limit = 200) const;

    static const char* LevelToString(LogLevel level);
    static LogLevel LevelFromString(const std::string& s);

private:
    Logger() = default;
    void RotateFileIfNeeded(const std::string& date_str);

    mutable std::mutex mutex_;
    std::string log_dir_;
    std::string current_date_;
    std::ofstream file_;
    LogLevel min_level_ = LogLevel::Info;
    bool console_output_ = true;
    std::deque<LogEntry> recent_;
    static constexpr size_t kMaxRecent = 1000;
};

#define BC_LOG_TRACE(comp, msg) ::broadcast::Logger::Instance().Log(::broadcast::LogLevel::Trace, comp, msg)
#define BC_LOG_DEBUG(comp, msg) ::broadcast::Logger::Instance().Log(::broadcast::LogLevel::Debug, comp, msg)
#define BC_LOG_INFO(comp, msg)  ::broadcast::Logger::Instance().Log(::broadcast::LogLevel::Info,  comp, msg)
#define BC_LOG_WARN(comp, msg)  ::broadcast::Logger::Instance().Log(::broadcast::LogLevel::Warn,  comp, msg)
#define BC_LOG_ERROR(comp, msg) ::broadcast::Logger::Instance().Log(::broadcast::LogLevel::Error, comp, msg)
#define BC_LOG_FATAL(comp, msg) ::broadcast::Logger::Instance().Log(::broadcast::LogLevel::Fatal, comp, msg)

} // namespace broadcast
