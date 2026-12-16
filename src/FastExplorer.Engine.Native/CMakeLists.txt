# FastExplorer copy engine (native, Windows x64).
# MIT License. Copyright (c) FastExplorer contributors.
#
# Build (from the repository root):
#   cmake -S src/FastExplorer.Engine.Native -B out/engine -G "Visual Studio 17 2022" -A x64
#   cmake --build out/engine --config Release
# The CI workflow does the same with whatever VS generator is installed.

cmake_minimum_required(VERSION 3.20)
project(FastExplorer.Engine LANGUAGES CXX)

if(NOT WIN32)
    message(FATAL_ERROR "The FastExplorer engine is Windows-only.")
endif()

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

if(MSVC)
    # /permissive- keeps the code portable; /utf-8 makes source literals unambiguous.
    add_compile_options(/W4 /permissive- /utf-8 /EHsc /Zc:__cplusplus /Zc:preprocessor)
    add_compile_definitions(_WIN32_WINNT=0x0A00 WIN32_LEAN_AND_MEAN NOMINMAX UNICODE _UNICODE)
    add_link_options(/DYNAMICBASE /NXCOMPAT /HIGHENTROPYVA)
endif()

add_executable(FastExplorer.Engine
    src/main.cpp
    src/server.cpp
    src/job.cpp
    src/fsutil.cpp
    src/transfer.cpp
)

target_include_directories(FastExplorer.Engine PRIVATE src)
# shell32: PathMatchSpecW, SHFileOperation-style helpers. shlwapi: path matching.
target_link_libraries(FastExplorer.Engine PRIVATE shell32 shlwapi ole32)

if(MINGW)
    # The entry point is wmain; MinGW only selects the wide-char CRT startup
    # when -municode is passed (MSVC picks it up from the symbol itself).
    target_link_options(FastExplorer.Engine PRIVATE -municode -mconsole)
endif()

set_target_properties(FastExplorer.Engine PROPERTIES
    OUTPUT_NAME "FastExplorer.Engine"
    RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin"
    RUNTIME_OUTPUT_DIRECTORY_DEBUG "${CMAKE_BINARY_DIR}/bin"
    RUNTIME_OUTPUT_DIRECTORY_RELEASE "${CMAKE_BINARY_DIR}/bin"
)

# Embed a version resource so the binary shows up properly in Task Manager.
if(MSVC)
    set(ENGINE_VERSION_MAJOR 0)
    set(ENGINE_VERSION_MINOR 1)
    set(ENGINE_VERSION_PATCH 0)
    configure_file("${CMAKE_CURRENT_SOURCE_DIR}/engine.rc.in" "${CMAKE_CURRENT_BINARY_DIR}/engine.rc" @ONLY)
    target_sources(FastExplorer.Engine PRIVATE "${CMAKE_CURRENT_BINARY_DIR}/engine.rc")
endif()
