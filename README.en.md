# Field DHCP: a portable DHCP server for on-site work without a router

English (this page) · 한국어: [README.md](README.md)

Made and maintained by [Nerdvana Inc.](https://nerdvana.co.kr) · [Product page](https://nerdvana.co.kr/en/field-dhcp/) · MIT License · [Notice](NOTICE.en.md)

When a PC and a device are wired directly, without a router, there is no DHCP server and the device gets no address. This program turns the PC into a temporary DHCP server, shows the address it gave, and checks which services the device has open.

![Field DHCP demo window with fake devices](docs/images/main-en.png)

*Shown in `--demo` mode. All devices are fake.*

- Supported: Windows 10/11 (x64), Linux (x64, arm64; arm64 has not been run yet)
- No separate .NET installation is needed. Unpack the release and use the whole folder.
- UI languages: Korean and English

> **Do not use it on a network that already has a DHCP server.** Running it on an office network or behind a router can give other computers wrong addresses and break their connection. Use it only on a direct cable, or on a test switch where you manage every device.

## When to use it

- You need to reach a DHCP device where there is no router.
- You need to know which address the device got.
- You need to find a device with an unknown static address.
- You need to serve files over TFTP, or give the PC's time, to a directly connected device.

## Getting started

1. Unpack the release and use **the whole folder**: the library files (`.dll`, `.so`) next to the executable are required. You can check the download against the `.sha256` file (`sha256sum -c <file>.sha256`, or `Get-FileHash` in PowerShell).
   - We recommend a folder that only administrators can write to (for example `Program Files` on Windows or `/opt` on Linux). In a folder other programs can write to, such as Downloads, a replaced file could end up running with administrator rights.
2. Run it.
   - Windows: `FieldDhcp.exe`. It is not code-signed, so SmartScreen may warn you.
   - Linux: `./FieldDhcp`
3. Connect the device and select the adapter. Wired adapters are listed first.
4. If the adapter has no static address, `192.168.100.1/24` is proposed for the PC (the next free subnet if it overlaps another adapter). You can change it.
5. Press Start and approve the permission request (UAC on Windows, pkexec on Linux).
6. Power on the device. When it gets an address, a card and a notification appear. Click the address to copy it.
7. Press Stop when done. The program undoes what it changed.

Opening the program does not start DHCP. `FieldDhcp --demo` shows the window with fake devices and does not use the network.

## Screens

All screens are from `--demo` mode. The devices and addresses are fake.

<table>
<tr>
<td width="50%" valign="top"><img src="docs/images/start-en.png" alt="Window before starting"><br><b>Before starting</b>: select adapters, set the PC address and press Start. You can select more than one.</td>
<td width="50%" valign="top"><img src="docs/images/multi-en.png" alt="Window running on two adapters"><br><b>Several adapters</b>: each adapter serves its own subnet, and each card shows the adapter name.</td>
</tr>
<tr>
<td width="50%" valign="top"><img src="docs/images/static-found-en.png" alt="Window with static IP devices found"><br><b>Finding static IP devices</b>: devices found this way are marked "Static IP".</td>
<td width="50%" valign="top"><img src="docs/images/static-connected-en.png" alt="Window connected to a static IP device in another subnet"><br><b>Reaching another subnet</b>: Connect adds a temporary address in that subnet to the PC.</td>
</tr>
<tr>
<td width="50%" valign="top"><img src="docs/images/tftp-en.png" alt="TFTP transfer list"><br><b>TFTP server</b>: progress, speed and the reason for a failure are listed at the bottom.</td>
<td width="50%" valign="top"><img src="docs/images/time-en.png" alt="Window with the time server on"><br><b>Time server</b>: each card shows when the device last asked for the time.</td>
</tr>
<tr>
<td width="50%" valign="top"><img src="docs/images/advice-en.png" alt="Connection advice"><br><b>Connection advice</b>: if a device gets no address, the window says what to check.</td>
<td width="50%" valign="top"><img src="docs/images/notice-en.png" alt="Notification pop-ups"><br><b>Notifications</b>: shown at the bottom right when a device gets an address or the server has a problem.</td>
</tr>
<tr>
<td width="50%" valign="top"><img src="docs/images/ping-en.png" alt="Ping window"><br><b>Ping</b>: response times and loss for one device.</td>
<td width="50%" valign="top"><img src="docs/images/settings-en.png" alt="Upper part of the Settings window"><br><b>Settings</b>: address pool, lease time, time server and TFTP folder (upper part of the window).</td>
</tr>
</table>

## Features

| Feature | Description |
|---|---|
| DHCP | Default pool `.100`–`.200`, lease 1 hour. Records are kept so that a device gets the same address next time. Gateway and DNS are sent only if enabled in Settings |
| Several adapters | One server per adapter, each on its own subnet (16 at most). Traffic is not forwarded between adapters. If two adapters appear to be on the same network, the second one is not started |
| Reservations | A fixed address per MAC, from the card menu or Settings |
| Port scan | Common TCP ports are checked 2, 10, 30 and 90 s after assignment. A full scan (1–65535) runs only when you press the button on a card. No login is attempted |
| Open a service | HTTP/HTTPS in the browser, SSH/Telnet in a terminal (Windows Terminal, `ssh`, PuTTY, `telnet` and others, or a program you choose). Passwords are not stored |
| Ping | A ping window per device |
| Find static IP devices | Listens for ARP while the server runs. On request it adds a temporary address in common /24 subnets one at a time and probes them. Connect adds a temporary address in a device's subnet to the PC. The device is not changed |
| Connection advice | No link, no DHCP request, offer not accepted, pool full, flapping link, slow link |
| CSV | Saves the devices seen in this run as UTF-8 with BOM |
| TFTP server | Off by default. Serves one chosen folder. Uploads (device to PC) must be enabled separately and never overwrite files. 512 MB per file, 8 transfers at once. Can announce a boot file name over DHCP. No encryption or authentication |
| Time server (NTP) | Off by default. Answers with the PC's current time and announces the PC with DHCP option 42. The accuracy of the PC clock is not guaranteed |
| Notifications | A pop-up and a sound (can be turned off) for new devices |

Static device search, TFTP and NTP work only while the server runs, and only on the selected adapters.

## What changes on the PC, and when it is undone

| Target | Change | Undone |
|---|---|---|
| IP (Windows) | If the adapter has no static address, a temporary address is added and the existing settings stay. A static address is used as is | Stop, exit |
| IP (Linux) | For an adapter managed by NetworkManager, a temporary connection profile is used. Otherwise the address is added with `ip` | Stop, exit (the temporary profile is deleted and the previous one reactivated) |
| Temporary addresses of the static search | One per scanned subnet, and one per subnet of a connected device | Search addresses after that subnet is scanned, connect addresses on Stop |
| Windows Firewall | Inbound rules limited to this program and the server address: DHCP (UDP 67), UDP 68 while looking for other servers, and TFTP (69) and NTP (123) when enabled | Stop, exit |
| Linux firewall | Not changed. If ufw or firewalld is active, the commands to allow traffic are shown | - |
| Windows Time service (W32Time) | Only with the time server on: stopped while the server runs, because it holds UDP 123. Its start type is not changed. The PC clock is not synchronized meanwhile | Stop, exit. It is not started if it was stopped before |

The original state is written to a restore file before anything changes.

- Windows: `%ProgramData%\FieldDhcp\restore.json`
- Linux: `/var/lib/field-dhcp/restore.json`

If the window program ends, the privileged process restores on its own. If that process was also killed, or the PC lost power, the next run offers to restore. Restoring at logoff or shutdown is not guaranteed. If the restore file is damaged, the server refuses to start: check and reset the adapter settings yourself, then delete the file.

## Why administrator/root rights are needed

They are needed to receive on UDP 67, add and remove addresses, manage Windows Firewall rules, receive ARP frames, and stop and start the Windows Time service. The window runs as a normal user and starts a second copy of the same executable for the privileged work when you press Start. That process accepts only a fixed set of commands. Port scans, terminals and TFTP file access run in the normal process. If you refuse the request, nothing is changed.

Because the program runs with elevated rights, mind where you keep its folder (step 1 of Getting started).

## Linux requirements

- x64 or arm64 with an X11 or XWayland desktop
- `pkexec` (polkit) to raise privileges
- `ip` (iproute2)
- `nmcli`: used for adapters managed by NetworkManager, if present
- The system libraries used by .NET and Avalonia (glibc, libicu, fontconfig, X11 libraries)
- A Korean font (for example `fonts-noto-cjk`) if Korean text shows as boxes
- For the notification sound, one of `pw-play`, `paplay`, `aplay`

The tray icon may not appear on some desktops. Running the program again brings the existing window to the front.

## Tested on real hardware

As of 2026-12-25. The hardware tests used builds from before the rename (Simple DHCP).

- Checked on Windows 11 with an early version of the command line test tool (`tools/DhcpCli`): adding and removing the temporary address, giving an address to one Raspberry Pi, the SSH port check, the DHCP firewall rule, refusing to start when another DHCP server is present, staying up across a link drop, and restoring after the window-side process was killed. [Records, in Korean](docs/2026-12-25/)
- The published executables were run with `--demo` screen capture on Windows 11 and on WSL2 (Ubuntu 22.04). That WSL had no Korean font, so Korean text showed as boxes.
- Checked on Windows 11 with the graphical program and one Raspberry Pi: starting, giving an address and showing the notice, the SSH port check, lease renewal, stopping, restoring after its processes were killed, finding and connecting to a static IP device, TFTP in both directions, the time server, and recovery after a 5-second link drop. [Records, in Korean](docs/2026-12-25/)
- Checked on a virtual LAN inside WSL2 with the test tool and real DHCP clients: granting, renewing and releasing a lease, a device reboot, restoring after a stop and after a forced kill, and refusing to start when another DHCP server is present. [Records, in Korean](docs/2026-12-25/)
- Not yet checked: the rest of the graphical program, two adapters, an actual network boot, opening terminals, and **anything on a real Linux machine**. These are covered only by automated tests (fake adapters and servers, loopback) and the demo screens.

## Known limitations

- IPv4 only. No internet sharing (NAT), DHCP relay, UDP port scan, macOS or RADIUS.
- Only devices on the same LAN segment.
- When a device renews an address it already uses, the server does not check whether another device uses the same address.
- The static search cannot find a device that sends nothing and is outside the scanned subnets. A /24 mask is assumed.
- ARP listening on Windows uses the Packet Monitor API. Where it is missing, only listening does not work.
- The server does not start if another adapter (including virtual ones) uses the same subnet.
- An adapter started without a link is not rechecked if it is later plugged into the same network as another.
- TFTP serves only devices that got their IP from this program and static IP devices found in the server's subnet. Any other device in that subnet is shown once as refused in the transfer list; requests from other subnets are ignored without a message.
- Broadcast and multicast NTP are not supported.
- A device that blocks ICMP can show 100% ping loss.

## Data

Aliases, device records, reservations and settings are stored only in `data.json` on your PC. See [NOTICE.en.md](NOTICE.en.md). There is no telemetry or update check.

## Building and testing

The .NET 10 SDK is required.

```bash
dotnet build SimpleDhcp.slnx -c Release
dotnet test SimpleDhcp.slnx
dotnet run --project src/SimpleDhcp.App -- --demo
```

The automated tests do not change the PC's addresses, firewall or services.

To build release packages (Git Bash on Windows, or bash on Linux):

```bash
bash packaging/make_release.sh 0.1.0 win-x64
bash packaging/make_release.sh 0.1.0 linux-x64
bash packaging/make_release.sh 0.1.0 linux-arm64
```

The archive and its `.sha256` are written to `dist/`. The script stops if the output already exists; add `--force` to rebuild it. A Linux archive built on Windows has the execute bit on every file.

## Third-party components

This program is released under the [MIT License](LICENSE). Components included in the packages and their licenses are listed in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
