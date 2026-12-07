# memx-shim: C wrapper over the MemryX MxAccl runtime for CamWall AI.
#
#   Windows:  cmake -S . -B build -A x64 && cmake --build build --config Release     -> build/Release/memx_shim.dll
#             (or build.cmd, which only needs the Visual Studio C++ tools)
#   Linux:    cmake -S . -B build -DCMAKE_BUILD_TYPE=Release && cmake --build build   -> build/libmemx_shim.so
#
# MEMRYX_ROOT points at the SDK: default "C:/Program Files/MemryX" on Windows, /usr on Linux (memx-accl package).
cmake_minimum_required(VERSION 3.16)
project(memx_shim CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

if(WIN32)
  set(MEMRYX_ROOT "C:/Program Files/MemryX" CACHE PATH "MemryX SDK folder")
else()
  set(MEMRYX_ROOT "/usr" CACHE PATH "MemryX SDK folder")
endif()

find_path(MEMX_INCLUDE memx/accl/MxAcclMT.h HINTS "${MEMRYX_ROOT}/include" REQUIRED)
find_library(MEMX_ACCL NAMES memx-accl HINTS "${MEMRYX_ROOT}/lib" REQUIRED)

add_library(memx_shim SHARED memx_shim.cpp memx_shim.h)
target_include_directories(memx_shim PRIVATE "${MEMX_INCLUDE}")
find_library(MEMX_UDRIVER NAMES udriver memx HINTS "${MEMRYX_ROOT}/lib")
target_link_libraries(memx_shim PRIVATE "${MEMX_ACCL}")
if(MEMX_UDRIVER)
  target_link_libraries(memx_shim PRIVATE "${MEMX_UDRIVER}")
endif()
set_target_properties(memx_shim PROPERTIES CXX_VISIBILITY_PRESET hidden)
if(MSVC)
  target_compile_options(memx_shim PRIVATE /EHsc /W3 /utf-8)
  target_compile_definitions(memx_shim PRIVATE _CRT_SECURE_NO_WARNINGS NOMINMAX)
endif()
