# xyl_pack_bin.cmake -- pack all files under XYL_BIN_DIR into a deflate ZIP32 (rc.zip).
# MUST be run with WORKING_DIRECTORY = XYL_BIN_DIR: CMake's file(ARCHIVE_CREATE) stores entry
# names relative to the current working directory, which yields exactly
# "<name>" / "locales/<pak>" (no "bin/" prefix), using '/' separators, method 8 (deflate).
if(NOT DEFINED XYL_BIN_DIR OR NOT DEFINED XYL_RC_ZIP)
  message(FATAL_ERROR "xyl_pack_bin: missing required variables")
endif()
file(GLOB_RECURSE _files LIST_DIRECTORIES false RELATIVE "${XYL_BIN_DIR}" "${XYL_BIN_DIR}/*")
list(SORT _files)
list(LENGTH _files _count)
if(_count EQUAL 0)
  message(FATAL_ERROR "xyl_pack_bin: no files found under ${XYL_BIN_DIR}")
endif()
set(_abs "")
foreach(_f ${_files})
  list(APPEND _abs "${XYL_BIN_DIR}/${_f}")
endforeach()
get_filename_component(_out_dir "${XYL_RC_ZIP}" DIRECTORY)
file(MAKE_DIRECTORY "${_out_dir}")
file(REMOVE "${XYL_RC_ZIP}")
file(ARCHIVE_CREATE OUTPUT "${XYL_RC_ZIP}" PATHS ${_abs} FORMAT zip)
message(STATUS "xyl_pack_bin: packed ${_count} files -> ${XYL_RC_ZIP}")
