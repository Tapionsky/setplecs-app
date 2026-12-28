# Dependencies and licenses

Versions are pinned in `Directory.Packages.props`. The notices installed with the app are in `src/Setplecs.App/THIRD-PARTY-NOTICES.txt` and `src/Setplecs.App/licenses/`.

## Distributed with Setplecs

| Component | Version | License |
|---|---|---|
| .NET runtime, WPF and Windows Forms | 10.0 | MIT, plus the notices of its own components |
| Windows SDK projection for .NET | 10.0.19041 | Windows SDK terms |
| Microsoft.Data.Sqlite | 10.0.15 | MIT |
| SQLitePCLRaw, with SQLite | 2.1.13 | Apache-2.0; SQLite is public domain |
| SSH.NET | 2026.0.1 | MIT |
| BouncyCastle.Cryptography | 2.7.0 | MIT |
| System.IO.Ports | 10.0.15 | MIT |
| Microsoft.Data.SqlClient and Microsoft.IdentityModel | 7.1.2 / 8.16.0 | MIT |
| Microsoft.Data.SqlClient.SNI | 7.1.2 | **Proprietary Microsoft terms**, redistributable unmodified |
| Npgsql | 10.0.4 | PostgreSQL License |
| MySqlConnector | 2.6.2 | MIT |
| Microsoft.Web.WebView2 SDK | 1.0.4370.26 | BSD-style Microsoft license |
| QRCoder | 1.6.0 | MIT |
| xterm.js and its fit, search and unicode11 add-ons | 6.0.0 | MIT |
| Onest font | n/a | SIL OFL 1.1 |
| Operating system logos (Simple Icons) | 16.39.0 | CC0, except Debian (CC BY-SA 3.0) and Rocky Linux (CC BY-SA 4.0) |
| Settings icon (Lucide) | n/a | ISC |

The Windows Remote Desktop control and the WebView2 Runtime are not redistributed. Setplecs uses the ones installed in Windows.

[LICENSE-EXCEPTION.txt](../LICENSE-EXCEPTION.txt) allows the GPLv3 code to be combined with the Microsoft components that are not free software.

## Development only

xunit.v3 (Apache-2.0), Microsoft.NET.Test.Sdk (MIT), WiX Toolset 5 (MS-RL), msitools (LGPL-2.1+), MinGW-w64 and pngjs (MIT).
