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
import asyncio, json, os, random, re, ssl, struct, subprocess, time, urllib.parse
from aiohttp import web, WSMsgType
from Crypto.Cipher import DES

HERE = os.path.dirname(os.path.abspath(__file__))
PASSWORD = "secret"
TOKEN = "PVEAPIToken=root@pam!desk=11111111-2222-3333-4444-555555555555"
TICKET = "PVE:root@pam:65F00000::mockticket"
CSRF = "65F00000:mockcsrf"
VNC_TICKET = "PVEVNC:65F00000::mockvncticket"
START = time.time()
# node addresses in cluster/status: loopback so the fake node_exporter (port 9100) is reachable for both nodes
NODE_IPS = {"pve1": os.environ.get("PVE1_IP", "127.0.0.1"), "pve2": os.environ.get("PVE2_IP", "127.0.0.2")}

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
               {"type": "node", "name": "pve1", "ip": NODE_IPS["pve1"], "online": 1, "local": 1},
               {"type": "node", "name": "pve2", "ip": NODE_IPS["pve2"], "online": 1}])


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
            g["dr"] = g.get("dr", 0) + random.randint(0, 8_000_000); g["dw"] = g.get("dw", 0) + random.randint(100_000, 3_000_000)
        out.append(dict(id=f"{g['type']}/{vid}", type=g["type"], vmid=vid, node=g["node"], name=g["name"], status=g["status"],
                        cpu=wobble(0.25, 0.2) if running else 0, maxcpu=g["maxcpu"],
                        mem=int(g["maxmem"] * wobble(0.55, 0.05)) if running else 0, maxmem=g["maxmem"],
                        disk=0 if g["type"] == "qemu" else int(g["maxdisk"] * 0.4), maxdisk=g["maxdisk"],
                        netin=g["netin"], netout=g["netout"], diskread=g.setdefault("dr", 0), diskwrite=g.setdefault("dw", 0), uptime=int(time.time() - g["started"]) if running else 0,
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
                   cpuinfo=dict(model="AMD Ryzen 9 7950X 16-Core Processor" if n == "pve1" else "Intel(R) Core(TM) i5-12500 CPU @ 3.00GHz",
                                cpus=d["maxcpu"], sockets=1, cores=d["maxcpu"] // 2, mhz="4500.000" if n == "pve1" else "3000.000"),
                   **{"boot-info": dict(mode="efi", secureboot=1 if n == "pve1" else 0)},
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
    vid = int(request.match_info["vmid"])
    return ok(dict(guest_config(vid), digest="d%d" % len(str(guest_config(vid)))))


def guest_config(vid):
    g = guests[vid]
    if "config" not in g:
        g["config"] = default_config(vid)
    return g["config"]


def default_config(vid):
    g = guests[vid]
    if g["type"] == "lxc":
        return (dict(hostname=g["name"], cores=g["maxcpu"], memory=g["maxmem"] // 2**20, swap=512, ostype="debian",
                       rootfs="local-lvm:vm-%d-disk-0,size=8G" % vid, net0="name=eth0,bridge=vmbr0,ip=dhcp,type=veth",
                       arch="amd64", unprivileged=1))
    return (dict(name=g["name"], cores=g["maxcpu"], sockets=1, memory=g["maxmem"] // 2**20, ostype="l26", bios="ovmf",
                   machine="q35", scsihw="virtio-scsi-single", scsi0="local-lvm:vm-%d-disk-0,iothread=1,size=64G" % vid,
                   net0="virtio=BC:24:11:AA:BB:%02X,bridge=vmbr0,firewall=1" % (vid % 256), boot="order=scsi0;ide2;net0",
                   ide2="local:iso/debian-12.8.0-amd64-netinst.iso,media=cdrom,size=631M", agent="1", onboot=1))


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
    if request.query.get("port") == TERM_PORT:
        return await fake_terminal(ws, vid, request.match_info["node"])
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
        w_, h_ = W, H
        await send(struct.pack(">HH", w_, h_) + pf + struct.pack(">I", len(name)) + name)
        first = True; frame = 0; typed = []; enc = Encoder([]); ext_pending = None
        def ext_rect(reason, status):
            # ExtendedDesktopSize: one screen, id 1
            return struct.pack(">HHHHi", reason, status, w_, h_, -308) + struct.pack(">B3x", 1) + struct.pack(">IHHHHI", 1, 0, 0, w_, h_, 0)
        while True:
            t = (await rd.read(1))[0]
            if t == 0: await rd.read(19)
            elif t == 2:
                n = struct.unpack(">xH", await rd.read(3))[0]
                enc = Encoder(list(struct.unpack(">%di" % n, await rd.read(4 * n))))
                print(f"[vnc {vid}] client encodings {enc.encodings} -> using {enc.name}", flush=True)
                # VMs with a VirtIO-GPU display can be resized; VM 102 keeps a fixed size to show the fallback message
                if -308 in enc.encodings and vid and vid != 102: ext_pending = (0, 0)
            elif t == 251:
                nw, nh, ns = struct.unpack(">xHHBx", await rd.read(7)); await rd.read(16 * ns)
                print(f"[vnc {vid}] SetDesktopSize {nw}x{nh}", flush=True)
                if 640 <= nw <= 5120 and 400 <= nh <= 2880:
                    w_, h_ = nw, nh; ext_pending = (1, 0); first = True
                else:
                    ext_pending = (1, 3)
            elif t == 3:
                inc, x, y, w, h = struct.unpack(">BHHHH", await rd.read(9))
                if ext_pending is not None:
                    await send(struct.pack(">BxH", 0, 1) + ext_rect(*ext_pending)); ext_pending = None
                    continue
                if first:
                    rects = [enc.solid(0, 0, w_, h_, (18, 22, 30))]
                    rects.append(enc.solid(w_ - 60, h_ - 60, 50, 50, (255, 213, 79)))   # corner marker shows the whole screen is drawn
                    colors = [(255, 138, 30), (79, 195, 247), (129, 199, 132), (255, 107, 107)]
                    for i, c in enumerate(colors): rects.append(enc.solid(80 + i * 220, 120, 180, 120, c))
                    rects.append(enc.solid(80, 300, 840, 4, (255, 138, 30)))
                    rects.append(enc.image(80, 420, 840, 260, gradient))
                    rects.append(enc.image(80, 700, 400, 40, stripes, kind="palette"))
                    rects.append(enc.image(520, 700, 400, 40, gradient, kind="basic"))
                    await send(struct.pack(">BxH", 0, len(rects)) + b"".join(rects)); first = False
                    enc.sent_first = True
                else:
                    await asyncio.sleep(0.25); frame += 1
                    bar = enc.solid(80, 330, 840, 20, (30, 34, 42))
                    pos = enc.solid(80 + (frame * 12) % 820, 330, 20, 20, (255, 138, 30))
                    await send(struct.pack(">BxH", 0, 2) + bar + pos)
            elif t == 4:
                down, key = struct.unpack(">Bxxi", await rd.read(7))
                if down:
                    typed.append(key); print(f"[vnc {vid}] key 0x{key:x}", flush=True)
                    x = 80 + (len(typed) - 1) % 70 * 12; y = 400 + ((len(typed) - 1) // 70) * 16
                    await send(struct.pack(">BxH", 0, 1) + enc.solid(x, y, 8, 12, (129, 199, 132)))
            elif t == 5:
                mask, x, y = struct.unpack(">BHH", await rd.read(5))
                if mask & 1:
                    print(f"[vnc {vid}] click {x},{y}", flush=True)
                    x = min(x, w_ - 6); y = min(y, h_ - 6)
                    await send(struct.pack(">BxH", 0, 1) + enc.solid(x, y, 6, 6, (255, 255, 255)))
            elif t == 6:
                n = struct.unpack(">xxxI", await rd.read(7))[0]; await rd.read(n)
    except (ConnectionError, AssertionError, ConnectionResetError):
        pass
    return ws


# ---------------------------------------------------------------- RFB encoders (Raw, ZRLE, Tight)

import io, zlib
TERM_PORT = "5910"


def gradient(x, y):
    return (int(255 * x / 840) & 255, int(255 * y / 260) & 255, 160)


def stripes(x, y):
    return [(255, 107, 107), (79, 195, 247), (129, 199, 132), (255, 213, 79)][(x // 20) % 4]


def compact_len(n):
    out = bytearray([n & 0x7F])
    if n > 0x7F:
        out[0] |= 0x80; out.append((n >> 7) & 0x7F)
        if n > 0x3FFF:
            out[1] |= 0x80; out.append((n >> 14) & 0xFF)
    return bytes(out)


class Encoder:
    def __init__(self, encodings):
        self.encodings = encodings
        self.enc = next((e for e in encodings if e in (7, 16, 0)), 0)
        self.name = {7: "Tight", 16: "ZRLE", 0: "Raw"}[self.enc]
        self.jpeg = any(-32 <= e <= -23 for e in encodings)
        self.zrle = zlib.compressobj()
        self.tight = [zlib.compressobj() for _ in range(4)]
        self.sent_first = False

    def head(self, x, y, w, h, enc=None):
        return struct.pack(">HHHHi", x, y, w, h, self.enc if enc is None else enc)

    def solid(self, x, y, w, h, c):
        if self.enc == 7:
            return self.head(x, y, w, h) + bytes([0x80]) + bytes(c)
        if self.enc == 16:
            return self.zrle_rect(x, y, w, h, lambda tx, ty, tw, th: bytes([1]) + bytes((c[2], c[1], c[0])))
        return self.head(x, y, w, h) + pixel(*c) * (w * h)

    def image(self, x, y, w, h, fn, kind="auto"):
        px = [[fn(i, j) for i in range(w)] for j in range(h)]
        if self.enc == 16:
            def tile(tx, ty, tw, th):
                return bytes([0]) + b"".join(bytes((px[j][i][2], px[j][i][1], px[j][i][0])) for j in range(ty, ty + th) for i in range(tx, tx + tw))
            return self.zrle_rect(x, y, w, h, tile)
        if self.enc == 7:
            if kind == "auto" and self.jpeg:
                from PIL import Image
                img = Image.new("RGB", (w, h)); img.putdata([p for row in px for p in row])
                b = io.BytesIO(); img.save(b, "JPEG", quality=80)
                return self.head(x, y, w, h) + bytes([0x90]) + compact_len(len(b.getvalue())) + b.getvalue()
            if kind == "palette":
                pal = sorted({p for row in px for p in row}); idx = {p: i for i, p in enumerate(pal)}
                data = bytes(idx[p] for row in px for p in row)
                ctl = bytes([0x40 | (2 << 4), 1, len(pal) - 1]) + b"".join(bytes(p) for p in pal)
                return self.head(x, y, w, h) + ctl + self.tight_data(2, data)
            stream = 1
            data = b"".join(bytes(p) for row in px for p in row)
            return self.head(x, y, w, h) + bytes([0x40 | (stream << 4), 0]) + self.tight_data(stream, data)
        return self.head(x, y, w, h) + b"".join(pixel(*p) for row in px for p in row)

    def tight_data(self, stream, data):
        if len(data) < 12: return data
        z = self.tight[stream]
        comp = z.compress(data) + z.flush(zlib.Z_SYNC_FLUSH)
        return compact_len(len(comp)) + comp

    def zrle_rect(self, x, y, w, h, tile):
        raw = b"".join(tile(tx, ty, min(64, w - tx), min(64, h - ty)) for ty in range(0, h, 64) for tx in range(0, w, 64))
        comp = self.zrle.compress(raw) + self.zrle.flush(zlib.Z_SYNC_FLUSH)
        return self.head(x, y, w, h) + struct.pack(">I", len(comp)) + comp


# ---------------------------------------------------------------- fake termproxy shell

async def fake_terminal(ws, vid, node):
    host = guests[vid]["name"] if vid else node
    first = True; buf = b""; line = ""; cols, rows = 80, 24
    prompt = f"\x1b[1;32mroot@{host}\x1b[0m:\x1b[1;34m~\x1b[0m# "

    async def out(s): await ws.send_bytes(s.replace("\n", "\r\n").encode())

    async def run(cmd):
        c = cmd.strip()
        if not c: return
        if c == "ls": await out("\x1b[1;34mbin\x1b[0m  \x1b[1;34metc\x1b[0m  notes.txt  \x1b[1;32mbackup.sh\x1b[0m  \x1b[1;34mvar\x1b[0m\n")
        elif c.startswith("uname"): await out(f"Linux {host} 6.8.12-5-pve #1 SMP PREEMPT_DYNAMIC x86_64 GNU/Linux\n")
        elif c == "date": await out(time.strftime("%a %b %d %H:%M:%S UTC %Y\n", time.gmtime()))
        elif c == "clear": await ws.send_bytes(b"\x1b[H\x1b[2J")
        elif c == "size": await out(f"{cols}x{rows}\n")
        elif c == "colors":
            await out("".join(f"\x1b[{30 + i}m color{i} \x1b[0m" for i in range(8)) + "\n" +
                      "".join(f"\x1b[48;5;{i}m  " for i in range(16, 52)) + "\x1b[0m\n" +
                      "".join(f"\x1b[38;2;{i * 8};{255 - i * 8};128m#" for i in range(32)) + "\x1b[0m\n")
        elif c == "seq": await out("\n".join(str(i) for i in range(1, 101)) + "\n")
        elif c == "exit": await ws.close(); return
        else: await out(f"-bash: {c.split()[0]}: command not found\n")

    async for msg in ws:
        if msg.type not in (WSMsgType.BINARY, WSMsgType.TEXT): break
        data = msg.data if isinstance(msg.data, bytes) else msg.data.encode()
        if first:
            if not data.decode(errors="replace").strip().endswith(VNC_TICKET):
                await ws.send_str("bad ticket"); await ws.close(); return ws
            first = False
            await ws.send_bytes(b"OK")
            await out(f"Linux {host} 6.8.12-5-pve x86_64\n\nThis is the Homelab Desk mock terminal. Try: ls, uname -a, date, colors, seq, size, clear\n\n" + prompt)
            continue
        buf += data
        while buf:
            if buf[:1] == b"2": buf = buf[1:]; continue
            if buf[:2] == b"1:":
                parts = buf.split(b":", 3)
                if len(parts) < 4: break
                cols, rows = int(parts[1]), int(parts[2]); buf = parts[3]
                print(f"[term {host}] resize {cols}x{rows}", flush=True); continue
            if buf[:2] == b"0:":
                parts = buf.split(b":", 2)
                if len(parts) < 3: break
                n = int(parts[1])
                if len(parts[2]) < n: break
                text, buf = parts[2][:n].decode(errors="replace"), parts[2][n:]
                text = text.replace("\x1b[200~", "").replace("\x1b[201~", "")
                for ch in text:
                    if ch in "\r\n":
                        await out("\n"); await run(line); line = ""
                        if not ws.closed: await out(prompt)
                    elif ch in "\x7f\b":
                        if line: line = line[:-1]; await out("\b \b")
                    elif ch == "\x03": line = ""; await out("^C\n" + prompt)
                    elif ch >= " ": line += ch; await out(ch)
                continue
            buf = b""
    return ws


async def termproxy(request):
    vid = int(request.match_info.get("vmid", 0))
    node = request.match_info["node"]
    return ok(dict(port=TERM_PORT, ticket=VNC_TICKET, user="root@pam", upid=add_task(node, "vncproxy", vid or "")))


# ---------------------------------------------------------------- create / clone / migrate / backup / restore / hardware

storages = {
    "local": dict(type="dir", content="iso,vztmpl,backup", total=100 * 2**30, avail=60 * 2**30, shared=0),
    "local-lvm": dict(type="lvmthin", content="images,rootdir", total=800 * 2**30, avail=490 * 2**30, shared=0),
    "nas-backup": dict(type="nfs", content="backup", total=4000 * 2**30, avail=1100 * 2**30, shared=1),
}
content = {
    "local": [
        dict(volid="local:iso/debian-12.8.0-amd64-netinst.iso", content="iso", format="iso", size=661651456, ctime=int(time.time()) - 86400 * 40),
        dict(volid="local:iso/Win11_24H2_English_x64.iso", content="iso", format="iso", size=5819484160, ctime=int(time.time()) - 86400 * 20),
        dict(volid="local:iso/ubuntu-24.04.1-live-server-amd64.iso", content="iso", format="iso", size=2773874688, ctime=int(time.time()) - 86400 * 60),
        dict(volid="local:vztmpl/debian-12-standard_12.7-1_amd64.tar.zst", content="vztmpl", format="tzst", size=126859264, ctime=int(time.time()) - 86400 * 30),
        dict(volid="local:vztmpl/alpine-3.20-default_20240908_amd64.tar.xz", content="vztmpl", format="txz", size=3145728, ctime=int(time.time()) - 86400 * 30),
    ],
    "nas-backup": [
        dict(volid="nas-backup:backup/vzdump-qemu-100-2026_11_28-02_00_03.vma.zst", content="backup", format="vma.zst", size=9 * 2**30,
             ctime=int(time.time()) - 86400 * 3, vmid=100, subtype="qemu", notes="web01 nightly"),
        dict(volid="nas-backup:backup/vzdump-qemu-100-2026_11_30-02_00_02.vma.zst", content="backup", format="vma.zst", size=9 * 2**30 + 2**28,
             ctime=int(time.time()) - 86400, vmid=100, subtype="qemu", notes="web01 nightly", protected=1),
        dict(volid="nas-backup:backup/vzdump-lxc-200-2026_11_30-02_10_11.tar.zst", content="backup", format="tar.zst", size=412 * 2**20,
             ctime=int(time.time()) - 86000, vmid=200, subtype="lxc", notes="pihole nightly"),
    ],
}


async def form_of(request):
    return {k: v for k, v in (await request.post()).items()}


async def nextid(_):
    return ok(str(next(i for i in range(100, 100000) if i not in guests)))


async def node_storage(request):
    want = request.query.get("content")
    return ok([dict(storage=s, active=1, enabled=1, used=d["total"] - d["avail"], **d) for s, d in storages.items()
               if not want or want in d["content"].split(",")])


async def storage_content(request):
    s = request.match_info["storage"]; want = request.query.get("content"); vmid = request.query.get("vmid")
    return ok([c for c in content.get(s, []) if (not want or c["content"] == want) and (not vmid or str(c.get("vmid")) == vmid)])


async def storage_content_delete(request):
    s = request.match_info["storage"]; volid = urllib.parse.unquote(request.match_info["volid"])
    if any(c["volid"] == volid and c.get("protected") for c in content.get(s, [])):
        return web.json_response({"data": None, "errors": {"volume": "backup is protected"}}, status=500, reason="backup is protected")
    content[s] = [c for c in content.get(s, []) if c["volid"] != volid]
    return ok(add_task(request.match_info["node"], "imgdel", ""))


async def node_network(_):
    return ok([dict(iface="vmbr0", type="bridge", active=1, cidr="192.0.2.10/24"), dict(iface="vmbr1", type="bridge", active=1, comments="lab VLAN")])


def size_gb(spec):
    m = spec.split(",")[0].split(":")[-1]
    try: return int(float(m.rstrip("G")) * 2**30)
    except ValueError: return 32 * 2**30


async def create_guest(request):
    node = request.match_info["node"]; typ = request.match_info["type"]; f = await form_of(request)
    print(f"[create {typ}] {f}", flush=True)
    vid = int(f["vmid"])
    if vid in guests and f.get("force") != "1":
        return web.json_response({"data": None}, status=500, reason=f"unable to create VM {vid} - already exists")
    name = f.get("name") or f.get("hostname") or ("restored-%d" % vid if ("archive" in f or f.get("restore") == "1") else f"{typ}-{vid}")
    disk = next((v for k, v in f.items() if k in ("scsi0", "virtio0", "sata0", "rootfs")), "local-lvm:32")
    guests[vid] = dict(type=typ, node=node, name=name, status="stopped", maxcpu=int(f.get("cores", 1)) * int(f.get("sockets", 1)),
                       maxmem=int(f.get("memory", 512)) * 2**20, maxdisk=size_gb(disk), netin=0, netout=0, started=time.time())
    cfg = {k: v for k, v in f.items() if k not in ("vmid", "start", "force", "unique", "archive", "restore", "password", "ssh-public-keys", "ostemplate", "storage")}
    n = 0
    for k, v in list(cfg.items()):
        if re.fullmatch(r"(scsi|virtio|sata|ide|efidisk|tpmstate|mp)\d+|rootfs", k) and re.match(r"^[\w-]+:\d+(,|$)", v):
            st, rest = v.split(":", 1); sz, _, opts = rest.partition(",")
            cfg[k] = f"{st}:vm-{vid}-disk-{n}" + ("," + opts if opts else "") + f",size={sz}G" if not k.startswith(("efidisk", "tpmstate")) else f"{st}:vm-{vid}-disk-{n}," + opts + ",size=4M"
            n += 1
    guests[vid]["config"] = cfg
    if f.get("start") == "1": guests[vid]["status"] = "running"
    restore = "archive" in f or f.get("restore") == "1"
    return ok(add_task(node, ("qmrestore" if typ == "qemu" else "vzrestore") if restore else ("qmcreate" if typ == "qemu" else "vzcreate"), vid))


async def clone_guest(request):
    vid = int(request.match_info["vmid"]); f = await form_of(request); src = guests[vid]
    print(f"[clone {vid}] {f}", flush=True)
    new = int(f["newid"])
    guests[new] = dict(src, name=f.get("name") or f.get("hostname") or f"copy-of-{src['name']}", status="stopped", node=f.get("target", src["node"]),
                       netin=0, netout=0, template=0, started=time.time())
    guests[new].pop("config", None)
    return ok(add_task(src["node"], "qmclone" if src["type"] == "qemu" else "vzclone", vid))


async def migrate_guest(request):
    vid = int(request.match_info["vmid"]); f = await form_of(request); g = guests[vid]
    print(f"[migrate {vid}] {f}", flush=True)
    old = g["node"]; g["node"] = f["target"]
    return ok(add_task(old, "qmigrate" if g["type"] == "qemu" else "vzmigrate", vid,
                       log=[f"starting migration of {g['type'].upper()} {vid} to node '{f['target']}'", "migration finished successfully", "TASK OK"]))


async def vzdump(request):
    node = request.match_info["node"]; f = await form_of(request)
    print(f"[vzdump] {f}", flush=True)
    vid = int(f["vmid"]); g = guests[vid]; st = f.get("storage", "nas-backup")
    stamp = time.strftime("%Y_%m_%d-%H_%M_%S", time.gmtime())
    ext = {"zstd": ".zst", "gzip": ".gz", "lzo": ".lzo", "0": ""}.get(f.get("compress", "zstd"), ".zst")
    volid = f"{st}:backup/vzdump-{g['type']}-{vid}-{stamp}.{'vma' if g['type'] == 'qemu' else 'tar'}{ext}"
    notes = f.get("notes-template", "").replace("{{guestname}}", g["name"]).replace("{{vmid}}", str(vid))
    content.setdefault(st, []).append(dict(volid=volid, content="backup", format="vma.zst", size=int(g["maxdisk"] * 0.15), ctime=int(time.time()),
                                           vmid=vid, subtype=g["type"], notes=notes, protected=int(f.get("protected", 0))))
    return ok(add_task(node, "vzdump", vid))


async def set_config(request):
    vid = int(request.match_info["vmid"]); f = await form_of(request); cfg = guest_config(vid); g = guests[vid]
    print(f"[config {vid}] {f}", flush=True)
    for k in f.get("delete", "").split(","):
        if k: cfg.pop(k.strip(), None)
    for k, v in f.items():
        if k in ("delete", "digest"): continue
        cfg[k] = v
    if "name" in f: g["name"] = f["name"]
    if "hostname" in f: g["name"] = f["hostname"]
    if "cores" in f or "sockets" in f: g["maxcpu"] = int(cfg.get("cores", 1)) * int(cfg.get("sockets", 1))
    if "memory" in f: g["maxmem"] = int(f["memory"]) * 2**20
    return ok(None)


async def resize(request):
    vid = int(request.match_info["vmid"]); f = await form_of(request); cfg = guest_config(vid)
    print(f"[resize {vid}] {f}", flush=True)
    disk = f["disk"]; spec = cfg.get(disk, "")
    parts = spec.split(","); cur = next((p for p in parts if p.startswith("size=")), "size=32G")
    add = float(f["size"].lstrip("+").rstrip("G"))
    new = f"size={int(float(cur[5:].rstrip('G')) + add)}G"
    cfg[disk] = ",".join(new if p.startswith("size=") else p for p in parts)
    guests[vid]["maxdisk"] += int(add * 2**30)
    return ok(add_task(guests[vid]["node"], "resize", vid))


async def delete_guest(request):
    vid = int(request.match_info["vmid"]); g = guests.pop(vid)
    print(f"[delete {vid}] {dict(request.query)}", flush=True)
    return ok(add_task(g["node"], "qmdestroy" if g["type"] == "qemu" else "vzdestroy", vid))


# ---------------------------------------------------------------- firewall

fw_rules = {
    "cluster": [dict(type="in", action="ACCEPT", macro="SSH", source="192.0.2.0/24", enable=1, comment="admin LAN"),
                dict(type="in", action="ACCEPT", proto="tcp", dport="8006", enable=1, comment="web UI"),
                dict(type="group", action="webservers", enable=0)],
    "nodes/pve1/qemu/100": [dict(type="in", action="ACCEPT", macro="HTTPS", enable=1),
                            dict(type="in", action="ACCEPT", macro="HTTP", enable=1, log="info"),
                            dict(type="in", action="DROP", source="198.51.100.0/24", enable=1, comment="blocked range")],
}
fw_opts = {"cluster": dict(enable=1, policy_in="DROP", policy_out="ACCEPT")}


def fw_scope(request):
    t = request.match_info.get("tail", "")
    return t.strip("/")


def renumber(rules):
    for i, r in enumerate(rules): r["pos"] = i
    return rules


async def fw_rules_get(request):
    return ok(renumber(fw_rules.setdefault(fw_scope(request), [])))


async def fw_rules_post(request):
    rules = fw_rules.setdefault(fw_scope(request), []); f = await form_of(request)
    print(f"[fw {fw_scope(request)}] add {f}", flush=True)
    pos = int(f.pop("pos", 0)); rules.insert(min(pos, len(rules)), {k: (int(v) if k == "enable" else v) for k, v in f.items()})
    renumber(rules); return ok(None)


async def fw_rule_put(request):
    rules = renumber(fw_rules.setdefault(fw_scope(request), [])); pos = int(request.match_info["pos"]); f = await form_of(request)
    print(f"[fw {fw_scope(request)}] update {pos} {f}", flush=True)
    r = rules[pos]
    if "moveto" in f:
        to = int(f["moveto"]); rules.pop(pos); rules.insert(to if to < pos else to - 1, r)
    else:
        for k in f.get("delete", "").split(","):
            if k: r.pop(k, None)
        for k, v in f.items():
            if k not in ("delete", "digest"): r[k] = int(v) if k == "enable" else v
    renumber(rules); return ok(None)


async def fw_rule_delete(request):
    rules = renumber(fw_rules.setdefault(fw_scope(request), [])); rules.pop(int(request.match_info["pos"])); renumber(rules)
    return ok(None)


async def fw_opts_get(request):
    return ok(fw_opts.setdefault(fw_scope(request), dict(enable=0)))


async def fw_opts_put(request):
    f = await form_of(request); o = fw_opts.setdefault(fw_scope(request), {})
    print(f"[fw {fw_scope(request)}] options {f}", flush=True)
    o.update({k: (int(v) if v.isdigit() else v) for k, v in f.items() if k != "digest"}); return ok(None)


async def fw_groups(_):
    return ok([dict(group="webservers", comment="HTTP/HTTPS in"), dict(group="monitoring", comment="exporters")])


# ---------------------------------------------------------------- HA

ha_res = {"vm:100": dict(sid="vm:100", type="vm", state="started", group="prefer-pve1", max_restart=1, max_relocate=1, comment="web"),
          "vm:101": dict(sid="vm:101", type="vm", state="started", max_restart=2, max_relocate=1),
          "ct:200": dict(sid="ct:200", type="ct", state="ignored")}


async def ha_resources(_): return ok(list(ha_res.values()))


async def ha_add(request):
    f = await form_of(request); print(f"[ha] add {f}", flush=True)
    ha_res[f["sid"]] = dict(f, type=f["sid"].split(":")[0]); return ok(None)


async def ha_put(request):
    f = await form_of(request); sid = request.match_info["sid"]; print(f"[ha] {sid} {f}", flush=True)
    r = ha_res[sid]
    for k in f.get("delete", "").split(","):
        if k: r.pop(k, None)
    r.update({k: v for k, v in f.items() if k not in ("delete", "digest")}); return ok(None)


async def ha_delete(request):
    ha_res.pop(request.match_info["sid"], None); return ok(None)


async def ha_migrate(request):
    f = await form_of(request); sid = request.match_info["sid"]; vid = int(sid.split(":")[1])
    print(f"[ha] migrate {sid} -> {f}", flush=True)
    guests[vid]["node"] = f["node"]; return ok(None)


async def ha_status(_):
    out = [dict(id="quorum", type="quorum", node="pve1", status="OK", quorate=1),
           dict(id="master", type="master", node="pve1", status="pve1 (active, " + time.strftime("%a %b %d %H:%M:%S %Y") + ")"),
           dict(id="lrm:pve1", type="lrm", node="pve1", status="pve1 (active)"),
           dict(id="lrm:pve2", type="lrm", node="pve2", status="pve2 (idle)")]
    for sid, r in ha_res.items():
        vid = int(sid.split(":")[1]); g = guests.get(vid)
        st = r.get("state", "started")
        out.append(dict(id="service:" + sid, type="service", sid=sid, node=g["node"] if g else "?", state=st if st != "started" or (g and g["status"] == "running") else "starting",
                        crm_state=st, status=f"{sid} ({g['node'] if g else '?'}, {st})"))
    return ok(out)


async def ha_groups(_): return ok([dict(group="prefer-pve1", nodes="pve1:2,pve2:1"), dict(group="any")])


# ---------------------------------------------------------------- replication

repl = {"101-0": dict(id="101-0", guest=101, target="pve2", schedule="*/15", type="local", source="pve1", jobnum=0),
        "100-0": dict(id="100-0", guest=100, target="pve2", schedule="*/30", rate=50, comment="web", type="local", source="pve1", jobnum=0)}


async def repl_list(_): return ok(list(repl.values()))


async def repl_add(request):
    f = await form_of(request); print(f"[repl] add {f}", flush=True)
    repl[f["id"]] = dict(f, guest=int(f["id"].split("-")[0]), source=guests[int(f["id"].split("-")[0])]["node"]); return ok(None)


async def repl_put(request):
    f = await form_of(request); r = repl[request.match_info["id"]]; print(f"[repl] {r['id']} {f}", flush=True)
    for k in f.get("delete", "").split(","):
        if k: r.pop(k, None)
    r.update({k: v for k, v in f.items() if k not in ("delete", "digest")}); return ok(None)


async def repl_delete(request):
    repl.pop(request.match_info["id"], None); return ok(None)


async def repl_status(request):
    now = int(time.time()); out = []
    for r in repl.values():
        if r.get("source") != request.match_info["node"]: continue
        fail = r["id"] == "100-0"
        out.append(dict(id=r["id"], guest=r["guest"], last_sync=now - 600, next_sync=now + 300, duration=4.2, fail_count=2 if fail else 0,
                        error="command 'zfs snapshot' failed: dataset is busy" if fail else None, state="error" if fail else "ok"))
    return ok(out)


async def repl_now(request):
    print(f"[repl] schedule_now {request.match_info['id']}", flush=True); return ok(None)


async def repl_log(request):
    return ok([dict(n=1, t="2026-12-01 10:00:00 101-0: start replication job"), dict(n=2, t="2026-12-01 10:00:01 101-0: guest => VM 101"),
               dict(n=3, t="2026-12-01 10:00:04 101-0: end replication job")])


# ---------------------------------------------------------------- Ceph

ceph_flags = {"noout": False, "noscrub": False}
osd_in = {0: 1, 1: 1, 2: 1, 3: 1}


async def ceph_status(_):
    n_in = sum(osd_in.values())
    checks = {}
    if ceph_flags["noout"]: checks["OSDMAP_FLAGS"] = dict(severity="HEALTH_WARN", summary=dict(message="noout flag(s) set"))
    if n_in < 4: checks["PG_DEGRADED"] = dict(severity="HEALTH_WARN", summary=dict(message="Degraded data redundancy: 120/3600 objects degraded"))
    return ok(dict(health=dict(status="HEALTH_WARN" if checks else "HEALTH_OK", checks=checks),
                   pgmap=dict(num_pgs=129, bytes_used=1_400 * 2**30, bytes_total=7_200 * 2**30, read_bytes_sec=random.randint(2, 40) * 2**20,
                              write_bytes_sec=random.randint(1, 20) * 2**20, read_op_per_sec=random.randint(50, 400), write_op_per_sec=random.randint(20, 200),
                              pgs_by_state=[dict(state_name="active+clean", count=129 if n_in == 4 else 101)] + ([] if n_in == 4 else [dict(state_name="active+undersized+degraded", count=28)])),
                   osdmap=dict(num_osds=4, num_up_osds=4, num_in_osds=n_in)))


async def ceph_flags_get(_): return ok([dict(name=k, value=v, description=k) for k, v in ceph_flags.items()])


async def ceph_flag_put(request):
    f = await form_of(request); ceph_flags[request.match_info["flag"]] = f.get("value") in ("1", "true"); return ok(None)


async def ceph_osd(_):
    def osd(i, host):
        return dict(id=i, name=f"osd.{i}", type="osd", status="up", device_class="ssd", percent_used=18.5 + i * 2.1, total_space=1800 * 2**30,
                    **{"in": osd_in[i]})
    return ok(dict(root=dict(name="default", type="root", children=[
        dict(name="pve1", type="host", children=[osd(0, "pve1"), osd(1, "pve1")]),
        dict(name="pve2", type="host", children=[osd(2, "pve2"), osd(3, "pve2")])])))


async def ceph_osd_inout(request):
    osd_in[int(request.match_info["id"])] = 1 if request.match_info["dir"] == "in" else 0; return ok(None)


async def ceph_pool(_):
    return ok([dict(pool_name="vm-pool", size=3, min_size=2, pg_num=128, bytes_used=1_350 * 2**30, percent_used=0.19, crush_rule_name="replicated_rule"),
               dict(pool_name=".mgr", size=3, min_size=2, pg_num=1, bytes_used=2 * 2**20, percent_used=0.0, crush_rule_name="replicated_rule")])


async def ceph_mon(_):
    return ok([dict(name="pve1", host="pve1", addr="192.0.2.10:6789/0", quorum=1, ceph_version="18.2.4"),
               dict(name="pve2", host="pve2", addr="192.0.2.11:6789/0", quorum=1, ceph_version="18.2.4")])


def rrd_points(kind, key):
    now = int(time.time()) // 60 * 60; rnd = random.Random(hash(key) & 0xffff); out = []
    for i in range(70):
        t = now - (69 - i) * 60; wave = (1 + __import__("math").sin(i / 7)) / 2
        if kind == "node":
            d = nodes[key]
            out.append(dict(time=t, cpu=0.1 + 0.25 * wave + rnd.uniform(0, 0.05), iowait=0.01 + 0.03 * rnd.random(), loadavg=0.4 + 2 * wave,
                            memused=d["maxmem"] * (0.42 + 0.05 * wave), memtotal=d["maxmem"], netin=2e6 * wave + rnd.uniform(0, 5e5), netout=6e5 * wave + rnd.uniform(0, 2e5),
                            maxcpu=d["maxcpu"]))
        else:
            g = guests[key]; run = g["status"] == "running"
            out.append(dict(time=t, cpu=(0.05 + 0.5 * wave * rnd.random()) if run else 0, maxcpu=g["maxcpu"], mem=g["maxmem"] * (0.5 + 0.1 * wave) if run else 0,
                            maxmem=g["maxmem"], netin=(1e6 * wave + rnd.uniform(0, 3e5)) if run else 0, netout=(3e5 * wave) if run else 0,
                            diskread=(4e6 * rnd.random() ** 3) if run else 0, diskwrite=(1.5e6 * wave) if run else 0, disk=0, maxdisk=g["maxdisk"]))
    return out


async def node_rrd(request): return ok(rrd_points("node", request.match_info["node"]))
async def guest_rrd(request): return ok(rrd_points("guest", int(request.match_info["vmid"])))


DISKS = {
    "pve1": [dict(devpath="/dev/nvme0n1", model="Samsung SSD 990 PRO 2TB", serial="S7HENX0W123456", size=2000398934016, type="nvme", health="PASSED", wearout=97, rpm=0, used="ZFS"),
             dict(devpath="/dev/nvme1n1", model="Samsung SSD 990 PRO 2TB", serial="S7HENX0W654321", size=2000398934016, type="nvme", health="PASSED", wearout=96, rpm=0, used="ZFS"),
             dict(devpath="/dev/sda", model="WDC WD80EFZZ-68BTXN0", serial="WD-CA0000001", size=8001563222016, type="hdd", health="PASSED", wearout="N/A", rpm=5400, used="LVM")],
    "pve2": [dict(devpath="/dev/sda", model="Crucial CT1000MX500SSD1", serial="2240E6000001", size=1000204886016, type="ssd", health="PASSED", wearout=12, rpm=0, used="LVM"),
             dict(devpath="/dev/sdb", model="ST4000VN008-2DR166", serial="ZGY00001", size=4000787030016, type="hdd", health="FAILED", wearout="N/A", rpm=5980, used="ext4")],
}


async def node_disks(request): return ok(DISKS.get(request.match_info["node"], []))


async def disk_smart(request):
    dev = request.query.get("disk", ""); node = request.match_info["node"]
    d = next((x for x in DISKS.get(node, []) if x["devpath"] == dev), None)
    if d is None: return web.json_response({"data": None}, status=500, reason="no such disk")
    if d["type"] == "nvme":
        return ok(dict(health=d["health"], type="text", text=f"SMART/Health Information (NVMe Log 0x02)\nCritical Warning:                   0x00\nTemperature:                        {41 + int(dev[-3])*3} Celsius\nAvailable Spare:                    100%\nPercentage Used:                    {100 - d['wearout']}%\nPower On Hours:                     6,123\n"))
    temp = 33 if d["type"] == "hdd" else 38
    failed = d["health"] != "PASSED"
    pending = "8" if dev == "/dev/sda" and node == "pve1" else "0"   # pve1 sda: Caution (pending sectors)
    attrs = [
        dict(id="  1", name="Raw_Read_Error_Rate", value=100 if not failed else 41, worst=100 if not failed else 41, threshold=51 if failed else 6, fail="FAILING_NOW" if failed else "-", raw="0"),
        dict(id="  5", name="Reallocated_Sector_Ct", value=100, worst=100, threshold=10, fail="-", raw="0" if not failed else "1288"),
        dict(id="  9", name="Power_On_Hours", value=90, worst=90, threshold=0, fail="-", raw="21456" if d["type"] == "hdd" else "9310"),
        dict(id=" 12", name="Power_Cycle_Count", value=100, worst=100, threshold=0, fail="-", raw="57"),
        dict(id="194", name="Temperature_Celsius", value=100 - temp, worst=50, threshold=0, fail="-", raw=f"{temp} (Min/Max 18/49)"),
        dict(id="197", name="Current_Pending_Sector", value=100, worst=100, threshold=0, fail="-", raw=pending if not failed else "40"),
        dict(id="199", name="UDMA_CRC_Error_Count", value=200, worst=200, threshold=0, fail="-", raw="0")]
    if d["type"] == "ssd":
        attrs.append(dict(id="202", name="Percent_Lifetime_Remain", value=d["wearout"], worst=d["wearout"], threshold=1, fail="-", raw=str(100 - d["wearout"])))
    return ok(dict(health=d["health"], type="ata", attributes=attrs))


async def node_pci(request):
    n = request.match_info["node"]
    devs = [dict(id="0000:01:00.0", **{"class": "0x010802"}, vendor_name="Samsung Electronics Co Ltd", device_name="NVMe SSD Controller S4LV008[Pascal]"),
            dict(id="0000:05:00.0", **{"class": "0x020000"}, vendor_name="Intel Corporation", device_name="Ethernet Controller I226-V"),
            dict(id="0000:06:00.0", **{"class": "0x020000"}, vendor_name="Mellanox Technologies", device_name="MT27520 Family [ConnectX-3 Pro]")]
    if n == "pve1": devs.append(dict(id="0000:03:00.0", **{"class": "0x030000"}, vendor_name="NVIDIA Corporation", device_name="AD106 [GeForce RTX 4060 Ti]"))
    else: devs.append(dict(id="0000:00:02.0", **{"class": "0x030000"}, vendor_name="Intel Corporation", device_name="AlderLake-S GT1 [UHD Graphics 770]"))
    return ok(devs)


async def agent_cmd(request):
    vid = int(request.match_info["vmid"]); cmd = request.match_info["cmd"]
    if vid != 100 or guests[vid]["status"] != "running":
        return web.json_response({"data": None}, status=500, reason="QEMU guest agent is not running")
    if cmd == "get-osinfo":
        return ok({"result": {"id": "debian", "name": "Debian GNU/Linux", "pretty-name": "Debian GNU/Linux 12 (bookworm)", "kernel-release": "6.1.0-28-amd64", "machine": "x86_64"}})
    if cmd == "get-fsinfo":
        return ok({"result": [
            {"name": "sda1", "mountpoint": "/", "type": "ext4", "used-bytes": 21474836480, "total-bytes": 62277025792, "disk": []},
            {"name": "sdb1", "mountpoint": "/var/lib/docker", "type": "xfs", "used-bytes": 91268055040, "total-bytes": 214748364800, "disk": []},
            {"name": "sda15", "mountpoint": "/boot/efi", "type": "vfat", "used-bytes": 6291456, "total-bytes": 129718272, "disk": []}]})
    return ok({"result": {}})


# ---------------------------------------------------------------- fake node_exporter on :9100 (one per node address)

def node_exporter_text(node):
    amd = node == "pve1"; base = 52 if amd else 44; t = time.time()
    lines = ['node_hwmon_chip_names{chip="pci0000:00_0000:00:18_3",chip_name="k10temp"} 1' if amd else 'node_hwmon_chip_names{chip="platform_coretemp_0",chip_name="coretemp"} 1',
             'node_hwmon_chip_names{chip="nvme_nvme0",chip_name="nvme"} 1',
             'node_hwmon_chip_names{chip="platform_nct6775_656",chip_name="nct6798"} 1']
    cpu_chip = "pci0000:00_0000:00:18_3" if amd else "platform_coretemp_0"
    if amd:
        lines += [f'node_hwmon_temp_celsius{{chip="{cpu_chip}",sensor="temp1"}} {base + 6 * __import__("math").sin(t / 20) + random.uniform(-1, 1):.1f}',
                  f'node_hwmon_sensor_label{{chip="{cpu_chip}",label="Tctl",sensor="temp1"}} 1',
                  f'node_hwmon_temp_celsius{{chip="{cpu_chip}",sensor="temp3"}} {base - 8:.1f}',
                  f'node_hwmon_sensor_label{{chip="{cpu_chip}",label="Tccd1",sensor="temp3"}} 1']
    else:
        lines += [f'node_hwmon_temp_celsius{{chip="{cpu_chip}",sensor="temp1"}} {base + 4 * __import__("math").sin(t / 25):.1f}',
                  f'node_hwmon_sensor_label{{chip="{cpu_chip}",label="Package id 0",sensor="temp1"}} 1',
                  f'node_hwmon_temp_crit_celsius{{chip="{cpu_chip}",sensor="temp1"}} 100',
                  f'node_hwmon_temp_max_celsius{{chip="{cpu_chip}",sensor="temp1"}} 80']
        for c in range(4):
            lines += [f'node_hwmon_temp_celsius{{chip="{cpu_chip}",sensor="temp{c + 2}"}} {base - 2 + c:.1f}',
                      f'node_hwmon_sensor_label{{chip="{cpu_chip}",label="Core {c}",sensor="temp{c + 2}"}} 1']
    lines += ['node_hwmon_temp_celsius{chip="nvme_nvme0",sensor="temp1"} 41',
              'node_hwmon_sensor_label{chip="nvme_nvme0",label="Composite",sensor="temp1"} 1',
              'node_hwmon_temp_crit_celsius{chip="nvme_nvme0",sensor="temp1"} 84.85',
              'node_hwmon_temp_celsius{chip="platform_nct6775_656",sensor="temp1"} 36',
              'node_hwmon_sensor_label{chip="platform_nct6775_656",label="SYSTIN",sensor="temp1"} 1',
              f'node_hwmon_fan_rpm{{chip="platform_nct6775_656",sensor="fan2"}} {random.randint(780, 830)}',
              'node_hwmon_sensor_label{chip="platform_nct6775_656",label="CPU fan",sensor="fan2"} 1']
    ncpu = nodes[node]["maxcpu"]
    for c in range(ncpu):
        lines.append(f'node_cpu_scaling_frequency_hertz{{cpu="{c}"}} {random.uniform(2.9e9, 5.4e9 if amd else 4.6e9):.0f}')
        lines.append(f'node_cpu_scaling_frequency_max_hertz{{cpu="{c}"}} {5.7e9 if amd else 4.8e9:.0f}')
    return "\n".join(lines) + "\n"


async def node_exporter(request):
    host = request.host.split(":")[0]
    node = next((n for n, ip in NODE_IPS.items() if ip == host), "pve1")
    return web.Response(text=node_exporter_text(node), content_type="text/plain")


async def node_exporter_start(app):
    ex = web.Application(); ex.router.add_get("/metrics", node_exporter)
    runner = web.AppRunner(ex); await runner.setup()
    await web.TCPSite(runner, "0.0.0.0", int(os.environ.get("NODE_EXPORTER_PORT", 9100))).start()
    app["node_exporter"] = runner


def add_manage_routes(r, p):
    r.add_get(p + "/nodes/{node}/rrddata", node_rrd)
    r.add_get(p + "/nodes/{node}/{type:qemu|lxc}/{vmid}/rrddata", guest_rrd)
    r.add_get(p + "/nodes/{node}/disks/list", node_disks)
    r.add_get(p + "/nodes/{node}/disks/smart", disk_smart)
    r.add_get(p + "/nodes/{node}/hardware/pci", node_pci)
    r.add_get(p + "/nodes/{node}/qemu/{vmid}/agent/{cmd}", agent_cmd)
    r.add_get(p + "/cluster/nextid", nextid)
    r.add_get(p + "/nodes/{node}/storage", node_storage)
    r.add_get(p + "/nodes/{node}/storage/{storage}/content", storage_content)
    r.add_delete(p + "/nodes/{node}/storage/{storage}/content/{volid:.+}", storage_content_delete)
    r.add_get(p + "/nodes/{node}/network", node_network)
    r.add_post(p + "/nodes/{node}/vzdump", vzdump)
    r.add_post(p + "/nodes/{node}/termproxy", termproxy)
    r.add_post(p + "/nodes/{node}/{type:qemu|lxc}", create_guest)
    r.add_post(p + "/nodes/{node}/{type}/{vmid}/clone", clone_guest)
    r.add_post(p + "/nodes/{node}/{type}/{vmid}/migrate", migrate_guest)
    r.add_post(p + "/nodes/{node}/{type}/{vmid}/termproxy", termproxy)
    r.add_put(p + "/nodes/{node}/{type}/{vmid}/config", set_config)
    r.add_post(p + "/nodes/{node}/{type}/{vmid}/config", set_config)
    r.add_put(p + "/nodes/{node}/{type}/{vmid}/resize", resize)
    r.add_delete(p + "/nodes/{node}/{type:qemu|lxc}/{vmid:\\d+}", delete_guest)
    r.add_get(p + "/{tail:.*}/firewall/rules", fw_rules_get)
    r.add_post(p + "/{tail:.*}/firewall/rules", fw_rules_post)
    r.add_put(p + "/{tail:.*}/firewall/rules/{pos}", fw_rule_put)
    r.add_delete(p + "/{tail:.*}/firewall/rules/{pos}", fw_rule_delete)
    r.add_get(p + "/{tail:.*}/firewall/options", fw_opts_get)
    r.add_put(p + "/{tail:.*}/firewall/options", fw_opts_put)
    r.add_get(p + "/cluster/firewall/groups", fw_groups)
    r.add_get(p + "/cluster/ha/resources", ha_resources)
    r.add_post(p + "/cluster/ha/resources", ha_add)
    r.add_put(p + "/cluster/ha/resources/{sid}", ha_put)
    r.add_delete(p + "/cluster/ha/resources/{sid}", ha_delete)
    r.add_post(p + "/cluster/ha/resources/{sid}/migrate", ha_migrate)
    r.add_post(p + "/cluster/ha/resources/{sid}/relocate", ha_migrate)
    r.add_get(p + "/cluster/ha/status/current", ha_status)
    r.add_get(p + "/cluster/ha/groups", ha_groups)
    r.add_get(p + "/cluster/replication", repl_list)
    r.add_post(p + "/cluster/replication", repl_add)
    r.add_put(p + "/cluster/replication/{id}", repl_put)
    r.add_delete(p + "/cluster/replication/{id}", repl_delete)
    r.add_get(p + "/nodes/{node}/replication", repl_status)
    r.add_post(p + "/nodes/{node}/replication/{id}/schedule_now", repl_now)
    r.add_get(p + "/nodes/{node}/replication/{id}/log", repl_log)
    r.add_get(p + "/cluster/ceph/status", ceph_status)
    r.add_get(p + "/cluster/ceph/flags", ceph_flags_get)
    r.add_put(p + "/cluster/ceph/flags/{flag}", ceph_flag_put)
    r.add_get(p + "/nodes/{node}/ceph/osd", ceph_osd)
    r.add_post(p + "/nodes/{node}/ceph/osd/{id}/{dir:in|out}", ceph_osd_inout)
    r.add_get(p + "/nodes/{node}/ceph/pool", ceph_pool)
    r.add_get(p + "/nodes/{node}/ceph/mon", ceph_mon)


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
                     "disks": [{"name": "Drive 1", "device": "/dev/sata1", "model": "WD80EFZZ", "serial": "WD-1", "size_total": str(8001563222016), "temp": 36, "status": "normal", "smart_status": "normal", "isSsd": False},
                               {"name": "Drive 2", "device": "/dev/sata2", "model": "WD80EFZZ", "serial": "WD-2", "size_total": str(8001563222016), "temp": 37, "status": "normal", "smart_status": "normal", "isSsd": False},
                               {"name": "Drive 3", "device": "/dev/sata3", "model": "ST8000VN004", "serial": "ZA-3", "size_total": str(8001563222016), "temp": 39, "status": "normal", "smart_status": "normal", "isSsd": False},
                               {"name": "M.2 Drive 1", "device": "/dev/nvme0n1", "diskType": "M.2 NVMe", "model": "SNV2S1000G", "size_total": str(1000204886016), "temp": 48, "status": "normal", "smart_status": "normal", "isSsd": True,
                                "remain_life": {"trustable": True, "value": 91}}]})
    if api == "SYNO.Storage.CGI.Smart":
        dev = q.get("device", "")
        hours = {"/dev/sata1": 31876, "/dev/sata2": 31870, "/dev/sata3": 12044, "/dev/nvme0n1": 8211}.get(dev, 100)
        realloc = "24" if dev == "/dev/sata3" else "0"
        return syno({"smartInfo": [{"id": "5", "name": "Reallocated_Sector_Ct", "current": "100", "worst": "100", "threshold": "10", "raw": realloc, "status": "OK"},
                                   {"id": "9", "name": "Power_On_Hours", "current": "62", "worst": "62", "threshold": "0", "raw": str(hours), "status": "OK"},
                                   {"id": "194", "name": "Temperature_Celsius", "current": "60", "worst": "50", "threshold": "0", "raw": "36", "status": "OK"}]})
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
        'windows_diskdrive_info{caption="Samsung SSD 870 EVO 500GB",device_id="\\\\\\\\.\\\\PHYSICALDRIVE0",model="Samsung SSD 870 EVO 500GB"} 1',
        'windows_diskdrive_size_bytes{device_id="\\\\\\\\.\\\\PHYSICALDRIVE0"} 500105249280',
        'windows_diskdrive_status{device_id="\\\\\\\\.\\\\PHYSICALDRIVE0",status="OK"} 1',
        'windows_diskdrive_status{device_id="\\\\\\\\.\\\\PHYSICALDRIVE0",status="Pred Fail"} 0',
        'windows_diskdrive_info{caption="ST4000NM000A",device_id="\\\\\\\\.\\\\PHYSICALDRIVE1",model="ST4000NM000A"} 1',
        'windows_diskdrive_size_bytes{device_id="\\\\\\\\.\\\\PHYSICALDRIVE1"} 4000787030016',
        'windows_diskdrive_status{device_id="\\\\\\\\.\\\\PHYSICALDRIVE1",status="OK"} 1',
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
        f'windows_thermalzone_temperature_celsius{{name="\\_TZ.CPUZ"}} {random.uniform(47, 53):.1f}',
        f'windows_thermalzone_temperature_celsius{{name="\\_TZ.SYSZ"}} {random.uniform(33, 35):.1f}',
        *[f'windows_cpu_core_frequency_mhz{{core="0,{c}"}} {random.uniform(2800, 4400):.0f}' for c in range(8)],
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
    add_manage_routes(r, p)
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
    app.on_startup.append(node_exporter_start)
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
