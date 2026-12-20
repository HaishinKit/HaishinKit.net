cmake_minimum_required(VERSION 3.22)
project(hkrnnoise LANGUAGES C)

set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
set(src "${RNNOISE_SOURCE}/src")
add_library(hkrnnoise SHARED
  "${src}/denoise.c"
  "${src}/rnn.c"
  "${src}/pitch.c"
  "${src}/kiss_fft.c"
  "${src}/celt_lpc.c"
  "${src}/nnet.c"
  "${src}/nnet_default.c"
  "${src}/parse_lpcnet_weights.c"
  "${src}/rnnoise_tables.c"
  "${RNNOISE_MODEL}/src/rnnoise_data.c")
if(WIN32)
  target_sources(hkrnnoise PRIVATE rnnoise.def)
else()
  target_link_libraries(hkrnnoise PRIVATE m)
endif()
target_include_directories(hkrnnoise PRIVATE
  "${CMAKE_CURRENT_SOURCE_DIR}" "${src}" "${RNNOISE_SOURCE}/include" "${RNNOISE_MODEL}/src")
target_compile_features(hkrnnoise PRIVATE c_std_99)
