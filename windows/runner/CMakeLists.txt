cmake_minimum_required(VERSION 3.14)
project(runner LANGUAGES CXX)

# Define the application target. To change its name, change BINARY_NAME in the
# top-level CMakeLists.txt, not the value here, or `flutter run` will no longer
# work.
#
# Any new source files that you add to the application should be added here.
add_executable(${BINARY_NAME} WIN32
  "flutter_window.cpp"
  "main.cpp"
  "runtime_launcher.cpp"
  "utils.cpp"
  "window_activation.cpp"
  "window_tray.cpp"
  "win32_window.cpp"
  "${FLUTTER_MANAGED_DIR}/generated_plugin_registrant.cc"
  "Runner.rc"
  "runner.exe.manifest"
)

# Apply the standard set of build settings. This can be removed for applications
# that need different build settings.
apply_standard_settings(${BINARY_NAME})
target_compile_options(${BINARY_NAME} PRIVATE $<$<COMPILE_LANGUAGE:CXX>:/utf-8>)

# Add preprocessor definitions for the build version.
target_compile_definitions(${BINARY_NAME} PRIVATE "FLUTTER_VERSION=\"${FLUTTER_VERSION}\"")
target_compile_definitions(${BINARY_NAME} PRIVATE "FLUTTER_VERSION_MAJOR=${FLUTTER_VERSION_MAJOR}")
target_compile_definitions(${BINARY_NAME} PRIVATE "FLUTTER_VERSION_MINOR=${FLUTTER_VERSION_MINOR}")
target_compile_definitions(${BINARY_NAME} PRIVATE "FLUTTER_VERSION_PATCH=${FLUTTER_VERSION_PATCH}")
target_compile_definitions(${BINARY_NAME} PRIVATE "FLUTTER_VERSION_BUILD=${FLUTTER_VERSION_BUILD}")

# Disable Windows macros that collide with C++ standard library functions.
target_compile_definitions(${BINARY_NAME} PRIVATE "NOMINMAX")

# Add dependency libraries and include directories. Add any application-specific
# dependencies here.
target_link_libraries(${BINARY_NAME} PRIVATE flutter flutter_wrapper_app)
target_link_libraries(${BINARY_NAME} PRIVATE comctl32 dwmapi shell32)
target_link_options(${BINARY_NAME} PRIVATE "$<$<CONFIG:Release>:/PDBALTPATH:%_PDB%>")
# 使用项目清单中的管理员声明，避免链接器再次生成相冲突的 asInvoker 声明。
target_link_options(${BINARY_NAME} PRIVATE "/MANIFESTUAC:NO")
target_include_directories(${BINARY_NAME} PRIVATE "${CMAKE_SOURCE_DIR}")

# Run the Flutter tool portions of the build. This must not be removed.
add_dependencies(${BINARY_NAME} flutter_assemble)

set(RUNNER_TEST_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../../tool/test")
add_executable(routingstudio_windows_tray_test EXCLUDE_FROM_ALL
  "${RUNNER_TEST_DIR}/windows_tray_test.cpp"
  "window_activation.cpp"
  "window_tray.cpp"
  "Runner.rc"
)
target_link_libraries(routingstudio_windows_tray_test PRIVATE shell32)

add_executable(routingstudio_windows_frame_test EXCLUDE_FROM_ALL
  "${RUNNER_TEST_DIR}/windows_frame_test.cpp"
  "win32_window.cpp"
  "Runner.rc"
  "runner.exe.manifest"
)
target_link_libraries(routingstudio_windows_frame_test PRIVATE flutter comctl32 dwmapi)
target_link_options(routingstudio_windows_frame_test PRIVATE "/MANIFESTUAC:NO")
add_custom_command(TARGET routingstudio_windows_frame_test POST_BUILD
  COMMAND ${CMAKE_COMMAND} -E copy_if_different "${FLUTTER_LIBRARY}"
          "$<TARGET_FILE_DIR:routingstudio_windows_frame_test>"
  VERBATIM
)

add_executable(routingstudio_windows_portable_test EXCLUDE_FROM_ALL
  "${RUNNER_TEST_DIR}/windows_portable_test.cpp"
)
foreach(test_target IN ITEMS routingstudio_windows_tray_test
                             routingstudio_windows_frame_test
                             routingstudio_windows_portable_test)
  apply_standard_settings(${test_target})
  target_compile_options(${test_target} PRIVATE $<$<COMPILE_LANGUAGE:CXX>:/utf-8>)
  set_target_properties(${test_target} PROPERTIES
    RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/native-tests")
endforeach()
