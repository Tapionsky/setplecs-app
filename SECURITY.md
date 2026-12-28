# Security

## Reporting a vulnerability

Please do not open a public issue. Use **Security > Report a vulnerability** in this repository, if the button is available. Otherwise, open an issue that only asks for a private contact, without any details.

Never include real passwords, customer names or addresses in a report.

Only the latest release receives fixes.

## How Setplecs protects your data

- **Secrets** are stored only in Windows Credential Manager (`Setplecs/cred/<id>`), for the current user. They are never written to SQLite, logs, process arguments, temporary connection files or backups.
- **Server identity comes first.** The SSH host key, or the RDP or database certificate, is verified before the password is requested. A changed identity blocks the connection, and replacing it requires the new fingerprint, checked through another channel.
- **Trust is separate for each space**, so the same private IP address at two customers is never confused.
- **The optional vault** encrypts each secret with AES-256-GCM before it reaches Credential Manager. The data key is wrapped with a key derived from the master password (PBKDF2-SHA256, 600,000 iterations) and with a recovery key. Unlocking needs the password and a TOTP code.
- **The terminal** runs in WebView2 with local resources only. Navigation is blocked and messages are validated.
- **Imports never run commands**: directives such as `ProxyCommand` and `alternate shell` are ignored.
- **No telemetry, and no administrator rights** for installation or daily use.

## Known limits

- The inventory database (names, addresses, user names, notes) is not encrypted.
- Nothing here protects against malware already running as your Windows user.
- The TOTP seed is stored, encrypted, on the same PC. Someone who copies the vault entry can attempt an offline attack on the master password, so choose a long one.
- RDP certificates are checked on a separate connection just before the real one. Windows performs its own check on the second connection.
- Database read-only mode cannot prevent functions with effects outside the transaction, such as `xp_cmdshell`. Use an account with only the permissions it needs.
- The installer and executables are not code-signed. Compare the SHA-256 published with each release.
