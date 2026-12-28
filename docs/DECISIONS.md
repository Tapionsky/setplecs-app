# Technical decisions

Summary of the decisions that affect behavior, security or compatibility. Source comments refer to them by number (for example, D14).

| # | Decision | Reason and consequences |
|---|---|---|
| D01 | .NET 10, WPF and SQLite, published self-contained for win-x64. | No .NET installation needed. Requires the WebView2 Runtime, included in Windows 11. |
| D02 | SSH.NET for SSH and SFTP. | Covers password, key and keyboard-interactive sign-in. No SSH agent support. |
| D03 | The SFTP browser opens its own SSH connection. | A server without SFTP does not affect the terminal. |
| D04 | The password is requested only after the server's fingerprint has been verified. | Secrets are never sent to an unverified server. |
| D05 | Trust is stored per space, protocol, normalized host and port. | The same private address can exist at several customers. |
| D06 | A changed fingerprint blocks the connection. Replacing it requires pasting the verified new one. | One click cannot accept a man-in-the-middle attack. The old entry is kept in the history. |
| D07 | Transfers use a `.part` file and a rename. Size is verified and SHA-256 calculated. | A partial file never looks complete. Replacement is not atomic on servers without `posix-rename`. |
| D08 | No resume. Retrying starts from zero. | Resuming has not been verified across servers. |
| D09 | Symbolic links are not followed when walking folders. | Avoids loops and leaving the chosen tree. |
| D10 | The terminal is xterm.js in WebView2 on a virtual host, with navigation blocked and validated messages. | Isolates terminal content. WPF overlays cannot be drawn over WebView2 or RDP. |
| D11 | Ctrl+C, Ctrl+V and Ctrl+F go to the remote system. Copy, paste and search add Shift. | Follows terminal conventions. |
| D12 | Multi-line pastes show a preview first. | Prevents running commands by accident. |
| D13 | RDP uses the system ActiveX control (`mstscax.dll`) with hand-written COM interop. | Nothing from Microsoft's RDP client is redistributed. |
| D14 | Before asking for the RDP password, Setplecs reads the server certificate over TLS and disconnects. If Windows does not trust it, the SHA-256 of its public key is pinned per space. | With NLA the control does not report the server key. This uses two connections, so an attacker who intercepts only the second one relies on Windows' own warning. |
| D15 | "Connected" is shown only with evidence: an open shell, or `OnLoginComplete` for RDP. | No false "connected" states. |
| D16 | Each connection attempt has an ID and late results are discarded. | A canceled attempt cannot update another session. |
| D17 | Open tabs stay alive while hidden. | Switching tabs never drops a session. Uses more memory. |
| D18 | Tabs are remembered on restart but not reconnected. | No repeated sign-ins or commands. |
| D19 | Secrets live in Windows Credential Manager. | They are not included in backups and must be linked again on another PC. |
| D20 | Backups are a zip with the database and a manifest with SHA-256. Restoring runs in one transaction after an automatic backup. | A damaged backup is rejected without touching the inventory. Restoring replaces everything. |
| D21 | Imports CSV, `.rdp` and a subset of OpenSSH config. | `ProxyJump` and RD Gateway are ignored with a warning. |
| D22 | The scanner is limited to a /20 network and 64 simultaneous probes. | Discovery only: no sign-in and no vulnerability checks. |
| D23 | Diagnostics never sign in. | Conclusions stay within what was observed. |
| D24 | Per-user MSI with a fixed UpgradeCode. | No administrator rights. Deployment tools must assign it to users, not computers. |
| D25 | Sessions are hidden while Windows is locked. | Sessions and transfers continue but accept no input. |
| D26 | Interface in English and Spanish. The English text is the key; Spanish is in `Localization/es.json` and `Resources/Strings.es.xaml`. The first time it follows Windows; changing it in Settings applies on the next start. | Logs are always in English. Production environments are recognized in both languages, so changing the language never turns off the read-only protection. |
| D27 | Folder tree per space, up to 10 levels. | Deleting a folder never deletes its devices. |
| D28 | Operating system per device, detected from the SSH banner or `/etc/os-release`. | A manual choice is never overwritten. Detection can be turned off. |
| D29 | Host metrics over SSH using one fixed read-only command on a separate channel. | Each read may appear in the server's command log. Can be turned off. |
| D30 | Optional vault: AES-256-GCM, PBKDF2-SHA256 with 600,000 iterations, TOTP and a recovery key. | See [SECURITY.md](../SECURITY.md) for its limits. |
| D31 | Split view with up to four panes. Views never change container. | Moving an RDP or WebView2 control would destroy the session. |
| D32 | Folder colors from a fixed palette. | Validated in the store. |
| D33 | Tools live in a tray in the sidebar, and settings are split into sections. | Panels over the content would be hidden by the terminal or RDP. |
| D34 | MSI with classic windows built with WiX 5. A `wixl` version is kept for macOS and Linux. | Both share the UpgradeCode. |
| D35 | Serial connections through System.IO.Ports, 9600 8N1 by default. | Multi-line pastes are sent line by line. No XMODEM. |
| D36 | Database connections with TLS required by default, pinned certificates and read-only mode in production. | At most 1,000 rows per result. Not a full SQL IDE. |
| D37 | Color style: the background changes with the active tab. | Animations follow the Windows setting. |
| D38 | Setup wizard embedded in the MSI (`MsiEmbeddedUI`), written in C++ without dependencies. | It only draws and passes properties, in Spanish or English depending on Windows. Windows Installer does the work. The classic windows remain as a fallback, in English. |
