cmake_minimum_required(VERSION 3.21)
project(hkvaapi LANGUAGES CXX)

# Separate from hkvideo_hw so existing H.264 and NVIDIA installations
# do not acquire a dependency on libavcodec.
find_package(PkgConfig REQUIRED)
pkg_check_modules(HK_VAAPI REQUIRED IMPORTED_TARGET libavcodec>=59 libavutil>=57 libva>=1.0)
add_library(hkvaapi SHARED encoder.cpp decoder.cpp surface.cpp compositor.cpp)
target_compile_features(hkvaapi PRIVATE cxx_std_17)
target_link_libraries(hkvaapi PRIVATE PkgConfig::HK_VAAPI)

# Optional VA-API plane sharing. Load the ICD at runtime so distributing
# this bridge does not make OpenCL a prerequisite for VA-API codecs.
include(CheckIncludeFileCXX)
# Reconfigure existing build trees when optional development headers change.
unset(HK_VA_SHARING CACHE)
check_include_file_cxx(CL/cl_va_api_media_sharing_intel.h HK_VA_SHARING)
if(HK_VA_SHARING)
    set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS compose.cl)
    file(READ "${CMAKE_CURRENT_SOURCE_DIR}/compose.cl" HK_COMPOSE_SOURCE)
    configure_file(compose.h.in compose.h @ONLY)
    target_sources(hkvaapi PRIVATE compute.cpp)
    target_include_directories(hkvaapi PRIVATE "${CMAKE_CURRENT_BINARY_DIR}")
    target_link_libraries(hkvaapi PRIVATE ${CMAKE_DL_LIBS})
endif()
