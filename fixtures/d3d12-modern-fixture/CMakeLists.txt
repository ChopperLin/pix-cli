cmake_minimum_required(VERSION 3.21)
project(pix_cli_d3d12_modern_fixture CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

# Optional WinPixEventRuntime (GPU PIX markers), as in the other fixtures.
set(WINPIXEVENTRUNTIME_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../../.local/deps/winpixeventruntime"
    CACHE PATH "Extracted WinPixEventRuntime NuGet package")

# Every shader is DXIL SM 6.6, compiled at build time with the Windows SDK's dxc, with embedded
# debug information (-Zi -Qembed_debug) so PIX has the sources and a PDB for each one.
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
message(STATUS "d3d12-modern-fixture: dxc ${DXC_EXECUTABLE}")

set(_src "${CMAKE_CURRENT_SOURCE_DIR}/modern.hlsl")
set(_out "${CMAKE_CURRENT_BINARY_DIR}/shaders")
set(_shaders
  "vs_6_6;VSRect" "ps_6_6;PSBindless" "ps_6_6;PSBindlessNonUniform" "ps_6_6;PSDynamicTable" "ps_6_6;PSColor"
  "vs_6_6;VSIndirect" "cs_6_6;CSIndirectArgs" "as_6_6;ASMain" "ms_6_6;MSMain"
  "vs_6_6;VSPoint" "gs_6_6;GSMain" "vs_6_6;VSPatch" "hs_6_6;HSMain" "ds_6_6;DSMain")
set(_csos)
# CMake flattens the "profile;entry" pairs above into one list: profile, entry, profile, entry, ...
list(LENGTH _shaders _n)
math(EXPR _last "${_n} - 1")
foreach(_i RANGE 0 ${_last} 2)
  math(EXPR _j "${_i} + 1")
  list(GET _shaders ${_i} _profile)
  list(GET _shaders ${_j} _entry)
  add_custom_command(OUTPUT "${_out}/${_entry}.cso"
    COMMAND ${CMAKE_COMMAND} -E make_directory "${_out}"
    COMMAND "${DXC_EXECUTABLE}" -nologo -T ${_profile} -E ${_entry} -Zi -Qembed_debug -Od -Fo "${_out}/${_entry}.cso" "${_src}"
    DEPENDS "${_src}" VERBATIM)
  list(APPEND _csos "${_out}/${_entry}.cso")
endforeach()
add_custom_target(d3d12-modern-fixture-shaders DEPENDS ${_csos})

add_executable(d3d12-modern-fixture main.cpp)
add_dependencies(d3d12-modern-fixture d3d12-modern-fixture-shaders)
target_compile_options(d3d12-modern-fixture PRIVATE /W4 /WX /permissive-)
target_link_libraries(d3d12-modern-fixture PRIVATE d3d12 dxgi)

if(EXISTS "${WINPIXEVENTRUNTIME_DIR}/Include/WinPixEventRuntime/pix3.h")
  target_compile_definitions(d3d12-modern-fixture PRIVATE FIXTURE_USE_PIX=1)
  target_include_directories(d3d12-modern-fixture PRIVATE "${WINPIXEVENTRUNTIME_DIR}/Include/WinPixEventRuntime")
  target_link_libraries(d3d12-modern-fixture PRIVATE "${WINPIXEVENTRUNTIME_DIR}/bin/x64/WinPixEventRuntime.lib")
  add_custom_command(TARGET d3d12-modern-fixture POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E copy_if_different
      "${WINPIXEVENTRUNTIME_DIR}/bin/x64/WinPixEventRuntime.dll" "$<TARGET_FILE_DIR:d3d12-modern-fixture>")
  message(STATUS "d3d12-modern-fixture: WinPixEventRuntime markers enabled")
else()
  target_compile_definitions(d3d12-modern-fixture PRIVATE FIXTURE_USE_PIX=0)
  message(STATUS "d3d12-modern-fixture: WinPixEventRuntime not found; GPU markers via BeginEvent only")
endif()

add_custom_command(TARGET d3d12-modern-fixture POST_BUILD
  COMMAND ${CMAKE_COMMAND} -E copy_if_different ${_csos} "$<TARGET_FILE_DIR:d3d12-modern-fixture>")
