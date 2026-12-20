cmake_minimum_required(VERSION 3.21)
project(hkvpx LANGUAGES C)

if(NOT WIN32)
    find_package(PkgConfig REQUIRED)
    pkg_check_modules(VPX REQUIRED IMPORTED_TARGET vpx)
    add_library(hkvpx SHARED "${CMAKE_CURRENT_LIST_DIR}/vpx_encoder.c")
    target_link_libraries(hkvpx PRIVATE PkgConfig::VPX)
    return()
endif()

find_path(VPX_SOURCE_DIR vpx/vp8cx.h REQUIRED)
find_library(VPX_STATIC_LIBRARY NAMES vpx_static REQUIRED)

# Use the exports emitted by the upstream build when linking its static objects into a DLL.
file(STRINGS "${VPX_EXPORTS}" vpx_exports)
list(REMOVE_AT vpx_exports 0)
string(JOIN "\n" vpx_exports ${vpx_exports})
file(WRITE "${CMAKE_CURRENT_BINARY_DIR}/libvpx.def" "LIBRARY libvpx\n${vpx_exports}\n")
file(WRITE "${CMAKE_CURRENT_BINARY_DIR}/libvpx_dll.c" "/* The exports come from the upstream static library. */\n")
add_library(libvpx SHARED "${CMAKE_CURRENT_BINARY_DIR}/libvpx_dll.c" "${CMAKE_CURRENT_BINARY_DIR}/libvpx.def")
set_property(TARGET libvpx PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
target_link_libraries(libvpx PRIVATE "${VPX_STATIC_LIBRARY}")

add_library(hkvpx SHARED "${CMAKE_CURRENT_LIST_DIR}/vpx_encoder.c")
set_property(TARGET hkvpx PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
target_include_directories(hkvpx PRIVATE "${VPX_SOURCE_DIR}")
target_link_libraries(hkvpx PRIVATE libvpx)
