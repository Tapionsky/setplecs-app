// Test harness for the wizard: plays the role of Windows Installer where the engine does not support embedded interfaces
// (Wine). It opens the MSI, calls the DLL in the same order as Windows and runs the installation with its messages.
// Usage: harness.exe <package.msi> <wizard.dll>
#define UNICODE
#include <windows.h>
#include <msi.h>
#include <msiquery.h>
#include <cstdio>
using Initialize = UINT(__stdcall*)(MSIHANDLE, LPCWSTR, LPDWORD);
using Messages = int(__stdcall*)(UINT, MSIHANDLE);
using Shutdown = DWORD(__stdcall*)();
static Messages g_messages;
static int WINAPI Forward(LPVOID, UINT type, MSIHANDLE r)
{
    const int res = g_messages(type, r);
    if ((type & 0xFF000000) == INSTALLMESSAGE_ERROR || (type & 0xFF000000) == INSTALLMESSAGE_INSTALLEND) std::printf("message %08x -> %d\n", type, res);
    return res;
}
int wmain(int, wchar_t** a)
{
    const HMODULE m = LoadLibraryW(a[2]);
    if (!m) { std::printf("LoadLibrary %lu\n", GetLastError()); return 1; }
    const auto initialize = reinterpret_cast<Initialize>(reinterpret_cast<void*>(GetProcAddress(m, "InitializeEmbeddedUI")));
    g_messages = reinterpret_cast<Messages>(reinterpret_cast<void*>(GetProcAddress(m, "EmbeddedUIHandler")));
    const auto shutdown = reinterpret_cast<Shutdown>(reinterpret_cast<void*>(GetProcAddress(m, "ShutdownEmbeddedUI")));
    MsiSetInternalUI(INSTALLUILEVEL_NONE, nullptr);
    MSIHANDLE h = 0;
    UINT r = MsiOpenPackageW(a[1], &h);
    std::printf("MsiOpenPackage %u\n", r);
    if (r) return int(r);
    DWORD level = INSTALLUILEVEL_FULL;
    r = initialize(h, L"", &level);
    std::printf("InitializeEmbeddedUI %u level %lx\n", r, level);
    std::fflush(stdout);
    if (r) return int(r);
    MsiSetInternalUI(INSTALLUILEVEL(level), nullptr);
    INSTALLUI_HANDLER_RECORD previousHandler = nullptr;
    MsiSetExternalUIRecord(Forward, 0x0E007FFF, nullptr, &previousHandler);
    r = MsiDoActionW(h, L"INSTALL");
    std::printf("INSTALL %u\n", r);
    std::fflush(stdout);
    MsiCloseHandle(h);
    shutdown();
    std::printf("end\n");
    return int(r);
}
