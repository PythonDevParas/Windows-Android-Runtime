#ifndef WAR_APP_REGISTRY_DB_H
#define WAR_APP_REGISTRY_DB_H

#include <stdint.h>

#ifdef _WIN32
#  ifdef WAR_NATIVE_EXPORTS
#    define WAR_CPP_API __declspec(dllexport)
#  else
#    define WAR_CPP_API __declspec(dllimport)
#  endif
#else
#  define WAR_CPP_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

/*
 * Lightweight SQLite 3 app registry backed by Windows built-in winsqlite3.dll
 * (zero external runtime bloat). Stores package_id, application_name,
 * application_version, icon_path, install_date, last_updated, launch_activity,
 * and installation_source using parameterized prepared statements.
 */
WAR_CPP_API int32_t war_registry_init(const wchar_t* db_path);

WAR_CPP_API int32_t war_registry_upsert(
    const wchar_t* db_path,
    const char* package_id_utf8,
    const char* app_name_utf8,
    const char* version_utf8,
    const char* icon_path_utf8,
    const char* install_date_utf8,
    const char* last_updated_utf8,
    const char* launch_activity_utf8,
    const char* install_source_utf8);

WAR_CPP_API int32_t war_registry_remove(
    const wchar_t* db_path,
    const char* package_id_utf8);

WAR_CPP_API int32_t war_registry_list_json(
    const wchar_t* db_path,
    char* out_json_utf8,
    uint32_t out_capacity);

#ifdef __cplusplus
}
#endif

#endif /* WAR_APP_REGISTRY_DB_H */
