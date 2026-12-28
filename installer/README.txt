SETPLECS - installation on Windows 11 x64
=========================================

Requirements
  - Windows 11 x64 (or Windows 10 2004+). .NET is not required: the application is self-contained.
  - WebView2 Runtime (included in Windows 11) for the SSH terminal.
  - Windows Remote Desktop control (mstscax.dll, included in Windows) for RDP.
  - Standard user: you do not need to be an administrator.

Install
  1. Extract the .zip to any folder.
  2. Double-click Install.cmd  (or: powershell -ExecutionPolicy Bypass -File .\Install-Setplecs.ps1 -Desktop)
  3. Open "Setplecs" from the Start menu.

  It is installed in %LOCALAPPDATA%\Programs\Setplecs. Your data lives in %LOCALAPPDATA%\Setplecs and is kept
  when updating or uninstalling. Passwords are stored in Windows Credential Manager.

Language
  Setplecs is in English and Spanish. It follows the language of Windows; change it in Settings > General.

Without installing (portable)
  Run Setplecs\Setplecs.exe directly. To keep the data in another folder: environment variable SETPLECS_DATA_DIR.

Uninstall
  Settings > Apps > Installed apps > Setplecs > Uninstall
  (keeps the inventory and credentials; to delete them: Uninstall-Setplecs.ps1 -RemoveData -RemoveCredentials)

The package is not digitally signed: SmartScreen may ask for confirmation ("More info" > "Run anyway").
