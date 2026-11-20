cmake_minimum_required(VERSION 3.21)
project(pix_cli_timing_memory_fixture CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

# WinPixEventRuntime is required: the fixture calls PIXRecordMemoryAllocationEvent / PIXRecordMemoryFreeEvent.
set(WINPIXEVENTRUNTIME_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../../.local/deps/winpixeventruntime"
    CACHE PATH "Extracted WinPixEventRuntime NuGet package")
if(NOT EXISTS "${WINPIXEVENTRUNTIME_DIR}/Include/WinPixEventRuntime/pix3.h")
  message(FATAL_ERROR "WinPixEventRuntime not found; pass -DWINPIXEVENTRUNTIME_DIR=<extracted NuGet package>")
endif()

add_executable(timing-memory-fixture main.cpp)
target_compile_options(timing-memory-fixture PRIVATE /W4 /WX /permissive- /EHa)
target_include_directories(timing-memory-fixture PRIVATE "${WINPIXEVENTRUNTIME_DIR}/Include/WinPixEventRuntime")
target_link_libraries(timing-memory-fixture PRIVATE d3d12 dxgi "${WINPIXEVENTRUNTIME_DIR}/bin/x64/WinPixEventRuntime.lib")
add_custom_command(TARGET timing-memory-fixture POST_BUILD
  COMMAND ${CMAKE_COMMAND} -E copy_if_different
    "${WINPIXEVENTRUNTIME_DIR}/bin/x64/WinPixEventRuntime.dll" "$<TARGET_FILE_DIR:timing-memory-fixture>")
