# Adds the file details (version.rc) to the wrapper without changing its sources. build.ps1 passes this file as
# CMAKE_PROJECT_OpenCvSharpExtern_INCLUDE; the call waits until the wrapper's own files have made the target. CMake reads
# a deferred call's variables when it runs, so the folder is kept in one of our own.
set(KAPTION_NATIVE_DIR "${CMAKE_CURRENT_LIST_DIR}")
cmake_language(DEFER CALL target_sources OpenCvSharpExtern PRIVATE "${KAPTION_NATIVE_DIR}/version.rc")
