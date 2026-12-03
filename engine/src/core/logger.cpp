#include "broadcast/core/logger.hpp"

#include <algorithm>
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

const char* Logger::CategoryToString(LogCategory cat) {
    switch (cat) {
        case LogCategory::Playout:  return "PLAYOUT";
        case LogCategory::Video:    return "VIDEO";
        case LogCategory::Audio:    return "AUDIO";
        case LogCategory::Hardware: return "HARDWARE";
        case LogCategory::System:   return "SYSTEM";
    }
    return "SYSTEM";
}

LogCategory Logger::InferCategory(const std::string& component) {
    if (component == "PlaylistEngine" || component == "ClipAudit" || component == "Graphics" ||
        component == "MxfReader" || component == "DecoderSlot" || component == "MxfWriter") {
        return LogCategory::Playout;
    }
    if (component == "VideoHealth" || component == "HardwareHealth") {
        return LogCategory::Video;
    }
    if (component == "AudioHealth") {
        return LogCategory::Audio;
    }
    if (component == "AjaNtv2" || component == "GenlockHealth" ||
        component == "DeckLink" || component == "VirtualSDI" || component == "BackendFactory") {
        return LogCategory::Hardware;
    }
    return LogCategory::System;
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

void Logger::CloseAllFilesLocked() {
    auto close_one = [](std::ofstream& f) {
        if (f.is_open()) {
            f.flush();
            f.close();
        }
    };
    close_one(file_all_);
    close_one(file_alarms_);
    close_one(file_playout_);
    close_one(file_av_);
    close_one(file_hardware_);
}

void Logger::Shutdown() {
    std::lock_guard<std::mutex> lock(mutex_);
    CloseAllFilesLocked();
}

void Logger::RotateFilesIfNeeded(const std::string& date_str) {
    if (log_dir_.empty()) return;
    if (date_str != current_date_ || !file_all_.is_open()) {
        CloseAllFilesLocked();
        current_date_ = date_str;
        std::filesystem::path day_dir = std::filesystem::path(log_dir_) / date_str;
        std::error_code ec;
        std::filesystem::create_directories(day_dir, ec);
        current_day_dir_ = day_dir.string();

        auto open_with_header = [](std::ofstream& f, const std::filesystem::path& p, const char* title) {
            std::error_code sec;
            bool need_hdr = !std::filesystem::exists(p, sec) || (std::filesystem::file_size(p, sec) == 0);
            f.open(p, std::ios::out | std::ios::app);
            if (f.is_open() && need_hdr) {
                f << "# ==========================================================================\n";
                f << "# Broadcast Engine — " << title << "\n";
                f << "# Tarih/Saat              | Seviye | Grup     | Kaynak         | Aciklama\n";
                f << "# ==========================================================================\n";
                f.flush();
            }
        };

        open_with_header(file_all_,      day_dir / "all.log",           "TUM GUNLUKLER (ALL)");
        open_with_header(file_alarms_,   day_dir / "alarms.log",        "ALARMLAR (WARN / ERROR / FATAL)");
        open_with_header(file_playout_,  day_dir / "playout.log",       "YAYIN AKISI & KLIP DENETIMI (PLAYOUT)");
        open_with_header(file_av_,       day_dir / "video_audio.log",   "VIDEO & SES SAGLIGI (DROP / UNDERRUN / SILENCE)");
        open_with_header(file_hardware_, day_dir / "hardware_ref.log",  "DONANIM & GENLOCK / REFERENCE (AJA SDI)");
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

    const LogCategory cat = InferCategory(component);

    char prefix[96];
    std::snprintf(prefix, sizeof(prefix), "%s | %-5s | %-8s | %-14s | ",
                  ts_buf, LevelToString(level), CategoryToString(cat), component.c_str());
    std::string line = std::string(prefix) + message;

    std::lock_guard<std::mutex> lock(mutex_);
    RotateFilesIfNeeded(date_buf);

    if (console_output_) {
        std::ostream& os = (level >= LogLevel::Error) ? std::cerr : std::cout;
        os << line << "\n";
        os.flush();
    }

    auto write_line = [&line](std::ofstream& f) {
        if (f.is_open()) {
            f << line << "\n";
            f.flush();
        }
    };

    write_line(file_all_);
    if (level >= LogLevel::Warn) {
        write_line(file_alarms_);
    }
    switch (cat) {
        case LogCategory::Playout:
            write_line(file_playout_);
            break;
        case LogCategory::Video:
        case LogCategory::Audio:
            write_line(file_av_);
            break;
        case LogCategory::Hardware:
            write_line(file_hardware_);
            break;
        case LogCategory::System:
            break;
    }

    LogEntry entry{ts_buf, level, cat, component, message};
    recent_.push_back(entry);
    if (recent_.size() > kMaxRecent) {
        recent_.pop_front();
    }
    if (level >= LogLevel::Warn) {
        alarms_.push_back(std::move(entry));
        if (alarms_.size() > kMaxAlarms) {
            alarms_.pop_front();
        }
    }
}

std::vector<LogEntry> Logger::GetRecentEntries(
    size_t limit,
    const std::string& category_filter,
    LogLevel min_level) const {
    std::lock_guard<std::mutex> lock(mutex_);
    std::vector<LogEntry> out;

    const bool alarms_only = (category_filter == "ALARMS" || category_filter == "ALARM");
    const auto& src = alarms_only ? alarms_ : recent_;
    if (src.empty()) return out;

    for (const auto& e : src) {
        if (e.level < min_level) continue;
        if (!alarms_only && !category_filter.empty() && category_filter != "ALL") {
            std::string cat_str = CategoryToString(e.category);
            if (category_filter == "AV") {
                if (e.category != LogCategory::Video && e.category != LogCategory::Audio) continue;
            } else if (cat_str != category_filter) {
                continue;
            }
        }
        out.push_back(e);
    }

    if (out.size() > limit) {
        out.erase(out.begin(), out.end() - static_cast<std::ptrdiff_t>(limit));
    }
    return out;
}

size_t Logger::GetAlarmCount() const {
    std::lock_guard<std::mutex> lock(mutex_);
    return alarms_.size();
}

std::string Logger::GetCurrentDayDir() const {
    std::lock_guard<std::mutex> lock(mutex_);
    return current_day_dir_;
}

} // namespace broadcast
