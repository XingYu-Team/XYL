// bin_resource.h -- build contract for the runtime payload embedded in XYL.exe.
//
// Shared by the resource script (w01, .rc) and bin_extractor.cpp. Keep this file ASCII-only:
// rc.exe on non-UTF-8 code pages mis-parses UTF-8 comments and can swallow following lines.
//
// Resource type : RT_RCDATA (numeric 10; XYL_BIN_RESOURCE_TYPE)
// Resource id   : 101       (XYL_BIN_RESOURCE_ID)
// Payload       : rc.zip -- standard ZIP32 built by w01 with zlib:
//                 deflate (method 8) or store (method 0); entry paths are relative to
//                 XYLData\bin root (no "bin/" prefix, subdirectories allowed).
#ifndef XYL_BIN_RESOURCE_ID
#define XYL_BIN_RESOURCE_ID 101
#endif

#ifndef XYL_BIN_RESOURCE_TYPE
#define XYL_BIN_RESOURCE_TYPE 10
#endif
