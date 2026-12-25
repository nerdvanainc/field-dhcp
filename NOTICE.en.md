# Simple DHCP Notice

English (this page) · 한국어: [NOTICE.md](NOTICE.md)

Made and maintained by: © 2026 Nerdvana Inc., https://nerdvana.co.kr

## No warranty

This software is provided as is, without warranty of any kind. The copyright holder is not liable for damages arising from its use.

## Network use and your responsibility

This program acts as a DHCP server and temporarily changes the PC's IP settings, Windows Firewall rules and the Windows Time service. It sends port checks and ARP requests to devices. Do not use it on a network that already has a DHCP server, and use it only on networks you manage or have permission to use. That judgment and responsibility are yours.

## Data

- Aliases, device records (MAC, IP, host name, times), reservations and settings are stored only in `data.json` in the folder below. The error log `crash.log` is in the same folder.
  - Windows: `%APPDATA%\SimpleDhcp`
  - Linux: `~/.config/SimpleDhcp`
- The restore file used to undo PC changes is in `%ProgramData%\SimpleDhcp` (Windows) or `/var/lib/simple-dhcp` (Linux). It contains adapter identifiers and the added addresses.
- These files and any CSV you save describe your devices. Keep that in mind before sending them to anyone.
- There is no telemetry, automatic update check or error reporting. The company website link opens only when you click it.

## Vendor names and trademarks

Vendor names come from the MAC address registries published by IEEE and are shown only to describe devices. This software is not affiliated with, sponsored by or endorsed by IEEE or any company shown. All names and trademarks belong to their owners.

## Third-party components

This program is released under the [MIT License](LICENSE). Components included in the packages and their licenses are listed in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
