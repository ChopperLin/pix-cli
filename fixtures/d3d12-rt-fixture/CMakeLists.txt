cmake_minimum_required(VERSION 3.21)
project(pix_cli_d3d12_rt_fixture CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

# Optional WinPixEventRuntime (GPU PIX markers), as in d3d12-fixture.
set(WINPIXEVENTRUNTIME_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../../.local/deps/winpixeventruntime"
    CACHE PATH "Extracted WinPixEventRuntime NuGet package")

# DXIL libraries are compiled at build time with the Windows SDK's dxc (lib_6_3 for DXR,
# lib_6_8 for the optional work graph). No toolchain is downloaded.
if(NOT DXC_EXECUTABLE)
  set(_sdk "${CMAKE_VS_WINDOWS_TARGET_PLATFORM_VERSION}")
  find_program(DXC_EXECUTABLE dxc
    PATHS "C:/Program Files (x86)/Windows Kits/10/bin/${_sdk}/x64"
          "C:/Program Files (x86)/Windows Kits/10/bin/10.0.26100.0/x64"
    NO_DEFAULT_PATH)
endif()
if(NOT DXC_EXECUTABLE)
  message(FATAL_ERROR "dxc.exe not found; pass -DDXC_EXECUTABLE=<path to dxc.exe>")
endif()
message(STATUS "d3d12-rt-fixture: dxc ${DXC_EXECUTABLE}")

set(_out "${CMAKE_CURRENT_BINARY_DIR}/shaders")
add_custom_command(OUTPUT "${_out}/rt.cso"
  COMMAND ${CMAKE_COMMAND} -E make_directory "${_out}"
  COMMAND "${DXC_EXECUTABLE}" -nologo -T lib_6_3 -Zi -Qembed_debug -Od -Fo "${_out}/rt.cso" "${CMAKE_CURRENT_SOURCE_DIR}/rt.hlsl"
  DEPENDS "${CMAKE_CURRENT_SOURCE_DIR}/rt.hlsl" VERBATIM)
add_custom_command(OUTPUT "${_out}/wg.cso"
  COMMAND ${CMAKE_COMMAND} -E make_directory "${_out}"
  COMMAND "${DXC_EXECUTABLE}" -nologo -T lib_6_8 -Zi -Qembed_debug -Od -Fo "${_out}/wg.cso" "${CMAKE_CURRENT_SOURCE_DIR}/wg.hlsl"
  DEPENDS "${CMAKE_CURRENT_SOURCE_DIR}/wg.hlsl" VERBATIM)
add_custom_target(d3d12-rt-fixture-shaders DEPENDS "${_out}/rt.cso" "${_out}/wg.cso")

add_executable(d3d12-rt-fixture main.cpp)
add_dependencies(d3d12-rt-fixture d3d12-rt-fixture-shaders)
target_compile_options(d3d12-rt-fixture PRIVATE /W4 /WX /permissive-)
target_link_libraries(d3d12-rt-fixture PRIVATE d3d12 dxgi)

if(EXISTS "${WINPIXEVENTRUNTIME_DIR}/Include/WinPixEventRuntime/pix3.h")
  target_compile_definitions(d3d12-rt-fixture PRIVATE FIXTURE_USE_PIX=1)
  target_include_directories(d3d12-rt-fixture PRIVATE "${WINPIXEVENTRUNTIME_DIR}/Include/WinPixEventRuntime")
  target_link_libraries(d3d12-rt-fixture PRIVATE "${WINPIXEVENTRUNTIME_DIR}/bin/x64/WinPixEventRuntime.lib")
  add_custom_command(TARGET d3d12-rt-fixture POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E copy_if_different
      "${WINPIXEVENTRUNTIME_DIR}/bin/x64/WinPixEventRuntime.dll" "$<TARGET_FILE_DIR:d3d12-rt-fixture>")
  message(STATUS "d3d12-rt-fixture: WinPixEventRuntime markers enabled")
else()
  target_compile_definitions(d3d12-rt-fixture PRIVATE FIXTURE_USE_PIX=0)
  message(STATUS "d3d12-rt-fixture: WinPixEventRuntime not found; GPU markers via BeginEvent only")
endif()

add_custom_command(TARGET d3d12-rt-fixture POST_BUILD
  COMMAND ${CMAKE_COMMAND} -E copy_if_different "${_out}/rt.cso" "${_out}/wg.cso" "$<TARGET_FILE_DIR:d3d12-rt-fixture>")
