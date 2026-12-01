#!/usr/bin/env python3
"""
Fake Proxmox VE API server for developing/testing Proxmox Desk without a real cluster.

  pip install aiohttp pycryptodome
  python3 mock_pve.py            # https://localhost:8006, self-signed cert
  login: root / secret (realm pam)   or token  root@pam!desk / 11111111-2222-3333-4444-555555555555
  Homelab tab: Synology https://localhost:8006 (monitor / nas-pass), Jellyfin https://localhost:8006 (API key jf-key),
               windows_exporter https://localhost:8006/metrics  (tick "Allow self-signed certificate")

Implements the subset of the API the app uses, plus a small VNC (RFB 3.8) server on the
vncwebsocket endpoint that draws a test pattern and echoes mouse clicks / typed keys.
"""
import asyncio, json, os, random, ssl, struct, subprocess, time, urllib.parse
from aiohttp import web, WSMsgType
from Crypto.Cipher import DES

HERE = os.path.dirname(os.path.abspath(__file__))
PASSWORD = "secret"
TOKEN = "PVEAPIToken=root@pam!desk=11111111-2222-3333-4444-555555555555"
TICKET = "PVE:root@pam:65F00000::mockticket"
CSRF = "65F00000:mockcsrf"
VNC_TICKET = "PVEVNC:65F00000::mockvncticket"
START = time.time()

nodes = {
    "pve1": dict(maxcpu=16, maxmem=64 * 2**30, maxdisk=100 * 2**30, status="online"),
    "pve2": dict(maxcpu=8, maxmem=32 * 2**30, maxdisk=100 * 2**30, status="online"),
}
guests = {
    100: dict(type="qemu", node="pve1", name="web01", status="running", maxcpu=4, maxmem=8 * 2**30, maxdisk=64 * 2**30, tags="prod;web"),
    101: dict(type="qemu", node="pve1", name="db01", status="running", maxcpu=8, maxmem=16 * 2**30, maxdisk=256 * 2**30, tags="prod;db"),
    102: dict(type="qemu", node="pve1", name="win11-test", status="stopped", maxcpu=4, maxmem=8 * 2**30, maxdisk=80 * 2**30),
    200: dict(type="lxc", node="pve2", name="pihole", status="running", maxcpu=1, maxmem=512 * 2**20, maxdisk=8 * 2**30),
    201: dict(type="lxc", node="pve2", name="nginx-proxy", status="running", maxcpu=2, maxmem=1 * 2**30, maxdisk=8 * 2**30),
    9000: dict(type="qemu", node="pve2", name="debian12-template", status="stopped", maxcpu=2, maxmem=2 * 2**30, maxdisk=32 * 2**30, template=1),
}
for g in guests.values():
    g.setdefault("netin", 0); g.setdefault("netout", 0); g.setdefault("started", time.time() - random.randint(3600, 900000))
snapshots = {100: [dict(name="before-upgrade", description="pre apt upgrade", snaptime=int(time.time()) - 86400 * 3, vmstate=0)]}
tasks = []


def add_task(node, ttype, vid, status="OK", log=None):
    now = int(time.time())
    upid = f"UPID:{node}:{random.randint(0x1000, 0xffff):08X}:{random.randint(0, 0xffffff):08X}:{now:08X}:{ttype}:{vid}:root@pam:"
    tasks.insert(0, dict(upid=upid, node=node, type=ttype, id=str(vid), user="root@pam", starttime=now,
                         endtime=now + 1, status=status, log=log or [f"starting {ttype} {vid}", "TASK OK"]))
    return upid


def ok(data):
    return web.json_response({"data": data})


@web.middleware
async def auth_mw(request, handler):
    path = request.path
    if path.endswith("/access/ticket") or not path.startswith("/api2/json"):
        return await handler(request)
    authz = request.headers.get("Authorization", "")
    cookie = urllib.parse.unquote(request.cookies.get("PVEAuthCookie", ""))
    if authz == TOKEN:
        return await handler(request)
    if cookie == TICKET:
        if request.method != "GET" and request.headers.get("CSRFPreventionToken") != CSRF:
            return web.json_response({"data": None}, status=401, reason="invalid csrf token")
        return await handler(request)
    return web.json_response({"data": None}, status=401, reason="authentication failure")


async def version(_):
    return ok({"version": "8.3.2", "release": "8.3", "repoid": "mock"})


async def cluster_status(_):
    return ok([{"type": "cluster", "name": "homelab", "nodes": 2},
               {"type": "node", "name": "pve1", "ip": "192.168.1.11", "online": 1, "local": 1},
               {"type": "node", "name": "pve2", "ip": "192.168.1.12", "online": 1}])


async def lxc_interfaces(request):
    vid = int(request.match_info["vmid"])
    return ok([{"name": "lo", "inet": "127.0.0.1/8"}, {"name": "eth0", "inet": f"192.168.1.{vid % 250}/24", "hwaddr": "bc:24:11:00:00:01"}])


async def qemu_agent_ifaces(request):
    vid = int(request.match_info["vmid"])
    if vid != 100:
        return web.json_response({"data": None}, status=500, reason="QEMU guest agent is not running")
    return ok({"result": [{"name": "lo", "ip-addresses": [{"ip-address": "127.0.0.1", "ip-address-type": "ipv4"}]},
                          {"name": "ens18", "ip-addresses": [{"ip-address": "192.168.1.100", "ip-address-type": "ipv4"}]}]})


async def ticket(request):
    form = await request.post()
    if form.get("username") == "root@pam" and form.get("password") == PASSWORD:
        return ok({"ticket": TICKET, "CSRFPreventionToken": CSRF, "username": "root@pam"})
    return web.json_response({"data": None}, status=401, reason="authentication failure")


def wobble(base, spread):
    return max(0.0, min(1.0, base + random.uniform(-spread, spread)))


async def resources(_):
    out = []
    for n, d in nodes.items():
        out.append(dict(id=f"node/{n}", type="node", node=n, status=d["status"], cpu=wobble(0.18, 0.08), maxcpu=d["maxcpu"],
                        mem=int(d["maxmem"] * wobble(0.45, 0.03)), maxmem=d["maxmem"], disk=int(d["maxdisk"] * 0.31),
                        maxdisk=d["maxdisk"], uptime=int(time.time() - START + 1234567)))
    for vid, g in guests.items():
        running = g["status"] == "running"
        if running:
            g["netin"] += random.randint(20_000, 2_000_000); g["netout"] += random.randint(5_000, 600_000)
        out.append(dict(id=f"{g['type']}/{vid}", type=g["type"], vmid=vid, node=g["node"], name=g["name"], status=g["status"],
                        cpu=wobble(0.25, 0.2) if running else 0, maxcpu=g["maxcpu"],
                        mem=int(g["maxmem"] * wobble(0.55, 0.05)) if running else 0, maxmem=g["maxmem"],
                        disk=0 if g["type"] == "qemu" else int(g["maxdisk"] * 0.4), maxdisk=g["maxdisk"],
                        netin=g["netin"], netout=g["netout"], uptime=int(time.time() - g["started"]) if running else 0,
                        template=g.get("template", 0), tags=g.get("tags")))
    for n in nodes:
        out.append(dict(id=f"storage/{n}/local", type="storage", node=n, storage="local", status="available", plugintype="dir",
                        content="iso,vztmpl,backup", disk=40 * 2**30, maxdisk=100 * 2**30, shared=0))
        out.append(dict(id=f"storage/{n}/local-lvm", type="storage", node=n, storage="local-lvm", status="available",
                        plugintype="lvmthin", content="images,rootdir", disk=310 * 2**30, maxdisk=800 * 2**30, shared=0))
        out.append(dict(id=f"storage/{n}/nas-backup", type="storage", node=n, storage="nas-backup", status="available",
                        plugintype="nfs", content="backup", disk=2900 * 2**30, maxdisk=4000 * 2**30, shared=1))
    return ok(out)


async def cluster_tasks(_):
    return ok([{k: v for k, v in t.items() if k != "log"} for t in tasks[:50]])


async def node_status(request):
    n = request.match_info["node"]; d = nodes[n]
    return ok(dict(pveversion="pve-manager/8.3.2/mock", kversion="Linux 6.8.12-5-pve", uptime=1234567,
                   cpuinfo=dict(model="AMD Ryzen 9 7950X 16-Core Processor", cpus=d["maxcpu"], sockets=1, cores=d["maxcpu"]),
                   loadavg=["0.42", "0.51", "0.48"], memory=dict(total=d["maxmem"], used=d["maxmem"] // 2, free=d["maxmem"] // 2),
                   swap=dict(total=8 * 2**30, used=0, free=8 * 2**30), rootfs=dict(total=d["maxdisk"], used=d["maxdisk"] // 3, free=0)))


async def task_log(request):
    upid = urllib.parse.unquote(request.match_info["upid"])
    t = next((t for t in tasks if t["upid"] == upid), None)
    return ok([dict(n=i + 1, t=l) for i, l in enumerate(t["log"] if t else ["no such task"])])


async def guest_action(request):
    vid = int(request.match_info["vmid"]); action = request.match_info["action"]; g = guests[vid]
    new = {"start": "running", "stop": "stopped", "shutdown": "stopped", "reboot": "running", "reset": "running",
           "suspend": "running", "resume": "running"}[action]
    if action == "start": g["started"] = time.time()
    g["status"] = new
    return ok(add_task(g["node"], {"start": "qmstart", "stop": "qmstop", "shutdown": "qmshutdown", "reboot": "qmreboot"}.get(action, "qm" + action), vid))


async def node_action(request):
    form = await request.post()
    return ok(add_task(request.match_info["node"], "src" + form.get("command", "?"), ""))


async def config(request):
    vid = int(request.match_info["vmid"]); g = guests[vid]
    if g["type"] == "lxc":
        return ok(dict(hostname=g["name"], cores=g["maxcpu"], memory=g["maxmem"] // 2**20, swap=512, ostype="debian",
                       rootfs="local-lvm:vm-%d-disk-0,size=8G" % vid, net0="name=eth0,bridge=vmbr0,ip=dhcp,type=veth",
                       arch="amd64", unprivileged=1, digest="x"))
    return ok(dict(name=g["name"], cores=g["maxcpu"], sockets=1, memory=g["maxmem"] // 2**20, ostype="l26", bios="ovmf",
                   machine="q35", scsihw="virtio-scsi-single", scsi0="local-lvm:vm-%d-disk-0,iothread=1,size=64G" % vid,
                   net0="virtio=BC:24:11:AA:BB:%02X,bridge=vmbr0,firewall=1" % (vid % 256), boot="order=scsi0;ide2",
                   agent="1", onboot=1, digest="x"))


async def snap_list(request):
    vid = int(request.match_info["vmid"])
    items = list(snapshots.get(vid, []))
    items.append(dict(name="current", description="You are here!", parent=items[-1]["name"] if items else None))
    return ok(items)


async def snap_create(request):
    vid = int(request.match_info["vmid"]); form = await request.post()
    snapshots.setdefault(vid, []).append(dict(name=form["snapname"], description=form.get("description", ""),
                                              snaptime=int(time.time()), vmstate=int(form.get("vmstate", 0))))
    return ok(add_task(guests[vid]["node"], "qmsnapshot", vid))


async def snap_rollback(request):
    vid = int(request.match_info["vmid"])
    return ok(add_task(guests[vid]["node"], "qmrollback", vid))


async def snap_delete(request):
    vid = int(request.match_info["vmid"]); name = request.match_info["snap"]
    snapshots[vid] = [s for s in snapshots.get(vid, []) if s["name"] != name]
    return ok(add_task(guests[vid]["node"], "qmdelsnapshot", vid))


async def vncproxy(request):
    vid = int(request.match_info["vmid"])
    return ok(dict(port="5900", ticket=VNC_TICKET, user="root@pam", cert="", upid=add_task(guests[vid]["node"], "vncproxy", vid)))


# ---------------------------------------------------------------- fake VNC server

class WsReader:
    def __init__(self, ws): self.ws, self.buf = ws, b""
    async def read(self, n):
        while len(self.buf) < n:
            msg = await self.ws.receive()
            if msg.type != WSMsgType.BINARY: raise ConnectionError("ws closed")
            self.buf += msg.data
        out, self.buf = self.buf[:n], self.buf[n:]
        return out


def vnc_key(password):
    k = password.encode("latin1")[:8].ljust(8, b"\0")
    return bytes(int(f"{b:08b}"[::-1], 2) for b in k)


W, H = 1024, 768


def pixel(r, g, b): return bytes((b, g, r, 0))


def rect(x, y, w, h, color):
    return struct.pack(">HHHHi", x, y, w, h, 0) + color * (w * h)


async def vncshell(request):
    return ok(dict(port="5901", ticket=VNC_TICKET, user="root@pam", cert="", upid=add_task(request.match_info["node"], "vncshell", "")))


async def vncwebsocket(request):
    vid = int(request.match_info.get("vmid", 0))
    if request.query.get("vncticket") != VNC_TICKET:
        return web.Response(status=401, reason="bad vncticket")
    ws = web.WebSocketResponse(protocols=("binary",))
    await ws.prepare(request)
    rd = WsReader(ws)
    send = lambda b: ws.send_bytes(b)
    try:
        await send(b"RFB 003.008\n"); await rd.read(12)
        await send(bytes([1, 2]))                       # one security type: VNC auth
        assert (await rd.read(1))[0] == 2
        challenge = os.urandom(16); await send(challenge)
        resp = await rd.read(16)
        expected = DES.new(vnc_key(VNC_TICKET), DES.MODE_ECB).encrypt(challenge)
        if resp != expected:
            msg = b"bad password"; await send(struct.pack(">II", 1, len(msg)) + msg); return ws
        await send(struct.pack(">I", 0))
        await rd.read(1)                                # ClientInit
        name = (f"VM {vid} ({guests[vid]['name']})" if vid else f"root@{request.match_info['node']} shell").encode()
        pf = struct.pack(">BBBBHHHBBB3x", 32, 24, 0, 1, 255, 255, 255, 16, 8, 0)
        await send(struct.pack(">HH", W, H) + pf + struct.pack(">I", len(name)) + name)
        first = True; frame = 0; typed = []
        while True:
            t = (await rd.read(1))[0]
            if t == 0: await rd.read(19)
            elif t == 2:
                n = struct.unpack(">xH", await rd.read(3))[0]; await rd.read(4 * n)
            elif t == 3:
                inc, x, y, w, h = struct.unpack(">BHHHH", await rd.read(9))
                if first:
                    rects = [rect(0, 0, W, H, pixel(18, 22, 30))]
                    colors = [pixel(255, 138, 30), pixel(79, 195, 247), pixel(129, 199, 132), pixel(255, 107, 107)]
                    for i, c in enumerate(colors): rects.append(rect(80 + i * 220, 120, 180, 120, c))
                    rects.append(rect(80, 300, 840, 4, pixel(255, 138, 30)))
                    await send(struct.pack(">BxH", 0, len(rects)) + b"".join(rects)); first = False
                else:
                    await asyncio.sleep(0.25); frame += 1
                    bar = rect(80, 330, 840, 20, pixel(30, 34, 42))
                    pos = rect(80 + (frame * 12) % 820, 330, 20, 20, pixel(255, 138, 30))
                    await send(struct.pack(">BxH", 0, 2) + bar + pos)
            elif t == 4:
                down, key = struct.unpack(">Bxxi", await rd.read(7))
                if down:
                    typed.append(key); print(f"[vnc {vid}] key 0x{key:x}", flush=True)
                    x = 80 + (len(typed) - 1) % 70 * 12; y = 400 + ((len(typed) - 1) // 70) * 16
                    await send(struct.pack(">BxH", 0, 1) + rect(x, y, 8, 12, pixel(129, 199, 132)))
            elif t == 5:
                mask, x, y = struct.unpack(">BHH", await rd.read(5))
                if mask & 1:
                    print(f"[vnc {vid}] click {x},{y}", flush=True)
                    x = min(x, W - 6); y = min(y, H - 6)
                    await send(struct.pack(">BxH", 0, 1) + rect(x, y, 6, 6, pixel(255, 255, 255)))
            elif t == 6:
                n = struct.unpack(">xxxI", await rd.read(7))[0]; await rd.read(n)
    except (ConnectionError, AssertionError, ConnectionResetError):
        pass
    return ws


# ---------------------------------------------------------------- fake Synology DSM, Jellyfin, windows_exporter
# Synology: user "monitor" / "nas-pass" (or 2-step "admin2fa" / "nas-pass", code 123456).  Jellyfin API key: "jf-key".  windows_exporter: /metrics

def syno(data=None, ok=True, code=0):
    return web.json_response({"success": True, "data": data} if ok else {"success": False, "error": {"code": code}})


async def syno_auth(request):
    q = request.query
    if q.get("account") == "monitor" and q.get("passwd") == "nas-pass":
        return syno({"sid": "mock-sid"})
    # 2-step account: "admin2fa" / "nas-pass", code 123456, then device token "mock-did"
    if q.get("account") == "admin2fa" and q.get("passwd") == "nas-pass":
        if q.get("device_id") == "mock-did" and q.get("device_name"):
            return syno({"sid": "mock-sid"})
        if q.get("otp_code"):
            if q.get("otp_code") != "123456":
                return syno(ok=False, code=404)
            data = {"sid": "mock-sid"}
            if q.get("enable_device_token") == "yes":
                data["did"] = "mock-did"
            return syno(data)
        return syno(ok=False, code=403)
    return syno(ok=False, code=400)


async def syno_entry(request):
    q = request.query
    if q.get("api") == "SYNO.API.Auth":
        return await syno_auth(request)
    if q.get("_sid") != "mock-sid":
        return syno(ok=False, code=119)
    api = q.get("api")
    if api == "SYNO.Core.System.Utilization":
        return syno({"cpu": {"user_load": random.randint(3, 20), "system_load": random.randint(1, 6), "other_load": 1},
                     "memory": {"real_usage": random.randint(30, 40), "total_real": 8 * 1024 * 1024, "avail_real": 5 * 1024 * 1024},
                     "network": [{"device": "total", "rx": random.randint(100_000, 9_000_000), "tx": random.randint(50_000, 3_000_000)}]})
    if api == "SYNO.Core.System":
        return syno({"model": "DS920+", "firmware_ver": "DSM 7.2.2-72806 Update 3", "sys_temp": 41, "up_time": "2235:16:33", "ram_size": 8192})
    if api == "SYNO.Storage.CGI.Storage":
        return syno({"volumes": [{"display_name": "Volume 1", "vol_path": "/volume1", "status": "normal", "size": {"total": str(21 * 2**40), "used": str(14 * 2**40)}},
                                 {"display_name": "Volume 2", "vol_path": "/volume2", "status": "normal", "size": {"total": str(2 * 2**40), "used": str(int(1.86 * 2**40))}}],
                     "disks": [{"name": "Drive 1", "model": "WD80EFZZ", "temp": 36, "status": "normal", "smart_status": "normal"},
                               {"name": "Drive 2", "model": "WD80EFZZ", "temp": 37, "status": "normal", "smart_status": "normal"},
                               {"name": "Drive 3", "model": "ST8000VN004", "temp": 39, "status": "normal", "smart_status": "normal"},
                               {"name": "M.2 Drive 1", "model": "SNV2S1000G", "temp": 48, "status": "normal", "smart_status": "normal"}]})
    return syno(ok=False, code=102)


def jf_ok(request):
    return request.headers.get("X-Emby-Token") == "jf-key"


async def jf_info(request):
    if not jf_ok(request): return web.Response(status=401)
    return web.json_response({"ServerName": "ST50", "Version": "10.10.3", "OperatingSystem": "Windows", "HasPendingRestart": False, "HasUpdateAvailable": False})


async def jf_sessions(request):
    if not jf_ok(request): return web.Response(status=401)
    return web.json_response([
        {"UserName": "alice", "DeviceName": "Living room TV", "NowPlayingItem": {"Name": "The Long Night", "SeriesName": "Game of Thrones"}, "PlayState": {"IsPaused": False, "PlayMethod": "DirectPlay"}},
        {"UserName": "ana", "DeviceName": "iPhone", "NowPlayingItem": {"Name": "Dune: Part Two"}, "PlayState": {"IsPaused": True, "PlayMethod": "Transcode"}},
        {"UserName": "alice", "DeviceName": "Chrome", "PlayState": {}},
    ])


async def jf_counts(request):
    if not jf_ok(request): return web.Response(status=401)
    return web.json_response({"MovieCount": 812, "SeriesCount": 94, "EpisodeCount": 4211, "AlbumCount": 120, "SongCount": 2310, "BookCount": 0})


_cpu = {"idle": 0.0, "user": 0.0}
async def win_metrics(_):
    for c in range(4):
        pass
    _cpu["idle"] += random.uniform(6, 9); _cpu["user"] += random.uniform(1, 4)
    boot = int(time.time()) - 6 * 86400 - 3600
    lines = [
        '# HELP windows_cpu_time_total Time that processor spent in different modes',
        f'windows_cpu_time_total{{core="0,0",mode="idle"}} {_cpu["idle"]:.3f}',
        f'windows_cpu_time_total{{core="0,0",mode="user"}} {_cpu["user"]:.3f}',
        'windows_cs_physical_memory_bytes 3.4359738368e+10',
        f'windows_os_physical_memory_free_bytes {random.uniform(1.5e10, 1.7e10):.0f}',
        f'windows_system_system_up_time {boot}',
        'windows_os_info{build_number="26100",major_version="10",minor_version="0",product="Microsoft Windows Server 2025 Standard",version="10.0.26100"} 1',
        'windows_os_hostname{domain="",fqdn="ST50",hostname="ST50"} 1',
        f'windows_net_bytes_received_total{{nic="Intel_R_ Ethernet"}} {time.time() * 3e6:.0f}',
        f'windows_net_bytes_sent_total{{nic="Intel_R_ Ethernet"}} {time.time() * 9e6:.0f}',
        'windows_logical_disk_size_bytes{volume="C:"} 4.99e+11',
        'windows_logical_disk_free_bytes{volume="C:"} 3.21e+11',
        'windows_logical_disk_size_bytes{volume="D:"} 8.0e+12',
        'windows_logical_disk_free_bytes{volume="D:"} 1.9e+12',
        'windows_logical_disk_size_bytes{volume="HarddiskVolume1"} 1.0e+08',
    ]
    return web.Response(text="\n".join(lines) + "\n", content_type="text/plain")


# ---------------------------------------------------------------- fake MikroTik RB3011 (RouterOS)
# REST (RouterOS 7):  https://localhost:8006/rest/...  user "monitor" / "mt-pass" (basic auth)
# Classic API (RouterOS 6 style): TCP 8728, same user.
MT_START = time.time()
MT_PORTS = ["ether1", "ether2", "ether3", "ether4", "ether5", "ether6", "ether7", "ether8", "ether9", "ether10", "sfp1"]
MT_SPEED = {"ether1": (11e6, 1.2e6), "ether2": (6e6, 0.8e6), "ether3": (2.5e6, 0.3e6), "ether5": (0.6e6, 0.1e6), "ether6": (0.2e6, 0.05e6),
            "bridge": (9e6, 9.5e6), "vlan10-lan": (7e6, 8e6), "vlan20-iot": (0.3e6, 0.2e6), "vlan30-guest": (0.9e6, 0.5e6)}
MT_DOWN = {"ether4", "ether7", "ether8", "ether9", "sfp1"}


def mt_counters(name):
    t = time.time() - MT_START
    rx, tx = MT_SPEED.get(name, (0, 0))
    wob = 1
    return {"rx-byte": str(int(1e10 + rx * t * wob)), "tx-byte": str(int(5e9 + tx * t * wob)),
            "rx-packet": str(int(1e7 + rx * t / 900)), "tx-packet": str(int(5e6 + tx * t / 700))}


def mt_menu(path):
    if path == "/system/resource":
        return [{"uptime": "12d4h31m7s", "version": "7.16.2 (stable)", "cpu-load": str(random.randint(3, 18)), "free-memory": "812589056",
                 "total-memory": "1073741824", "board-name": "RB3011UiAS", "architecture-name": "arm", "cpu-count": "2"}]
    if path == "/system/identity":
        return [{"name": "home-gw"}]
    if path == "/system/health":
        return [{".id": "*1", "name": "voltage", "value": "24.1", "type": "V"}, {".id": "*2", "name": "temperature", "value": "41", "type": "C"}]
    if path == "/interface":
        out = []
        for i, n in enumerate(MT_PORTS):
            d = {".id": f"*{i+1}", "name": n, "type": "ether", "running": "false" if n in MT_DOWN else "true", "disabled": "true" if n == "ether9" else "false"}
            if n == "ether1": d["comment"] = "ISP"
            d.update(mt_counters(n)); out.append(d)
        for n, t in (("bridge", "bridge"), ("vlan10-lan", "vlan"), ("vlan20-iot", "vlan"), ("vlan30-guest", "vlan")):
            d = {"name": n, "type": t, "running": "true", "disabled": "false"}; d.update(mt_counters(n)); out.append(d)
        return out
    if path == "/ip/route":
        return [{"dst-address": "0.0.0.0/0", "gateway": "203.0.113.0.1", "immediate-gw": "203.0.113.0.1%ether1", "active": "true", "disabled": "false"},
                {"dst-address": "192.168.10.0/24", "gateway": "vlan10-lan", "active": "true"}]
    if path == "/ip/address":
        return [{"address": "203.0.113.10.77/22", "interface": "ether1", "disabled": "false"}, {"address": "192.168.10.1/24", "interface": "vlan10-lan", "disabled": "false"}]
    if path == "/interface/bridge/port":
        rows = [("ether2", "10"), ("ether3", "10"), ("ether4", "10"), ("ether5", "20"), ("ether6", "30"), ("ether7", "10"), ("ether8", "10"), ("ether10", "10"), ("sfp1", "1")]
        return [{"interface": i, "bridge": "bridge", "pvid": p, "disabled": "false"} for i, p in rows]
    if path == "/interface/bridge/vlan":
        return [{"bridge": "bridge", "vlan-ids": "10", "tagged": "bridge,sfp1", "untagged": "ether2,ether3,ether4,ether7,ether8,ether10", "disabled": "false"},
                {"bridge": "bridge", "vlan-ids": "20", "tagged": "bridge,ether3,sfp1", "untagged": "ether5", "disabled": "false"},
                {"bridge": "bridge", "vlan-ids": "30", "tagged": "bridge,ether3,sfp1", "untagged": "ether6", "disabled": "false"}]
    if path == "/interface/vlan":
        return [{"name": "vlan10-lan", "vlan-id": "10", "interface": "bridge", "disabled": "false"},
                {"name": "vlan20-iot", "vlan-id": "20", "interface": "bridge", "disabled": "false"},
                {"name": "vlan30-guest", "vlan-id": "30", "interface": "bridge", "disabled": "false"}]
    if path == "/ip/dhcp-server/lease":
        return [{"address": f"192.168.10.{i}", "status": "bound" if i % 5 else "waiting"} for i in range(20, 52)]
    return None


def mt_monitor(numbers):
    rates = {"ether1": "1Gbps", "ether2": "1Gbps", "ether3": "1Gbps", "ether5": "100Mbps", "ether6": "1Gbps", "ether10": "1Gbps"}
    return [{"name": n, "status": "link-ok", "rate": rates.get(n, "1Gbps"), "full-duplex": "true"} for n in numbers.split(",") if n]


def mt_auth_ok(request):
    import base64
    h = request.headers.get("Authorization", "")
    return h.startswith("Basic ") and base64.b64decode(h[6:]).decode() == "monitor:mt-pass"


async def mt_rest(request):
    if not mt_auth_ok(request):
        return web.json_response({"error": 401, "message": "Unauthorized"}, status=401)
    path = "/" + request.match_info["tail"]
    if request.method == "POST" and path == "/interface/ethernet/monitor":
        body = await request.json()
        return web.json_response(mt_monitor(body.get("numbers", "")))
    rows = mt_menu(path)
    if rows is None:
        return web.json_response({"error": 400, "message": "no such command"}, status=400)
    return web.json_response(rows)


def _api_word(w):
    b = w.encode(); n = len(b)
    if n < 0x80: return bytes([n]) + b
    if n < 0x4000: return struct.pack(">H", n | 0x8000) + b
    return struct.pack(">I", n | 0xE0000000) + b


async def _api_read_sentence(reader):
    words = []
    while True:
        c = (await reader.readexactly(1))[0]
        if c < 0x80: n = c
        elif c & 0xC0 == 0x80: n = ((c & 0x3F) << 8) | (await reader.readexactly(1))[0]
        else: n = int.from_bytes(bytes([c & 0x1F]) + await reader.readexactly(2 if c & 0xE0 == 0xC0 else 3), "big")
        if n == 0: return words
        words.append((await reader.readexactly(n)).decode())


async def mt_api_client(reader, writer):
    logged = False
    try:
        while True:
            words = await _api_read_sentence(reader)
            if not words: continue
            cmd, attrs = words[0], dict(w[1:].split("=", 1) for w in words[1:] if w.startswith("=") and "=" in w[1:])
            out = b""
            if cmd == "/login":
                if attrs.get("name") == "monitor" and attrs.get("password") == "mt-pass":
                    logged = True; out = _api_word("!done") + b"\0"
                else:
                    out = _api_word("!trap") + _api_word("=message=invalid user name or password (6)") + b"\0" + _api_word("!done") + b"\0"
            elif not logged:
                out = _api_word("!fatal") + _api_word("not logged in") + b"\0"
            elif cmd == "/interface/ethernet/monitor":
                for r in mt_monitor(attrs.get("numbers", "")):
                    out += _api_word("!re") + b"".join(_api_word(f"={k}={v}") for k, v in r.items()) + b"\0"
                out += _api_word("!done") + b"\0"
            else:
                rows = mt_menu(cmd[:-6] if cmd.endswith("/print") else cmd)
                if rows is None:
                    out = _api_word("!trap") + _api_word("=message=no such command") + b"\0" + _api_word("!done") + b"\0"
                else:
                    for r in rows:
                        out += _api_word("!re") + b"".join(_api_word(f"={k}={v}") for k, v in r.items()) + b"\0"
                    out += _api_word("!done") + b"\0"
            writer.write(out); await writer.drain()
    except (asyncio.IncompleteReadError, ConnectionError):
        pass
    finally:
        writer.close()


async def mt_api_start(app):
    app["mt_api"] = await asyncio.start_server(mt_api_client, "0.0.0.0", int(os.environ.get("MT_API_PORT", 8728)))


# ---------------------------------------------------------------- fake Tailscale API  (token "tskey-api-mock")
def ts_auth(request):
    return request.headers.get("Authorization", "") == "Bearer tskey-api-mock"


async def ts_devices(request):
    if not ts_auth(request):
        return web.json_response({"message": "API token invalid"}, status=401)
    def d(name, ip, os_, user, seen_h, connected, **kw):
        x = {"id": name, "name": f"{name}.tail1234.ts.net", "hostname": name, "addresses": [ip], "os": os_, "user": user,
             "lastSeen": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(time.time() - seen_h * 3600)), "connectedToControl": connected,
             "clientVersion": "1.78.1-t1234", "updateAvailable": False, "authorized": True, "keyExpiryDisabled": True}
        x.update(kw); return x
    exp = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(time.time() + 6 * 86400))
    return web.json_response({"devices": [
        d("desktop-pc", "100.80.1.2", "windows", "user@example.com", 0, True),
        d("st50", "100.101.12.5", "windows", "user@example.com", 0, True, updateAvailable=True, clientVersion="1.74.0"),
        d("fileserver", "100.64.10.20", "windows", "user@example.com", 0, True),
        d("pve-node", "100.95.150.48", "linux", "user@example.com", 0, True),
        d("nas", "100.88.4.21", "linux", "user@example.com", 0, True, keyExpiryDisabled=False, expires=exp),
        d("pixel-8", "100.70.33.9", "android", "user@example.com", 0, True),
        d("ana-iphone", "100.66.10.3", "iOS", "ana@example.com", 0.5, False),
        d("old-laptop", "100.99.1.77", "windows", "user@example.com", 960, False),
        d("gh-runner", "100.120.0.8", "linux", "user@example.com", 0, True, tags=["tag:ci"]),
        d("mom-ipad", "100.71.2.44", "iOS", "ana@example.com", 200, False),
    ]})


async def ts_users(request):
    if not ts_auth(request):
        return web.json_response({"message": "API token invalid"}, status=401)
    t = lambda h: time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(time.time() - h * 3600))
    return web.json_response({"users": [
        {"id": "1", "displayName": "Homelab User", "loginName": "user@example.com", "role": "owner", "status": "active", "deviceCount": 8, "lastSeen": t(0)},
        {"id": "2", "displayName": "Ana", "loginName": "ana@example.com", "role": "member", "status": "idle", "deviceCount": 2, "lastSeen": t(0.5)},
    ]})


def make_app():
    app = web.Application(middlewares=[auth_mw])
    r = app.router
    p = "/api2/json"
    r.add_get(p + "/version", version)
    r.add_post(p + "/access/ticket", ticket)
    r.add_get(p + "/cluster/resources", resources)
    r.add_get(p + "/cluster/tasks", cluster_tasks)
    r.add_get(p + "/cluster/status", cluster_status)
    r.add_get(p + "/nodes/{node}/lxc/{vmid}/interfaces", lxc_interfaces)
    r.add_get(p + "/nodes/{node}/qemu/{vmid}/agent/network-get-interfaces", qemu_agent_ifaces)
    r.add_get(p + "/nodes/{node}/status", node_status)
    r.add_post(p + "/nodes/{node}/status", node_action)
    r.add_get(p + "/nodes/{node}/tasks/{upid}/log", task_log)
    r.add_post(p + "/nodes/{node}/{type}/{vmid}/status/{action}", guest_action)
    r.add_get(p + "/nodes/{node}/{type}/{vmid}/config", config)
    r.add_get(p + "/nodes/{node}/{type}/{vmid}/snapshot", snap_list)
    r.add_post(p + "/nodes/{node}/{type}/{vmid}/snapshot", snap_create)
    r.add_post(p + "/nodes/{node}/{type}/{vmid}/snapshot/{snap}/rollback", snap_rollback)
    r.add_delete(p + "/nodes/{node}/{type}/{vmid}/snapshot/{snap}", snap_delete)
    r.add_post(p + "/nodes/{node}/{type}/{vmid}/vncproxy", vncproxy)
    r.add_get(p + "/nodes/{node}/{type}/{vmid}/vncwebsocket", vncwebsocket)
    r.add_post(p + "/nodes/{node}/vncshell", vncshell)
    r.add_get(p + "/nodes/{node}/vncwebsocket", vncwebsocket)
    r.add_get("/webapi/auth.cgi", syno_auth)
    r.add_get("/webapi/entry.cgi", syno_entry)
    r.add_get("/System/Info", jf_info)
    r.add_get("/Sessions", jf_sessions)
    r.add_get("/Items/Counts", jf_counts)
    r.add_get("/metrics", win_metrics)
    r.add_route("*", "/rest/{tail:.*}", mt_rest)
    r.add_get("/api/v2/tailnet/{tn}/devices", ts_devices)
    r.add_get("/api/v2/tailnet/{tn}/users", ts_users)
    app.on_startup.append(mt_api_start)
    return app


if __name__ == "__main__":
    crt, key = os.path.join(HERE, "mock.crt"), os.path.join(HERE, "mock.key")
    if not os.path.exists(crt):
        subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "3650", "-subj", "/CN=pve-mock",
                        "-keyout", key, "-out", crt], check=True, capture_output=True)
    for vid, kind in ((100, "qmstart"), (201, "vzstart"), (101, "vzdump")):
        add_task(guests[vid]["node"], kind, vid)
    ctx = ssl.create_default_context(ssl.Purpose.CLIENT_AUTH); ctx.load_cert_chain(crt, key)
    web.run_app(make_app(), port=int(os.environ.get("PORT", 8006)), ssl_context=ctx)
