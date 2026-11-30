#include "broadcast/core/logger.hpp"

#include <chrono>
#include <cstdio>
#include <ctime>
#include <filesystem>
#include <iostream>

namespace broadcast {

Logger& Logger::Instance() {
    static Logger inst;
    return inst;
}

const char* Logger::LevelToString(LogLevel level) {
    switch (level) {
        case LogLevel::Trace: return "TRACE";
        case LogLevel::Debug: return "DEBUG";
        case LogLevel::Info:  return "INFO";
        case LogLevel::Warn:  return "WARN";
        case LogLevel::Error: return "ERROR";
        case LogLevel::Fatal: return "FATAL";
    }
    return "INFO";
}

LogLevel Logger::LevelFromString(const std::string& s) {
    if (s == "TRACE") return LogLevel::Trace;
    if (s == "DEBUG") return LogLevel::Debug;
    if (s == "WARN" || s == "WARNING") return LogLevel::Warn;
    if (s == "ERROR") return LogLevel::Error;
    if (s == "FATAL") return LogLevel::Fatal;
    return LogLevel::Info;
}

void Logger::Initialize(const std::string& log_dir, LogLevel min_level, bool console_output) {
    std::lock_guard<std::mutex> lock(mutex_);
    log_dir_ = log_dir;
    min_level_ = min_level;
    console_output_ = console_output;
    if (!log_dir_.empty()) {
        std::error_code ec;
        std::filesystem::create_directories(log_dir_, ec);
    }
}

void Logger::Shutdown() {
    std::lock_guard<std::mutex> lock(mutex_);
    if (file_.is_open()) {
        file_.flush();
        file_.close();
    }
}

void Logger::RotateFileIfNeeded(const std::string& date_str) {
    if (log_dir_.empty()) return;
    if (date_str != current_date_ || !file_.is_open()) {
        if (file_.is_open()) file_.close();
        current_date_ = date_str;
        std::filesystem::path p = std::filesystem::path(log_dir_) / ("broadcast_engine_" + date_str + ".log");
        file_.open(p, std::ios::out | std::ios::app);
    }
}

void Logger::Log(LogLevel level, const std::string& component, const std::string& message) {
    if (level < min_level_) return;

    auto now = std::chrono::system_clock::now();
    auto ms = std::chrono::duration_cast<std::chrono::milliseconds>(now.time_since_epoch()) % 1000;
    std::time_t tt = std::chrono::system_clock::to_time_t(now);
    std::tm tm_local{};
#ifdef _WIN32
    localtime_s(&tm_local, &tt);
#else
    localtime_r(&tt, &tm_local);
#endif

    char date_buf[16];
    std::snprintf(date_buf, sizeof(date_buf), "%04d-%02d-%02d",
                  tm_local.tm_year + 1900, tm_local.tm_mon + 1, tm_local.tm_mday);

    char ts_buf[32];
    std::snprintf(ts_buf, sizeof(ts_buf), "%04d-%02d-%02d %02d:%02d:%02d.%03d",
                  tm_local.tm_year + 1900, tm_local.tm_mon + 1, tm_local.tm_mday,
                  tm_local.tm_hour, tm_local.tm_min, tm_local.tm_sec,
                  static_cast<int>(ms.count()));

    std::lock_guard<std::mutex> lock(mutex_);
    RotateFileIfNeeded(date_buf);

    std::string line = std::string(ts_buf) + " [" + LevelToString(level) + "] [" + component + "] " + message;
    if (console_output_) {
        std::ostream& os = (level >= LogLevel::Error) ? std::cerr : std::cout;
        os << line << "\n";
        os.flush();
    }
    if (file_.is_open()) {
        file_ << line << "\n";
        file_.flush();
    }

    recent_.push_back(LogEntry{ts_buf, level, component, message});
    if (recent_.size() > kMaxRecent) {
        recent_.pop_front();
    }
}

std::vector<LogEntry> Logger::GetRecentEntries(size_t limit) const {
    std::lock_guard<std::mutex> lock(mutex_);
    std::vector<LogEntry> out;
    if (recent_.empty()) return out;
    size_t count = std::min(limit, recent_.size());
    out.reserve(count);
    auto start_it = recent_.end() - static_cast<std::ptrdiff_t>(count);
    for (auto it = start_it; it != recent_.end(); ++it) {
        out.push_back(*it);
    }
    return out;
}

} // namespace broadcast
