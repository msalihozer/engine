cmake_minimum_required(VERSION 3.20)
project(BroadcastVideoEngine VERSION 1.0.0 LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
set(CMAKE_EXPORT_COMPILE_COMMANDS ON)

option(ENABLE_AJA "Enable AJA NTV2 SDK hardware backend (requires third_party/libajantv2)" OFF)
option(ENABLE_DECKLINK "Enable Blackmagic DeckLink SDK hardware backend (requires third_party/decklink)" OFF)
option(BUILD_TESTS "Build automated broadcast engine verification tests" ON)

set(FFMPEG_ROOT "${CMAKE_SOURCE_DIR}/third_party/ffmpeg" CACHE PATH "Path to FFmpeg dev root")

if(NOT EXISTS "${FFMPEG_ROOT}/include/libavformat/avformat.h")
    message(FATAL_ERROR "FFmpeg headers not found under ${FFMPEG_ROOT}/include. Please place FFmpeg shared dev build there.")
endif()

# Core static library shared by Service executable and unit/integration tests
add_library(broadcast_core STATIC
    engine/src/core/logger.cpp
    engine/src/core/config.cpp
    engine/src/core/system_metrics.cpp
    engine/src/media/mxf_probe.cpp
    engine/src/media/media_library.cpp
    engine/src/media/mxf_reader.cpp
    engine/src/media/mxf_writer.cpp
    engine/src/scheduler/failsafe_generator.cpp
    engine/src/scheduler/playlist_engine.cpp
    engine/src/graphics/overlay_compositor.cpp
    engine/src/io/virtual_backend.cpp
    engine/src/io/aja_ntv2_backend.cpp
    engine/src/io/decklink_backend.cpp
    engine/src/io/backend_factory.cpp
    engine/src/ipc/preview_shm.cpp
    engine/src/ipc/control_server.cpp
    engine/src/service/engine_runner.cpp
)

target_include_directories(broadcast_core
    PUBLIC
        "${CMAKE_SOURCE_DIR}/engine/include"
        "${FFMPEG_ROOT}/include"
)

if(MSVC)
    target_compile_options(broadcast_core PRIVATE /W4 /permissive- /EHsc)
    target_compile_definitions(broadcast_core PUBLIC _CRT_SECURE_NO_WARNINGS NOMINMAX)
    set(FFMPEG_LIBS
        "${FFMPEG_ROOT}/lib/avformat.lib"
        "${FFMPEG_ROOT}/lib/avcodec.lib"
        "${FFMPEG_ROOT}/lib/avutil.lib"
        "${FFMPEG_ROOT}/lib/swscale.lib"
        "${FFMPEG_ROOT}/lib/swresample.lib"
    )
else()
    target_compile_options(broadcast_core PRIVATE -Wall -Wextra -Wno-unused-parameter)
    set(FFMPEG_LIBS
        "${FFMPEG_ROOT}/lib/libavformat.dll.a"
        "${FFMPEG_ROOT}/lib/libavcodec.dll.a"
        "${FFMPEG_ROOT}/lib/libavutil.dll.a"
        "${FFMPEG_ROOT}/lib/libswscale.dll.a"
        "${FFMPEG_ROOT}/lib/libswresample.dll.a"
    )
endif()

target_link_libraries(broadcast_core PUBLIC ${FFMPEG_LIBS})

if(WIN32)
    target_link_libraries(broadcast_core PUBLIC ws2_32 avrt advapi32 ole32 psapi gdi32 gdiplus)
endif()

# Optional AJA NTV2 SDK Integration (open-source aja-video/libajantv2)
if(ENABLE_AJA)
    set(AJA_ROOT "${CMAKE_SOURCE_DIR}/third_party/libajantv2" CACHE PATH "Path to AJA libajantv2")
    if(NOT EXISTS "${AJA_ROOT}/ajantv2/includes/ntv2card.h")
        message(FATAL_ERROR "ENABLE_AJA=ON but libajantv2 not found at ${AJA_ROOT}")
    endif()
    set(AJANTV2_BUILD_OPENSOURCE ON CACHE BOOL "" FORCE)
    set(AJANTV2_BUILD_SHARED OFF CACHE BOOL "" FORCE)
    set(AJANTV2_DISABLE_DEMOS ON CACHE BOOL "" FORCE)
    set(AJANTV2_DISABLE_DRIVER ON CACHE BOOL "" FORCE)
    set(AJANTV2_DISABLE_TOOLS ON CACHE BOOL "" FORCE)
    set(AJANTV2_DISABLE_TESTS ON CACHE BOOL "" FORCE)
    set(AJANTV2_DISABLE_PLUGIN_LOAD ON CACHE BOOL "" FORCE)
    set(AJANTV2_DISABLE_RDMA ON CACHE BOOL "" FORCE)
    add_subdirectory("${AJA_ROOT}" "${CMAKE_BINARY_DIR}/ajantv2")
    if(NOT MSVC)
        target_compile_options(ajantv2 PRIVATE -fms-extensions -Wno-everything)
        target_compile_options(broadcast_core PRIVATE -fms-extensions)
    endif()
    target_compile_definitions(broadcast_core PUBLIC BROADCAST_ENABLE_AJA=1)
    target_link_libraries(broadcast_core PUBLIC ajantv2)
endif()

# Optional Blackmagic DeckLink SDK Integration
if(ENABLE_DECKLINK)
    set(DECKLINK_ROOT "${CMAKE_SOURCE_DIR}/third_party/decklink" CACHE PATH "Path to Blackmagic DeckLink SDK headers")
    if(NOT EXISTS "${DECKLINK_ROOT}/DeckLinkAPI_h.h")
        message(FATAL_ERROR "ENABLE_DECKLINK=ON but DeckLinkAPI_h.h not found in ${DECKLINK_ROOT}")
    endif()
    target_include_directories(broadcast_core PUBLIC "${DECKLINK_ROOT}")
    target_compile_definitions(broadcast_core PUBLIC BROADCAST_ENABLE_DECKLINK=1)
endif()

# Windows Service / Console Engine Executable
add_executable(BroadcastEngineService engine/src/main.cpp)
target_link_libraries(BroadcastEngineService PRIVATE broadcast_core)
if(NOT MSVC)
    target_link_options(BroadcastEngineService PRIVATE -static-libstdc++ -static-libgcc)
endif()

# Copy FFmpeg runtime DLLs and default config next to executable
file(GLOB FFMPEG_DLLS "${FFMPEG_ROOT}/bin/*.dll")
add_custom_command(TARGET BroadcastEngineService POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E copy_if_different ${FFMPEG_DLLS} "$<TARGET_FILE_DIR:BroadcastEngineService>"
    COMMAND ${CMAKE_COMMAND} -E make_directory "$<TARGET_FILE_DIR:BroadcastEngineService>/config"
    COMMAND ${CMAKE_COMMAND} -E copy_if_different "${CMAKE_SOURCE_DIR}/config/engine.default.json" "$<TARGET_FILE_DIR:BroadcastEngineService>/config/engine.default.json"
)

# Optional Isolated CEF Off-Screen HTML Renderer (BroadcastHtmlRenderer.exe)
file(GLOB CEF_CANDIDATES "${CMAKE_SOURCE_DIR}/third_party/cef/cef_binary_*")
if(CEF_CANDIDATES)
    list(GET CEF_CANDIDATES 0 CEF_AUTO_ROOT)
endif()
set(CEF_ROOT "${CEF_AUTO_ROOT}" CACHE PATH "Path to CEF binary minimal distribution")

if(WIN32 AND EXISTS "${CEF_ROOT}/include/capi/cef_app_capi.h")
    message(STATUS "Building isolated CEF HTML renderer using ${CEF_ROOT}")
    add_executable(BroadcastHtmlRenderer engine/src/graphics/html_renderer_main.cpp)
    target_include_directories(BroadcastHtmlRenderer PRIVATE
        "${CMAKE_SOURCE_DIR}/engine/include"
        "${CEF_ROOT}"
    )
    set_target_properties(BroadcastHtmlRenderer PROPERTIES
        RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/cef"
    )
    if(NOT MSVC)
        target_compile_options(BroadcastHtmlRenderer PRIVATE -Wall -Wextra -Wno-unused-parameter)
        target_link_options(BroadcastHtmlRenderer PRIVATE -static-libstdc++ -static-libgcc -mwindows)
    endif()
    add_custom_command(TARGET BroadcastHtmlRenderer POST_BUILD
        COMMAND ${CMAKE_COMMAND} -E copy_directory "${CEF_ROOT}/Release" "${CMAKE_BINARY_DIR}/cef"
        COMMAND ${CMAKE_COMMAND} -E copy_directory "${CEF_ROOT}/Resources" "${CMAKE_BINARY_DIR}/cef"
    )
endif()

if(BUILD_TESTS)
    enable_testing()
    add_executable(BroadcastEngineTests engine/tests/engine_tests.cpp)
    target_link_libraries(BroadcastEngineTests PRIVATE broadcast_core)
    if(NOT MSVC)
        target_link_options(BroadcastEngineTests PRIVATE -static-libstdc++ -static-libgcc)
    endif()
    add_dependencies(BroadcastEngineTests BroadcastEngineService)
    add_test(NAME BroadcastEngineTests COMMAND BroadcastEngineTests)
endif()
