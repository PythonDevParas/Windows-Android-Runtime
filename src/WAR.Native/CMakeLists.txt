cmake_minimum_required(VERSION 3.20)
project(WARNative LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

add_library(WAR.Native SHARED
    APKBridge.cpp
    APKBridge.h
    ApkSignatureVerifier.cpp
    ApkSignatureVerifier.h
    AppRegistryDb.cpp
    AppRegistryDb.h
    AuroraBackend.cpp
    AuroraBackend.h
    AclLayer.cpp
    AclLayer.h
    AdbClient.cpp
    AdbClient.h
    GraphicsProbe.cpp
    GraphicsProbe.h
    ProcessBridge.cpp
    ProcessBridge.h
    RuntimeBridge.cpp
    RuntimeBridge.h
    WnrProbe.cpp
    WnrProbe.h
)

target_compile_definitions(WAR.Native PRIVATE WAR_NATIVE_EXPORTS UNICODE _UNICODE)
target_link_libraries(WAR.Native PRIVATE ws2_32 bcrypt crypt32 winhttp opengl32 gdi32 iphlpapi winmm kernel32 user32)

if(MSVC)
    target_compile_options(WAR.Native PRIVATE /W4 /O2 /EHsc)
else()
    target_compile_options(WAR.Native PRIVATE -Wall -Wextra -O2)
    target_link_options(WAR.Native PRIVATE -static)
endif()
