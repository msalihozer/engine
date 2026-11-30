#pragma once

#include <cctype>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <iomanip>
#include <map>
#include <sstream>
#include <stdexcept>
#include <string>
#include <variant>
#include <vector>

namespace broadcast {

// Minimal, zero-dependency, UTF-8 safe JSON value for config, IPC, and state persistence.
class JsonValue {
public:
    using Object = std::map<std::string, JsonValue>;
    using Array = std::vector<JsonValue>;

    enum class Type { Null, Bool, Int, Double, String, Array, Object };

    JsonValue() : data_(std::monostate{}) {}
    JsonValue(std::nullptr_t) : data_(std::monostate{}) {}
    JsonValue(bool b) : data_(b) {}
    JsonValue(int v) : data_(static_cast<int64_t>(v)) {}
    JsonValue(int64_t v) : data_(v) {}
    JsonValue(uint64_t v) : data_(static_cast<int64_t>(v)) {}
    JsonValue(double v) : data_(v) {}
    JsonValue(const char* s) : data_(std::string(s ? s : "")) {}
    JsonValue(std::string s) : data_(std::move(s)) {}
    JsonValue(Array a) : data_(std::move(a)) {}
    JsonValue(Object o) : data_(std::move(o)) {}

    static JsonValue MakeObject() { return JsonValue(Object{}); }
    static JsonValue MakeArray() { return JsonValue(Array{}); }

    Type GetType() const {
        if (std::holds_alternative<std::monostate>(data_)) return Type::Null;
        if (std::holds_alternative<bool>(data_)) return Type::Bool;
        if (std::holds_alternative<int64_t>(data_)) return Type::Int;
        if (std::holds_alternative<double>(data_)) return Type::Double;
        if (std::holds_alternative<std::string>(data_)) return Type::String;
        if (std::holds_alternative<Array>(data_)) return Type::Array;
        return Type::Object;
    }

    bool IsNull() const { return GetType() == Type::Null; }
    bool IsBool() const { return GetType() == Type::Bool; }
    bool IsNumber() const { return GetType() == Type::Int || GetType() == Type::Double; }
    bool IsString() const { return GetType() == Type::String; }
    bool IsArray() const { return GetType() == Type::Array; }
    bool IsObject() const { return GetType() == Type::Object; }

    bool AsBool(bool def = false) const {
        if (auto* p = std::get_if<bool>(&data_)) return *p;
        return def;
    }

    int64_t AsInt(int64_t def = 0) const {
        if (auto* p = std::get_if<int64_t>(&data_)) return *p;
        if (auto* d = std::get_if<double>(&data_)) return static_cast<int64_t>(*d);
        return def;
    }

    double AsDouble(double def = 0.0) const {
        if (auto* d = std::get_if<double>(&data_)) return *d;
        if (auto* p = std::get_if<int64_t>(&data_)) return static_cast<double>(*p);
        return def;
    }

    std::string AsString(const std::string& def = "") const {
        if (auto* s = std::get_if<std::string>(&data_)) return *s;
        return def;
    }

    const Array& AsArray() const {
        static const Array empty;
        if (auto* a = std::get_if<Array>(&data_)) return *a;
        return empty;
    }

    Array& MutableArray() {
        if (!IsArray()) data_ = Array{};
        return std::get<Array>(data_);
    }

    const Object& AsObject() const {
        static const Object empty;
        if (auto* o = std::get_if<Object>(&data_)) return *o;
        return empty;
    }

    Object& MutableObject() {
        if (!IsObject()) data_ = Object{};
        return std::get<Object>(data_);
    }

    JsonValue& operator[](const std::string& key) {
        return MutableObject()[key];
    }

    const JsonValue* Find(const std::string& key) const {
        if (auto* o = std::get_if<Object>(&data_)) {
            auto it = o->find(key);
            if (it != o->end()) return &it->second;
        }
        return nullptr;
    }

    void PushBack(JsonValue v) {
        MutableArray().push_back(std::move(v));
    }

    std::string Dump(bool pretty = false, int indent = 0) const {
        std::ostringstream oss;
        DumpImpl(oss, pretty, indent);
        return oss.str();
    }

    static bool Parse(const std::string& text, JsonValue& out, std::string* err = nullptr) {
        size_t pos = 0;
        if (text.size() >= 3 &&
            static_cast<unsigned char>(text[0]) == 0xEF &&
            static_cast<unsigned char>(text[1]) == 0xBB &&
            static_cast<unsigned char>(text[2]) == 0xBF) {
            pos = 3; // Skip optional UTF-8 BOM (e.g. from Windows PowerShell)
        }
        SkipWs(text, pos);
        if (!ParseValue(text, pos, out, err)) return false;
        SkipWs(text, pos);
        if (pos != text.size()) {
            if (err) *err = "Unexpected trailing characters in JSON";
            return false;
        }
        return true;
    }

private:
    std::variant<std::monostate, bool, int64_t, double, std::string, Array, Object> data_;

    static void EscapeString(std::ostringstream& oss, const std::string& s) {
        oss << '"';
        for (unsigned char c : s) {
            switch (c) {
                case '"': oss << "\\\""; break;
                case '\\': oss << "\\\\"; break;
                case '\b': oss << "\\b"; break;
                case '\f': oss << "\\f"; break;
                case '\n': oss << "\\n"; break;
                case '\r': oss << "\\r"; break;
                case '\t': oss << "\\t"; break;
                default:
                    if (c < 0x20) {
                        char buf[8];
                        std::snprintf(buf, sizeof(buf), "\\u%04x", c);
                        oss << buf;
                    } else {
                        oss << static_cast<char>(c);
                    }
            }
        }
        oss << '"';
    }

    void DumpImpl(std::ostringstream& oss, bool pretty, int indent) const {
        auto pad = [&](int n) {
            for (int i = 0; i < n; ++i) oss << ' ';
        };
        switch (GetType()) {
            case Type::Null: oss << "null"; break;
            case Type::Bool: oss << (std::get<bool>(data_) ? "true" : "false"); break;
            case Type::Int: oss << std::get<int64_t>(data_); break;
            case Type::Double: {
                double d = std::get<double>(data_);
                if (!std::isfinite(d)) {
                    oss << "0";
                } else {
                    oss << std::setprecision(10) << d;
                }
                break;
            }
            case Type::String: EscapeString(oss, std::get<std::string>(data_)); break;
            case Type::Array: {
                const auto& arr = std::get<Array>(data_);
                oss << '[';
                if (!arr.empty()) {
                    if (pretty) oss << '\n';
                    for (size_t i = 0; i < arr.size(); ++i) {
                        if (pretty) pad(indent + 2);
                        arr[i].DumpImpl(oss, pretty, indent + 2);
                        if (i + 1 < arr.size()) oss << ',';
                        if (pretty) oss << '\n';
                    }
                    if (pretty) pad(indent);
                }
                oss << ']';
                break;
            }
            case Type::Object: {
                const auto& obj = std::get<Object>(data_);
                oss << '{';
                if (!obj.empty()) {
                    if (pretty) oss << '\n';
                    size_t i = 0;
                    for (const auto& [k, v] : obj) {
                        if (pretty) pad(indent + 2);
                        EscapeString(oss, k);
                        oss << (pretty ? ": " : ":");
                        v.DumpImpl(oss, pretty, indent + 2);
                        if (++i < obj.size()) oss << ',';
                        if (pretty) oss << '\n';
                    }
                    if (pretty) pad(indent);
                }
                oss << '}';
                break;
            }
        }
    }

    static void SkipWs(const std::string& s, size_t& pos) {
        while (pos < s.size() && (s[pos] == ' ' || s[pos] == '\t' || s[pos] == '\r' || s[pos] == '\n')) {
            ++pos;
        }
    }

    static bool ParseString(const std::string& s, size_t& pos, std::string& out, std::string* err) {
        if (pos >= s.size() || s[pos] != '"') {
            if (err) *err = "Expected '\"'";
            return false;
        }
        ++pos;
        out.clear();
        while (pos < s.size()) {
            char c = s[pos++];
            if (c == '"') return true;
            if (c == '\\') {
                if (pos >= s.size()) {
                    if (err) *err = "Unterminated escape";
                    return false;
                }
                char esc = s[pos++];
                switch (esc) {
                    case '"': out.push_back('"'); break;
                    case '\\': out.push_back('\\'); break;
                    case '/': out.push_back('/'); break;
                    case 'b': out.push_back('\b'); break;
                    case 'f': out.push_back('\f'); break;
                    case 'n': out.push_back('\n'); break;
                    case 'r': out.push_back('\r'); break;
                    case 't': out.push_back('\t'); break;
                    case 'u': {
                        if (pos + 4 > s.size()) return false;
                        unsigned code = 0;
                        for (int i = 0; i < 4; ++i) {
                            char h = s[pos++];
                            code <<= 4;
                            if (h >= '0' && h <= '9') code |= (h - '0');
                            else if (h >= 'a' && h <= 'f') code |= (h - 'a' + 10);
                            else if (h >= 'A' && h <= 'F') code |= (h - 'A' + 10);
                            else return false;
                        }
                        if (code < 0x80) out.push_back(static_cast<char>(code));
                        else if (code < 0x800) {
                            out.push_back(static_cast<char>(0xC0 | (code >> 6)));
                            out.push_back(static_cast<char>(0x80 | (code & 0x3F)));
                        } else {
                            out.push_back(static_cast<char>(0xE0 | (code >> 12)));
                            out.push_back(static_cast<char>(0x80 | ((code >> 6) & 0x3F)));
                            out.push_back(static_cast<char>(0x80 | (code & 0x3F)));
                        }
                        break;
                    }
                    default:
                        if (err) *err = "Invalid escape sequence";
                        return false;
                }
            } else {
                out.push_back(c);
            }
        }
        if (err) *err = "Unterminated string";
        return false;
    }

    static bool ParseNumber(const std::string& s, size_t& pos, JsonValue& out, std::string* err) {
        size_t start = pos;
        if (pos < s.size() && s[pos] == '-') ++pos;
        if (pos >= s.size() || !std::isdigit(static_cast<unsigned char>(s[pos]))) {
            if (err) *err = "Invalid number";
            return false;
        }
        while (pos < s.size() && std::isdigit(static_cast<unsigned char>(s[pos]))) ++pos;
        bool is_float = false;
        if (pos < s.size() && s[pos] == '.') {
            is_float = true;
            ++pos;
            while (pos < s.size() && std::isdigit(static_cast<unsigned char>(s[pos]))) ++pos;
        }
        if (pos < s.size() && (s[pos] == 'e' || s[pos] == 'E')) {
            is_float = true;
            ++pos;
            if (pos < s.size() && (s[pos] == '+' || s[pos] == '-')) ++pos;
            while (pos < s.size() && std::isdigit(static_cast<unsigned char>(s[pos]))) ++pos;
        }
        std::string sub = s.substr(start, pos - start);
        try {
            if (is_float) out = JsonValue(std::stod(sub));
            else out = JsonValue(static_cast<int64_t>(std::stoll(sub)));
        } catch (...) {
            if (err) *err = "Number out of range";
            return false;
        }
        return true;
    }

    static bool ParseValue(const std::string& s, size_t& pos, JsonValue& out, std::string* err) {
        SkipWs(s, pos);
        if (pos >= s.size()) {
            if (err) *err = "Unexpected end of JSON";
            return false;
        }
        char c = s[pos];
        if (c == '"') {
            std::string str;
            if (!ParseString(s, pos, str, err)) return false;
            out = JsonValue(std::move(str));
            return true;
        }
        if (c == '{') {
            ++pos;
            Object obj;
            SkipWs(s, pos);
            if (pos < s.size() && s[pos] == '}') {
                ++pos;
                out = JsonValue(std::move(obj));
                return true;
            }
            while (pos < s.size()) {
                SkipWs(s, pos);
                std::string key;
                if (!ParseString(s, pos, key, err)) return false;
                SkipWs(s, pos);
                if (pos >= s.size() || s[pos] != ':') {
                    if (err) *err = "Expected ':'";
                    return false;
                }
                ++pos;
                JsonValue val;
                if (!ParseValue(s, pos, val, err)) return false;
                obj[std::move(key)] = std::move(val);
                SkipWs(s, pos);
                if (pos < s.size() && s[pos] == ',') {
                    ++pos;
                    continue;
                }
                if (pos < s.size() && s[pos] == '}') {
                    ++pos;
                    out = JsonValue(std::move(obj));
                    return true;
                }
                if (err) *err = "Expected ',' or '}'";
                return false;
            }
            return false;
        }
        if (c == '[') {
            ++pos;
            Array arr;
            SkipWs(s, pos);
            if (pos < s.size() && s[pos] == ']') {
                ++pos;
                out = JsonValue(std::move(arr));
                return true;
            }
            while (pos < s.size()) {
                JsonValue val;
                if (!ParseValue(s, pos, val, err)) return false;
                arr.push_back(std::move(val));
                SkipWs(s, pos);
                if (pos < s.size() && s[pos] == ',') {
                    ++pos;
                    continue;
                }
                if (pos < s.size() && s[pos] == ']') {
                    ++pos;
                    out = JsonValue(std::move(arr));
                    return true;
                }
                if (err) *err = "Expected ',' or ']'";
                return false;
            }
            return false;
        }
        if (s.compare(pos, 4, "true") == 0) {
            pos += 4;
            out = JsonValue(true);
            return true;
        }
        if (s.compare(pos, 5, "false") == 0) {
            pos += 5;
            out = JsonValue(false);
            return true;
        }
        if (s.compare(pos, 4, "null") == 0) {
            pos += 4;
            out = JsonValue(nullptr);
            return true;
        }
        return ParseNumber(s, pos, out, err);
    }
};

} // namespace broadcast
