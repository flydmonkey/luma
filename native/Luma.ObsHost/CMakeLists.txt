cmake_minimum_required(VERSION 3.20)
project(LumaObsHost LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

set(OBS_RUNTIME_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../../third_party/obs/bin/64bit")
set(OBS_SRC_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../../third_party/obs-src/libobs")
set(OBS_IMPLIB "${CMAKE_CURRENT_SOURCE_DIR}/lib/obs.lib")

if(NOT EXISTS "${OBS_IMPLIB}")
  message(FATAL_ERROR "obs.lib is missing. Run tools/build-obs-host.ps1 to generate the import library.")
endif()

add_executable(Luma.ObsHost
  main.cpp
  obs_session.cpp
  obs_protocol.cpp
  obs_encoders.cpp
  obs_inputs.cpp
  m4a_output.cpp
  recording_health.cpp
  gdi_capture.cpp
)

target_include_directories(Luma.ObsHost PRIVATE
  "${CMAKE_CURRENT_SOURCE_DIR}/include"
  "${OBS_SRC_DIR}"
)

target_compile_definitions(Luma.ObsHost PRIVATE
  UNICODE
  _UNICODE
  NOMINMAX
  WIN32_LEAN_AND_MEAN
)

target_compile_options(Luma.ObsHost PRIVATE /utf-8)

target_link_libraries(Luma.ObsHost PRIVATE
  "${OBS_IMPLIB}"
  d3d11
  dxgi
  windowscodecs
  ole32
  user32
  gdi32
)

set_target_properties(Luma.ObsHost PROPERTIES
  RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin"
)

# Stage the redistributable from the same vcvars64 environment as the host.
file(TO_CMAKE_PATH "$ENV{VCToolsRedistDir}" vc_redist_dir)
file(GLOB crt_dirs LIST_DIRECTORIES true "${vc_redist_dir}/x64/Microsoft.VC*.CRT")
list(LENGTH crt_dirs crt_count)
if(NOT crt_count EQUAL 1 OR NOT EXISTS "${crt_dirs}/msvcp140.dll")
  message(FATAL_ERROR "Expected the x64 VC++ CRT in VCToolsRedistDir (${vc_redist_dir}).")
endif()
file(WRITE "${CMAKE_BINARY_DIR}/vc-crt-dir.txt" "${crt_dirs}\n")

option(LUMA_BUILD_TESTS "Build deterministic recording health tests" OFF)
if(LUMA_BUILD_TESTS)
  enable_testing()
  add_executable(Luma.HealthTests tests/health_rules_test.cpp)
  add_test(NAME RecordingHealth COMMAND Luma.HealthTests)
  add_executable(Luma.RecordingTests tests/recording_test.cpp obs_protocol.cpp)
  target_compile_options(Luma.RecordingTests PRIVATE /utf-8)
  add_test(NAME RecordingProtocol COMMAND Luma.RecordingTests)
endif()
