# Native launcher runtime notices

The release launcher was built with the installed WinLibs x64 UCRT toolchain: GCC 16.1.0 and MinGW-w64 14.0.0. `WINLIBS-BUILD.txt` is the original local toolchain's version information, copied without changes. The compiler/tools themselves are not shipped in the application package.

The local toolchain did not contain standalone MinGW/GCC license notice files. The accompanying notices were retrieved verbatim from the corresponding upstream release tags, with source URLs and SHA-256 hashes recorded in `SOURCE-PROVENANCE.json`:

- `COPYING.MinGW-w64-runtime.txt`: upstream collected notices for binaries statically linked with MinGW-w64 runtime code.
- `MinGW-w64-COPYING.txt`, `MinGW-w64-DISCLAIMER.PD`, `MinGW-w64-AUTHORS.txt`: original MinGW-w64 license, public domain disclaimer, and attribution.
- `GCC-COPYING3` and `GCC-COPYING.RUNTIME`: original GPLv3 text and GCC Runtime Library Exception 3.1.

These files describe their respective upstream components. They do not assign a license to the independent application source. Keep this directory with the release launcher. The launcher imports only Windows system DLLs; no compiler DLL or .NET runtime is required for the launcher itself.
