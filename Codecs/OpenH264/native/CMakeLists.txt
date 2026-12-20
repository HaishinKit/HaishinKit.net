cmake_minimum_required(VERSION 3.21)
project(hkopenh264 LANGUAGES CXX)

find_package(PkgConfig REQUIRED)
pkg_check_modules(OPENH264 REQUIRED IMPORTED_TARGET openh264)
add_library(hkopenh264 SHARED openh264_decoder.cpp openh264_encoder.cpp)
target_compile_features(hkopenh264 PRIVATE cxx_std_11)
target_link_libraries(hkopenh264 PRIVATE PkgConfig::OPENH264)
