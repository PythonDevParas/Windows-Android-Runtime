cmake_minimum_required(VERSION 3.20)
project(WARNativeC LANGUAGES C)

set(CMAKE_C_STANDARD 11)
set(CMAKE_C_STANDARD_REQUIRED ON)

add_library(WAR.Native.C SHARED system_helpers.c system_helpers.h)
target_compile_definitions(WAR.Native.C PRIVATE WAR_HELPERS_EXPORTS UNICODE _UNICODE)
target_link_libraries(WAR.Native.C PRIVATE kernel32 advapi32 shell32 psapi)

add_executable(war-window WIN32 war_window.c)
target_compile_definitions(war-window PRIVATE UNICODE _UNICODE)
target_link_libraries(war-window PRIVATE user32 gdi32 kernel32 shell32)

add_executable(store WIN32 store_launcher.c)
target_compile_definitions(store PRIVATE UNICODE _UNICODE)
target_link_libraries(store PRIVATE user32 kernel32 shell32)

if(MSVC)
    target_compile_options(WAR.Native.C PRIVATE /W4 /O2)
else()
    target_compile_options(WAR.Native.C PRIVATE -Wall -Wextra -O2)
endif()
