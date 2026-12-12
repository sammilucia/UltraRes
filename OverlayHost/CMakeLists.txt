cmake_minimum_required(VERSION 3.20)
project(OverlayHost LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

add_executable(OverlayHost
    src/main.cpp
    src/logger.h
    src/logger.cpp
    src/ipc_server.h
    src/ipc_server.cpp
    src/d3d11_device.h
    src/d3d11_device.cpp
    src/capture_engine.h
    src/capture_engine.cpp
    src/shader_pipeline.h
    src/shader_pipeline.cpp
    src/overlay_window.h
    src/overlay_window.cpp
    src/display_util.h
)

target_include_directories(OverlayHost PRIVATE src)

target_link_libraries(OverlayHost PRIVATE
    d3d11.lib
    dxgi.lib
    windowsapp.lib
    d3dcompiler.lib
    shell32.lib
    dwmapi.lib
)
