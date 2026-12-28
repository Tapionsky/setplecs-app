# Setplecs

Free, open-source Windows desktop client for infrastructure technicians: SSH, SFTP, embedded RDP, serial consoles and databases in a single window, organized by customer.

Everything stays on your PC. There is no account, no telemetry and no cloud, and it installs without administrator rights.

![Setplecs main window with demo data](docs/images/app.png)

The interface is available in **English and Spanish**. It follows the language of Windows the first time, and you can change it in **Settings > General**.

## Download

1. Go to [Releases](../../releases/latest) and download `Setplecs-<version>-win-x64.msi`.
2. Double-click it and press **Install**.

Requirements: Windows 11 x64 (or Windows 10 version 2004 or later) and the WebView2 Runtime, which is included in Windows 11. You do not need to install .NET.

**The installer is not code-signed yet**, so Windows SmartScreen may show a warning. Before choosing "More info" and "Run anyway", check that the file is the one published here by comparing its SHA-256 with the one in the release notes:

```powershell
Get-FileHash .\Setplecs-0.9.0-win-x64.msi
```

You can also [build it yourself](#build-from-source).

## Features

- **Inventory** with separate spaces per customer, folders, tags and search. Imports CSV, `.rdp` and OpenSSH config files.
- **SSH** terminal (xterm.js) with password, private key and keyboard-interactive (MFA) sign-in.
- **SFTP** browser with a transfer queue, conflict handling and SHA-256 calculation.
- **RDP** in a tab or full screen, using the Remote Desktop control built into Windows.
- **Serial (COM)** console for switches, UPS units and other devices.
- **Databases**: SQL Server, PostgreSQL and MySQL/MariaDB, read-only by default in production environments.
- **Tools**: IPv4 scanner, continuous ping, DNS and step-by-step connection diagnostics.
- **Split view** with up to four sessions.
- **Optional vault** that encrypts saved passwords with a master password and a TOTP code.

## Security

- Passwords are stored in Windows Credential Manager, never in the database, logs, command-line arguments or backups.
- The server's identity (SSH fingerprint, RDP or database certificate) is checked before your password is requested. If it changes, the connection is blocked.
- The inventory database itself (names, addresses, user names) is **not** encrypted.

See [SECURITY.md](SECURITY.md) for the details, the known limits and how to report a vulnerability.

## Where your data lives

| What | Where |
|---|---|
| Inventory, trusted servers, history, settings | `%LOCALAPPDATA%\Setplecs\setplecs.db` |
| Saved passwords | Windows Credential Manager, entries starting with `Setplecs/` |
| Automatic backups | `%LOCALAPPDATA%\Setplecs\backups\` |
| Technical logs, kept 14 days | `%LOCALAPPDATA%\Setplecs\logs\` |

Uninstalling removes the program and keeps your data and credentials.

## Project status

Setplecs is under active development (0.x). SSH, SFTP, PostgreSQL and MariaDB are tested against real servers in a lab, and RDP has been used against real Windows machines. These parts still need real-world testing:

- Serial connections with physical hardware.
- SQL Server and Oracle MySQL 8.
- Screen readers and unusual display scaling.

SSH agents, bastion hosts, RD Gateway and resuming interrupted transfers are not supported yet.

## Build from source

You need the .NET 10 SDK (`global.json` asks for 10.0.404 or a later 10.0 feature band). The solution compiles on Windows, macOS and Linux, but the app only runs on Windows.

```bash
dotnet build Setplecs.slnx
dotnet test --project tests/Setplecs.Core.Tests
dotnet run --project src/Setplecs.App
```

Set `SETPLECS_DATA_DIR` to an empty folder to try it without touching your real inventory.

To build the MSI on Windows, install WiX 5 and run the packaging script:

```powershell
dotnet tool install --global wix --version 5.0.2
wix extension add -g WixToolset.UI.wixext/5.0.2
powershell -ExecutionPolicy Bypass -File .\installer\build-package.ps1
```

`installer/wizard/wizard.dll` is the setup wizard, committed as a binary so that packaging does not need a C++ compiler. Its source is next to it, and `installer/wizard/build.sh` rebuilds it with MinGW-w64.

The SSH tests need Docker: run `bash lab/setup-lab.sh` first. Without the lab they are skipped. The passwords and the TOTP secret in `lab/` and `tests/` only exist for those disposable containers.

| Folder | Contents |
|---|---|
| `src/Setplecs.Core` | Portable core: model, SQLite, sessions, trust, transfers, scanner, vault |
| `src/Setplecs.Windows` | Credential Manager, serial ports and RDP control interop |
| `src/Setplecs.App` | WPF application |
| `design/` | Source images of the brand |
| `tests/`, `lab/` | Tests and the disposable Docker SSH lab |
| `installer/` | MSI packages, setup wizard and PowerShell installer |
| `tools/` | RDP probe and brand and icon generators |
| `docs/` | [Technical decisions](docs/DECISIONS.md) and [dependencies](docs/DEPENDENCIES.md) |

## Translations

The texts are in English in the source code, and the English text is also the key. The Spanish translation is in `src/Setplecs.Core/Localization/es.json` (code and XAML) and `src/Setplecs.App/Resources/Strings.es.xaml`. The tests check that no text is missing and that the placeholders match.

## License

Copyright (C) 2026 Tapionsky.

Setplecs is free software under the [GNU General Public License, version 3](LICENSE), with an [additional permission](LICENSE-EXCEPTION.txt) to combine it with the Microsoft components it needs to run. It comes with **no warranty**.

Third-party components keep their own licenses; see [docs/DEPENDENCIES.md](docs/DEPENDENCIES.md). Product names and logos belong to their owners and only identify each system. They do not imply endorsement.
