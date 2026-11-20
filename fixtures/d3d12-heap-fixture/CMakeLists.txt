cmake_minimum_required(VERSION 3.21)
project(pix_cli_d3d12_heap_fixture CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

add_executable(d3d12-heap-fixture main.cpp)
target_compile_options(d3d12-heap-fixture PRIVATE /W4 /WX /permissive-)
target_link_libraries(d3d12-heap-fixture PRIVATE d3d12 dxgi)
