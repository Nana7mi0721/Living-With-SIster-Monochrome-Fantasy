cmake_minimum_required(VERSION 3.16)
project(lwsmf_host LANGUAGES CXX)

add_library(shell_core STATIC IMPORTED)
set_target_properties(shell_core PROPERTIES IMPORTED_LOCATION
    "${CMAKE_CURRENT_SOURCE_DIR}/../../../libs/${OHOS_ARCH}/liblwsmf_shell.a")
add_library(lwsmf_shell SHARED napi_bridge.cpp)
target_compile_features(lwsmf_shell PRIVATE cxx_std_17)
target_link_libraries(lwsmf_shell PRIVATE shell_core libace_napi.z.so libace_ndk.z.so
    libnative_vsync.so libnative_window.so libohaudio.so)
