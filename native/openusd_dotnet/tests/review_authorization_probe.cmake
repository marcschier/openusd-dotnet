add_executable(openusd_review_authorization_probe
    "${CMAKE_CURRENT_LIST_DIR}/review_authorization_probe.cpp")
target_compile_features(openusd_review_authorization_probe PRIVATE cxx_std_17)
target_compile_definitions(openusd_review_authorization_probe PRIVATE
    OPENUSD_DOTNET_BUILD OPENUSD_DOTNET_ENABLE_TEST_HOOKS)
target_include_directories(openusd_review_authorization_probe PRIVATE
    "${CMAKE_CURRENT_LIST_DIR}/../private")
target_link_libraries(openusd_review_authorization_probe PRIVATE openusd_dotnet_test usd_m)
if(TARGET openusd_native_sanitizers)
    target_link_libraries(openusd_review_authorization_probe PRIVATE openusd_native_sanitizers)
endif()
if(MSVC)
    target_compile_options(openusd_review_authorization_probe PRIVATE /W4 /WX /permissive-)
else()
    target_compile_options(openusd_review_authorization_probe PRIVATE -Wall -Wextra -Wpedantic -Werror)
endif()

set(_review_authorization_tests)
foreach(_target root sublayer session review)
    if(_target STREQUAL "review")
        set(_operations cycle)
    elseif(_target STREQUAL "root")
        set(_operations apply restore export race)
    else()
        set(_operations apply restore)
    endif()
    foreach(_operation IN LISTS _operations)
        set(_name "openusd_review_authorization_${_target}_${_operation}")
        add_test(NAME "${_name}"
            COMMAND openusd_review_authorization_probe
                "${_openusd_test_prefix}/lib/usd"
                "${CMAKE_CURRENT_BINARY_DIR}/${_name}"
                "${_target}" "${_operation}")
        list(APPEND _review_authorization_tests "${_name}")
    endforeach()
endforeach()
set_tests_properties(${_review_authorization_tests} PROPERTIES
    TIMEOUT 120
    ENVIRONMENT_MODIFICATION
        "PATH=path_list_prepend:${_openusd_test_prefix}/lib;PATH=path_list_prepend:${_openusd_test_prefix}/bin")
