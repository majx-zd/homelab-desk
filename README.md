# Homelab Desk

A native desktop dashboard for your **homelab and Proxmox VE**, built with .NET 8 and Avalonia (WPF-style XAML + MVVM).
It shows your Proxmox cluster, NAS, router, Tailscale tailnet, servers and services at a glance, with a built-in VNC console, SSH and Remote Desktop.

*Formerly "Proxmox Desk". Settings from the old version are picked up automatically on first start.*

![overview](docs/overview.png)

## Features

- **Live overview.** You get a Datacenter → Nodes → VMs / containers / storage tree that refreshes every 3 seconds. It shows CPU, RAM, disk and network usage with live graphs.
- **Overview tab with configurable tiles** for the datacenter or a single node. Tiles: CPU (history, per node or CPU model/load), Memory (per node or RAM/swap), Storage (every storage, fullest first), Network (live traffic, busiest guests), Guests, Nodes, Top CPU, Top memory, Load & health, Tasks, Cluster info, and the hardware tiles below. Under *Customize tiles* you can show/hide each tile, make it wide, and reorder. The layout is saved.
- **Hardware monitor tiles.** *Temperatures* shows CPU, GPU, disk and board temperatures, CPU clock (average and peak) and fan speeds, with a CPU temperature graph. *Hardware* lists the CPU model, sockets/cores, kernel, boot mode (UEFI / Secure Boot) and the PCI devices (GPU, network, storage controllers). *Disks* lists every physical disk with model, size, type, SMART health, temperature, wear and power-on hours, and turns red when a disk fails SMART. Temperatures and clocks come from node_exporter on each node (`apt install prometheus-node-exporter`, port 9100); everything else comes from the Proxmox API.
- **Free tile layout.** Drag Overview tiles anywhere; they snap to a grid and the layout is saved. *Lock* the layout to stop accidental moves, or *Auto-arrange* to tidy up.
- **Port box with suggestions** when adding a service: the usual port for the type is filled in (Synology 5001, Jellyfin 8096, MikroTik 80, windows_exporter 9182 …) and you can change it.
- **Three tabs:** *Overview* shows a live tile for every homelab service. *Homelab* has a detail page for each service: everything it reports, a large graph and its actions. *Proxmox* is the cluster view with the VNC console. Click a tile on the Overview to open its detail page.
- **Homelab services.** Monitor everything else on your network next to Proxmox. Click *+ Add service* and pick a type:
  - **Proxmox VE**: nodes with CPU and RAM, running VMs and containers (busiest first) and every storage, with warnings for offline nodes and full storage. Leave user and password empty to use the Proxmox tab's login, or enter `root@pam` and a password, or an API token (`root@pam!desk` + secret; use a token if the account has 2FA).
  - **Synology NAS** (DSM API): CPU, RAM, network, temperature, uptime, every volume and every disk with temperature and SMART status. Admin accounts with 2-step verification work too: type the current code once in *2-step code* and Homelab Desk is remembered as a trusted device.
  - **Jellyfin**: active streams (who, what, direct play or transcode, paused), sessions and library counts. Needs an API key from *Dashboard › API Keys*.
  - **MikroTik router** (RouterOS 7 REST API, or the classic API on port 8728 for RouterOS 6): internet (WAN) throughput and packets per second, LAN traffic, every port with link speed, live traffic and VLAN (untagged / tagged), a VLAN list with member ports, DHCP clients, CPU, RAM, temperature, voltage and uptime. The WAN interface is found from the default route, or set it yourself.
  - **Tailscale**: reads the Tailscale client on this PC (`tailscale status`) for every device: online or offline, direct or relayed through DERP, traffic, exit nodes. With an API access token it also reads the whole account through the Tailscale API: all devices and users, key expiry and available updates. The detail page filters by All, Online, Offline, Relayed or Direct, has a search box, and lets you click a device name to *Ping* it (`tailscale ping`, which shows whether the path is direct or through a DERP relay and the latency) or copy its IP or DNS name.
  - **Windows server (user + password)**: CPU, RAM, disks, network and uptime over WMI (WinRM, falling back to DCOM). Nothing to install on the server. Only works when Homelab Desk runs on Windows.
  - **Remote Desktop**: Windows server tiles get a *Remote Desktop* button. On Windows it saves the tile's user and password in Windows Credential Manager (`TERMSRV/host`) and opens the built-in Remote Desktop client (mstsc) already signed in. On Linux it starts xfreerdp. The RDP port can be changed per tile, and it opens full screen at your screen resolution, or (untick *Full screen*) in a maximized window you can resize.
  - **Windows / Linux server**: CPU, RAM, disks, network and uptime from [windows_exporter](https://github.com/prometheus-community/windows_exporter) (port 9182) or node_exporter (port 9100). If no exporter answers and you filled in the Windows user and password, it reads the same numbers over WMI instead.
  - **Website / HTTP**: status code, response time, optional keyword and TLS certificate expiry.
  - **Ping** and **TCP port** checks.

  Each service gets a live tile with an UP / WARNING / DOWN badge. **Hover over the badge** to see what's wrong, for example which volume is full or why a login failed. **Click it** for a live status window with the current problems, a status history (every change with time and reason), check statistics (availability, check time, last outage) and every value the service reports. Each tile also has a graph, availability and a "since" time. **Drag a tile to move it.** *⚙ Customize* (also on right-click) sets the tile size (small, normal, wide, extra wide), whether the headline, details, usage bar, graph (normal or tall) and footer are shown, and which sections appear (e.g. Volumes, Drives, Disks, Streams) and in what order. Changes preview live and are saved. The *Test* button in the dialog checks the settings before saving. Tailscale host names and IPs work like any other host.
- **Vector icons** for the datacenter, nodes, VMs, containers, templates and storage, with a status dot.
- **Datacenter and node dashboards.** These show totals, nodes online, guests running, a guest table and storage usage. Node pages also show the CPU model, kernel, PVE version, load average and swap.
- **Detailed Summary for VMs, containers and nodes.** Live CPU, memory, disk, network speed and disk read/write speed (with totals since boot), a host card with the node's CPU temperature and clock, and *Last hour* charts from Proxmox's history (CPU, memory, network, disk I/O; for nodes CPU + IO delay and load). With the QEMU guest agent it also shows the guest OS and every filesystem with its usage.
- **Power controls for VMs and LXC containers.** You can start, shut down, reboot, stop, reset (VM), pause and resume. Risky actions ask you to confirm first.
- **Node shell.** The *Shell* button opens a root shell on the node inside the app, like *Shell* in the Proxmox web UI (uses `vncshell`).
- **SSH.** The *⌨ SSH* button on nodes, containers and VMs opens an SSH session in Windows Terminal (or cmd), using the OpenSSH client built into Windows 10/11. The address is filled in for you: a node's IP from the cluster, a container's IP, or a VM's IP from the QEMU guest agent. You can change the user, host and port before connecting.
- **Node controls.** You can reboot or shut down a node, with a confirmation step.
- **Snapshots.** You can list snapshots, take one (optionally including RAM for running VMs), roll back and delete.
- **Configuration view.** It shows the full VM or CT config (disks, NICs, CPU, memory, boot order, etc.).
- **Integrated VNC console.** A native RFB client talks to Proxmox's `vncproxy` / `vncwebsocket`. There's no noVNC or WebView, and it works with both login types.
  - Keyboard and mouse input and full screen (F11 to exit).
  - **Resolution picker** for VMs: let the guest decide, *Match this window*, *Match my screen*, or a fixed size (720p to 4K, 16:10, ultrawide 21:9 / 32:9, portrait). Full screen switches the guest to your monitor's resolution and switches back when you leave. View mode: *Fit (keep shape)*, *Stretch* or *Actual size*. Needs Display = *VirtIO-GPU* (or QXL) on the VM, which you can pick in *Create VM* or *Hardware*; the guest must allow resizing (Windows with the VirtIO/QXL driver, or a Linux desktop).
  - Ctrl+Alt+Del and other key combos, Ctrl+Alt+F1…F7.
  - *Type clipboard* sends your clipboard text as keystrokes, which is handy for passwords at a login prompt.
  - Pick the encoding: *Auto* (Tight with JPEG, smallest over slow links), *Lossless* (ZRLE, sharp text) or *Raw* (fast LAN).
- **Terminal with copy and paste.** Containers and node shells open a text terminal by default (Proxmox `termproxy`, like xterm.js in the web UI). Select text to copy, right-click or Ctrl+Shift+V to paste; mouse wheel and Shift+PageUp scroll back. Switch to *Graphical (VNC)* if you need it.
- **Create guests.** *Create VM* (ISO, UEFI + TPM for Windows 11, VirtIO disk and NIC, guest agent) and *Create CT* (template, password or SSH key, DHCP or static IP, unprivileged, nesting) from the datacenter or a node.
- **Clone, migrate, back up, restore, delete.** Clone a guest or a template (linked or full), migrate it to another node (live for running VMs), run a backup now, restore any backup to a new or existing ID, and delete a guest with its disks. The *Backups* tab lists a guest's backups.
- **Edit hardware.** Name, cores, sockets, CPU type, memory and ballooning, swap, start at boot, guest agent, display (VirtIO-GPU, QXL, standard VGA, serial), CD/DVD ISO, network bridge, grow disks and add a disk or mount point.
- **Firewall.** Datacenter, node and guest firewall: turn it on or off, default policies, and add, edit, enable, reorder and delete rules (macros and security groups included).
- **HA.** Quorum and manager status, HA resources with their state, add/edit/remove them, set started or stopped and move a guest to another node.
- **Replication.** Jobs with last/next sync and errors; add, edit, run now, view the log and delete.
- **Ceph.** Health and warnings, usage and IO, OSDs (mark in/out), pools, monitors and the *noout* maintenance flag.
- **Recent cluster tasks.** Shows the 50 most recent tasks with status. Double-click a task to see its log.
- **Login.** Use username + password (with TOTP 2FA) or an **API token**. Saved connection profiles keep secrets encrypted with DPAPI on Windows.
- **Self-signed certificates.** The first time you connect you see the server's SHA-256 fingerprint and can trust it. It's pinned per profile, and the app never blindly accepts any certificate.

## Run it

**Windows:** download `HomelabDesk.exe` (self-contained, no .NET install needed) and run it.

**From source** (Windows, Linux or macOS, needs the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)):

```bash
dotnet run --project src/HomelabDesk
```

**Build a single-file Windows exe:**

```bash
dotnet publish src/HomelabDesk -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish/win-x64
```

Visual Studio 2022 / Rider: open `HomelabDesk.sln` and press F5.

## Logging in

| Method | What to enter |
|---|---|
| Username + password | user `root`, realm `pam` (or `pve` for Proxmox users), password, plus the 2FA code if enabled |
| API token | Token ID like `root@pam!desk` and the secret UUID |

To create an API token, go to *Datacenter › Permissions › API Tokens › Add*. If you leave **Privilege Separation** on, also give the token a role under *Permissions*:
`PVEAuditor` is enough for viewing. `PVEVMAdmin` (or `Administrator`) is needed for power actions, snapshots and the console.

If the console fails with an API token on an older PVE version, use username + password instead.

## Project layout

```
src/HomelabDesk/
  Api/            ProxmoxClient (REST, auth, cert pinning) + models
  Vnc/            RfbClient (RFB 3.8: Raw, CopyRect, Tight, ZRLE), DES for VNC auth, WebSocket stream, X11 keysyms
  Terminal/       VtScreen (xterm emulator), TermSession (termproxy), TerminalView
  Controls/       VncView (framebuffer + input), SparkChart (live graphs)
  ViewModels/     MainViewModel, ResourceViewModel, LoginViewModel (CommunityToolkit.Mvvm)
  Views/          MainWindow, LoginWindow, Dialogs
  Services/       Connection profiles / settings (%APPDATA%\HomelabDesk\settings.json)
tools/mock-pve/   Fake Proxmox API + VNC server for development
```

## Developing without a Proxmox server

`tools/mock-pve/mock_pve.py` emulates the API endpoints the app uses, with 2 nodes, 6 guests and storage. It also runs a small VNC server that draws a test pattern in whichever encoding the app asks for (Raw, ZRLE or Tight), a fake termproxy shell, in-memory firewall, HA, replication and Ceph data, RRD history, disks with SMART (one failing), PCI devices, a guest agent on VM 100, VNC resizing (not on VM 102) and a fake node_exporter on port 9100 for temperatures:

```bash
pip install aiohttp pycryptodome
python3 tools/mock-pve/mock_pve.py      # https://localhost:8006
```

For the Tailscale tile without Tailscale, set `PROXMOXDESK_TAILSCALE=tools/mock-pve/fake-tailscale`, set the tile's API server to `https://localhost:8006` and use the token `tskey-api-mock`. The MikroTik mock uses `monitor` / `mt-pass`, by REST on 8006 or the API on 8728.

Log in with `root` / `secret` (realm `pam`), or the token `root@pam!desk` / `11111111-2222-3333-4444-555555555555`.

## Not done yet / ideas

- SDN, storage management and user/permission editing.
- Ceph install and OSD/pool creation (use the web UI for now).

## Releases

Every time the `<Version>` in `src/HomelabDesk/HomelabDesk.csproj` changes on `main`, the *Release* GitHub Action builds `HomelabDesk.exe` and publishes it as a release (tag `vX.Y.Z`) with the Windows zip attached.
