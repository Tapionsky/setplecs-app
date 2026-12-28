#!/usr/bin/env bash
# Builds the wizard (wizard.dll, Windows x64) with MinGW-w64. It needs nothing on the target PC.
# Debian/Ubuntu: apt install g++-mingw-w64-x86-64 · macOS: brew install mingw-w64 · Windows: MSYS2 (mingw-w64-ucrt-x86_64-gcc).
# wizard.dll is kept in the repository so that build-package does not depend on the compiler: rebuild it when the code changes.
set -euo pipefail
cd "$(dirname "$0")"
P=x86_64-w64-mingw32-
O=$(mktemp -d); trap 'rm -rf "$O"' EXIT
${P}windres -c 65001 wizard.rc -O coff -o "$O/rc.o"
${P}g++ -std=c++20 -O2 -Wall -Wextra -Wno-cast-function-type -municode -shared -static -s \
  -D_WIN32_WINNT=0x0A00 -Wl,--dynamicbase,--nxcompat,--high-entropy-va,--no-insert-timestamp -Wl,--kill-at \
  wizard.cpp "$O/rc.o" -o wizard.dll \
  -lmsi -lgdiplus -ldwmapi -lole32 -luuid -lshell32 -lgdi32 -luser32 -ladvapi32
ls -l wizard.dll
