cmake_minimum_required(VERSION 3.20)
project(stepmesh CXX)

# OpenCASCADE's static libraries, built by native\build-occt.ps1. The linker takes from them
# what reading and tessellating STEP needs, a small part of the whole.
set(OCCT "${CMAKE_CURRENT_SOURCE_DIR}/../occt")
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded")
file(GLOB OCCT_LIBRARIES "${OCCT}/win64/vc*/lib/TK*.lib")
if(NOT OCCT_LIBRARIES)
    message(FATAL_ERROR "OpenCASCADE is not built. Run native\\build-occt.ps1 once.")
endif()

add_executable(stepmesh stepmesh.cpp stepmesh.manifest)
target_compile_features(stepmesh PRIVATE cxx_std_17)
target_compile_options(stepmesh PRIVATE /W4 /O2 /EHsc /utf-8 /external:W0 /external:I "${OCCT}/inc")
target_compile_definitions(stepmesh PRIVATE OCCT_NO_PLUGINS OCCT_STATIC_BUILD UNICODE _UNICODE)
target_link_libraries(stepmesh PRIVATE ${OCCT_LIBRARIES} advapi32 user32 gdi32 shell32 ws2_32 psapi)
target_link_options(stepmesh PRIVATE /OPT:REF /OPT:ICF /STACK:16777216)

install(TARGETS stepmesh RUNTIME DESTINATION bin)
