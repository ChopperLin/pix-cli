cmake_minimum_required(VERSION 3.21)
project(pix_cli_d3d12_fixture CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

# Optional WinPixEventRuntime (CPU + GPU PIX markers). Not committed; fetch with
# scripts/get-winpixeventruntime.ps1, which extracts it to .local/deps/winpixeventruntime.
set(WINPIXEVENTRUNTIME_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../../.local/deps/winpixeventruntime"
    CACHE PATH "Extracted WinPixEventRuntime NuGet package")

add_executable(d3d12-fixture main.cpp)
target_compile_options(d3d12-fixture PRIVATE /W4 /WX /permissive-)
target_link_libraries(d3d12-fixture PRIVATE d3d12 dxgi d3dcompiler)

if(EXISTS "${WINPIXEVENTRUNTIME_DIR}/Include/WinPixEventRuntime/pix3.h")
  target_compile_definitions(d3d12-fixture PRIVATE FIXTURE_USE_PIX=1)
  target_include_directories(d3d12-fixture PRIVATE "${WINPIXEVENTRUNTIME_DIR}/Include/WinPixEventRuntime")
  target_link_libraries(d3d12-fixture PRIVATE "${WINPIXEVENTRUNTIME_DIR}/bin/x64/WinPixEventRuntime.lib")
  add_custom_command(TARGET d3d12-fixture POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E copy_if_different
      "${WINPIXEVENTRUNTIME_DIR}/bin/x64/WinPixEventRuntime.dll" "$<TARGET_FILE_DIR:d3d12-fixture>")
  message(STATUS "d3d12-fixture: WinPixEventRuntime markers enabled")
else()
  target_compile_definitions(d3d12-fixture PRIVATE FIXTURE_USE_PIX=0)
  message(STATUS "d3d12-fixture: WinPixEventRuntime not found; GPU markers via BeginEvent only")
endif()

add_custom_command(TARGET d3d12-fixture POST_BUILD
  COMMAND ${CMAKE_COMMAND} -E copy_if_different
    "${CMAKE_CURRENT_SOURCE_DIR}/fixture.hlsl" "$<TARGET_FILE_DIR:d3d12-fixture>")
