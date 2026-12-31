#define WIN32_LEAN_AND_MEAN
#ifndef WAR_NATIVE_EXPORTS
#define WAR_NATIVE_EXPORTS
#endif

#include "AppRegistryDb.h"

#include <windows.h>

#include <algorithm>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <string>

namespace {

struct sqlite3;
struct sqlite3_stmt;

constexpr int kSqliteOk = 0;
constexpr int kSqliteRow = 100;
constexpr int kSqliteDone = 101;
constexpr int kSqliteTransient = -1;

using FnOpenV2   = int (*)(const char*, sqlite3**, int, const char*);
using FnCloseV2  = int (*)(sqlite3*);
using FnExec     = int (*)(sqlite3*, const char*, int (*)(void*, int, char**, char**), void*, char**);
using FnFree     = void (*)(void*);
using FnPrepare  = int (*)(sqlite3*, const char*, int, sqlite3_stmt**, const char**);
using FnBindText = int (*)(sqlite3_stmt*, int, const char*, int, void(*)(void*));
using FnStep     = int (*)(sqlite3_stmt*);
using FnFinalize = int (*)(sqlite3_stmt*);
using FnColText  = const unsigned char* (*)(sqlite3_stmt*, int);
using FnBusyTime = int (*)(sqlite3*, int);

struct WinSqlite {
    HMODULE mod = nullptr;
    FnOpenV2 open_v2 = nullptr;
    FnCloseV2 close_v2 = nullptr;
    FnExec exec = nullptr;
    FnFree free_mem = nullptr;
    FnPrepare prepare_v2 = nullptr;
    FnBindText bind_text = nullptr;
    FnStep step = nullptr;
    FnFinalize finalize = nullptr;
    FnColText column_text = nullptr;
    FnBusyTime busy_timeout = nullptr;

    bool load() {
        if (mod) return true;
        mod = LoadLibraryW(L"winsqlite3.dll");
        if (!mod) return false;
        auto load_sym = [&](auto& dst, const char* name) {
            FARPROC p = GetProcAddress(mod, name);
            if (p) std::memcpy(&dst, &p, sizeof(dst));
            return dst != nullptr;
        };
        bool ok =
            load_sym(open_v2, "sqlite3_open_v2") &&
            load_sym(close_v2, "sqlite3_close_v2") &&
            load_sym(exec, "sqlite3_exec") &&
            load_sym(free_mem, "sqlite3_free") &&
            load_sym(prepare_v2, "sqlite3_prepare_v2") &&
            load_sym(bind_text, "sqlite3_bind_text") &&
            load_sym(step, "sqlite3_step") &&
            load_sym(finalize, "sqlite3_finalize") &&
            load_sym(column_text, "sqlite3_column_text") &&
            load_sym(busy_timeout, "sqlite3_busy_timeout");
        if (!ok) {
            FreeLibrary(mod);
            mod = nullptr;
        }
        return ok;
    }
};

std::mutex g_db_mu;
WinSqlite g_sql;

std::string wide_to_utf8(const wchar_t* s) {
    if (!s || !s[0]) return {};
    int needed = WideCharToMultiByte(CP_UTF8, 0, s, -1, nullptr, 0, nullptr, nullptr);
    if (needed <= 1) return {};
    std::string out(static_cast<size_t>(needed - 1), '\0');
    WideCharToMultiByte(CP_UTF8, 0, s, -1, out.data(), needed, nullptr, nullptr);
    return out;
}

void ensure_parent_dir(const wchar_t* file_path) {
    if (!file_path) return;
    std::wstring path(file_path);
    auto slash = path.find_last_of(L"\\/");
    if (slash == std::wstring::npos || slash <= 2) return;
    std::wstring dir = path.substr(0, slash);
    for (size_t i = 3; i < dir.size(); ++i) {
        if (dir[i] == L'\\' || dir[i] == L'/') {
            CreateDirectoryW(dir.substr(0, i).c_str(), nullptr);
        }
    }
    CreateDirectoryW(dir.c_str(), nullptr);
}

sqlite3* open_and_ensure_schema(const wchar_t* db_path) {
    if (!db_path || !db_path[0]) return nullptr;
    if (!g_sql.load()) return nullptr;
    ensure_parent_dir(db_path);

    std::string utf8 = wide_to_utf8(db_path);
    sqlite3* db = nullptr;
    // SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE = 0x06
    if (g_sql.open_v2(utf8.c_str(), &db, 0x06, nullptr) != kSqliteOk || !db) {
        if (db) g_sql.close_v2(db);
        return nullptr;
    }
    g_sql.busy_timeout(db, 3000);

    static const char* kSchemaSql =
        "CREATE TABLE IF NOT EXISTS apps ("
        "  package_id TEXT PRIMARY KEY,"
        "  application_name TEXT NOT NULL,"
        "  application_version TEXT,"
        "  icon_path TEXT,"
        "  install_date TEXT NOT NULL,"
        "  last_updated TEXT NOT NULL,"
        "  launch_activity TEXT,"
        "  installation_source TEXT NOT NULL"
        ");";
    char* errmsg = nullptr;
    int rc = g_sql.exec(db, kSchemaSql, nullptr, nullptr, &errmsg);
    if (errmsg) g_sql.free_mem(errmsg);
    if (rc != kSqliteOk) {
        g_sql.close_v2(db);
        return nullptr;
    }
    return db;
}

void bind_opt_text(sqlite3_stmt* stmt, int idx, const char* val) {
    const char* safe = val ? val : "";
    auto transient = reinterpret_cast<void(*)(void*)>(static_cast<intptr_t>(kSqliteTransient));
    g_sql.bind_text(stmt, idx, safe, -1, transient);
}

void append_json_escaped(std::string& dst, const char* raw) {
    dst.push_back('"');
    if (raw) {
        for (const unsigned char* p = reinterpret_cast<const unsigned char*>(raw); *p; ++p) {
            switch (*p) {
                case '"':  dst.append("\\\""); break;
                case '\\': dst.append("\\\\"); break;
                case '\b': dst.append("\\b"); break;
                case '\f': dst.append("\\f"); break;
                case '\n': dst.append("\\n"); break;
                case '\r': dst.append("\\r"); break;
                case '\t': dst.append("\\t"); break;
                default:
                    if (*p < 0x20) {
                        char hex[8];
                        std::snprintf(hex, sizeof(hex), "\\u%04x", *p);
                        dst.append(hex);
                    } else {
                        dst.push_back(static_cast<char>(*p));
                    }
            }
        }
    }
    dst.push_back('"');
}

void copy_utf8(char* dst, uint32_t cap, const std::string& src) {
    if (!dst || cap == 0) return;
    size_t n = std::min<size_t>(src.size(), cap - 1);
    if (n > 0) std::memcpy(dst, src.data(), n);
    dst[n] = '\0';
}

} // namespace

extern "C" WAR_CPP_API int32_t war_registry_init(const wchar_t* db_path) {
    std::lock_guard<std::mutex> lock(g_db_mu);
    sqlite3* db = open_and_ensure_schema(db_path);
    if (!db) return ERROR_GEN_FAILURE;
    g_sql.close_v2(db);
    return 0;
}

extern "C" WAR_CPP_API int32_t war_registry_upsert(
    const wchar_t* db_path,
    const char* package_id_utf8,
    const char* app_name_utf8,
    const char* version_utf8,
    const char* icon_path_utf8,
    const char* install_date_utf8,
    const char* last_updated_utf8,
    const char* launch_activity_utf8,
    const char* install_source_utf8) {
    if (!package_id_utf8 || !package_id_utf8[0] || !app_name_utf8 || !app_name_utf8[0]) {
        return ERROR_INVALID_PARAMETER;
    }

    std::lock_guard<std::mutex> lock(g_db_mu);
    sqlite3* db = open_and_ensure_schema(db_path);
    if (!db) return ERROR_GEN_FAILURE;

    static const char* kUpsertSql =
        "INSERT INTO apps (package_id, application_name, application_version, icon_path, "
        "                  install_date, last_updated, launch_activity, installation_source) "
        "VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8) "
        "ON CONFLICT(package_id) DO UPDATE SET "
        "  application_name = excluded.application_name,"
        "  application_version = CASE WHEN excluded.application_version != '' THEN excluded.application_version ELSE apps.application_version END,"
        "  icon_path = CASE WHEN excluded.icon_path != '' THEN excluded.icon_path ELSE apps.icon_path END,"
        "  last_updated = excluded.last_updated,"
        "  launch_activity = CASE WHEN excluded.launch_activity != '' THEN excluded.launch_activity ELSE apps.launch_activity END,"
        "  installation_source = CASE WHEN apps.installation_source != '' THEN apps.installation_source ELSE excluded.installation_source END;";

    sqlite3_stmt* stmt = nullptr;
    int rc = g_sql.prepare_v2(db, kUpsertSql, -1, &stmt, nullptr);
    if (rc != kSqliteOk || !stmt) {
        g_sql.close_v2(db);
        return ERROR_GEN_FAILURE;
    }

    bind_opt_text(stmt, 1, package_id_utf8);
    bind_opt_text(stmt, 2, app_name_utf8);
    bind_opt_text(stmt, 3, version_utf8);
    bind_opt_text(stmt, 4, icon_path_utf8);
    bind_opt_text(stmt, 5, install_date_utf8);
    bind_opt_text(stmt, 6, last_updated_utf8);
    bind_opt_text(stmt, 7, launch_activity_utf8);
    bind_opt_text(stmt, 8, install_source_utf8);

    rc = g_sql.step(stmt);
    g_sql.finalize(stmt);
    g_sql.close_v2(db);
    return (rc == kSqliteDone) ? 0 : ERROR_GEN_FAILURE;
}

extern "C" WAR_CPP_API int32_t war_registry_remove(
    const wchar_t* db_path,
    const char* package_id_utf8) {
    if (!package_id_utf8 || !package_id_utf8[0]) return ERROR_INVALID_PARAMETER;
    std::lock_guard<std::mutex> lock(g_db_mu);
    sqlite3* db = open_and_ensure_schema(db_path);
    if (!db) return ERROR_GEN_FAILURE;

    sqlite3_stmt* stmt = nullptr;
    if (g_sql.prepare_v2(db, "DELETE FROM apps WHERE package_id = ?1;", -1, &stmt, nullptr) != kSqliteOk || !stmt) {
        g_sql.close_v2(db);
        return ERROR_GEN_FAILURE;
    }
    bind_opt_text(stmt, 1, package_id_utf8);
    int rc = g_sql.step(stmt);
    g_sql.finalize(stmt);
    g_sql.close_v2(db);
    return (rc == kSqliteDone) ? 0 : ERROR_GEN_FAILURE;
}

extern "C" WAR_CPP_API int32_t war_registry_list_json(
    const wchar_t* db_path,
    char* out_json_utf8,
    uint32_t out_capacity) {
    if (!out_json_utf8 || out_capacity < 4) return ERROR_INVALID_PARAMETER;
    std::lock_guard<std::mutex> lock(g_db_mu);
    sqlite3* db = open_and_ensure_schema(db_path);
    if (!db) return ERROR_GEN_FAILURE;

    static const char* kSelectSql =
        "SELECT package_id, application_name, COALESCE(application_version,''), "
        "       COALESCE(icon_path,''), install_date, last_updated, "
        "       COALESCE(launch_activity,''), installation_source "
        "FROM apps ORDER BY LOWER(application_name), LOWER(package_id);";

    sqlite3_stmt* stmt = nullptr;
    if (g_sql.prepare_v2(db, kSelectSql, -1, &stmt, nullptr) != kSqliteOk || !stmt) {
        g_sql.close_v2(db);
        return ERROR_GEN_FAILURE;
    }

    std::string json = "[";
    bool first = true;
    while (g_sql.step(stmt) == kSqliteRow) {
        if (!first) json.push_back(',');
        first = false;
        auto col = [&](int idx) {
            return reinterpret_cast<const char*>(g_sql.column_text(stmt, idx));
        };
        json.append("{\"package_id\":"); append_json_escaped(json, col(0));
        json.append(",\"application_name\":"); append_json_escaped(json, col(1));
        json.append(",\"application_version\":"); append_json_escaped(json, col(2));
        json.append(",\"icon_path\":"); append_json_escaped(json, col(3));
        json.append(",\"install_date\":"); append_json_escaped(json, col(4));
        json.append(",\"last_updated\":"); append_json_escaped(json, col(5));
        json.append(",\"launch_activity\":"); append_json_escaped(json, col(6));
        json.append(",\"installation_source\":"); append_json_escaped(json, col(7));
        json.push_back('}');
    }
    json.push_back(']');

    g_sql.finalize(stmt);
    g_sql.close_v2(db);
    copy_utf8(out_json_utf8, out_capacity, json);
    return 0;
}
