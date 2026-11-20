cmake_minimum_required(VERSION 3.21)
project(pix_cli_directstorage_fixture CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

# Extracted NuGet packages (not committed): WinPixEventRuntime for the CPU "Round" events and
# Microsoft.Direct3D.DirectStorage (DSTORAGE_DIR = the package root that holds native/).
set(WINPIXEVENTRUNTIME_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../../.local/deps/winpixeventruntime"
    CACHE PATH "Extracted WinPixEventRuntime NuGet package")
set(DSTORAGE_DIR "" CACHE PATH "Extracted Microsoft.Direct3D.DirectStorage NuGet package")
set(DSTORAGE_VERSION "" CACHE STRING "DirectStorage package version, recorded in the log")
if(NOT EXISTS "${WINPIXEVENTRUNTIME_DIR}/Include/WinPixEventRuntime/pix3.h")
  message(FATAL_ERROR "WinPixEventRuntime not found; pass -DWINPIXEVENTRUNTIME_DIR=<extracted NuGet package>")
endif()
if(NOT EXISTS "${DSTORAGE_DIR}/native/include/dstorage.h")
  message(FATAL_ERROR "DirectStorage not found; pass -DDSTORAGE_DIR=<extracted Microsoft.Direct3D.DirectStorage package>")
endif()

add_executable(directstorage-fixture main.cpp)
target_compile_options(directstorage-fixture PRIVATE /W4 /WX /permissive-)
target_compile_definitions(directstorage-fixture PRIVATE FIXTURE_DSTORAGE_VERSION="${DSTORAGE_VERSION}")
target_include_directories(directstorage-fixture PRIVATE "${WINPIXEVENTRUNTIME_DIR}/Include/WinPixEventRuntime" "${DSTORAGE_DIR}/native/include")
target_link_libraries(directstorage-fixture PRIVATE d3d12 dxgi
  "${WINPIXEVENTRUNTIME_DIR}/bin/x64/WinPixEventRuntime.lib" "${DSTORAGE_DIR}/native/lib/x64/dstorage.lib")
add_custom_command(TARGET directstorage-fixture POST_BUILD
  COMMAND ${CMAKE_COMMAND} -E copy_if_different
    "${WINPIXEVENTRUNTIME_DIR}/bin/x64/WinPixEventRuntime.dll"
    "${DSTORAGE_DIR}/native/bin/x64/dstorage.dll"
    "${DSTORAGE_DIR}/native/bin/x64/dstoragecore.dll"
    "$<TARGET_FILE_DIR:directstorage-fixture>")
