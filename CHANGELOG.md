# Changelog

Shown in the app under *About › What's new*. Add a section here for every new version: `## version (date)`, then one `- ` line per change.

## 1.9.0 (2026-12-30)
- Drive health, CrystalDiskInfo style: every physical drive gets a Good / Caution / Bad – replace badge with power-on hours, temperature and SSD life. Hover a drive for the full report.
- Tiles turn WARNING and say why when a drive has bad sectors, a failed SMART test, high wear or too much heat.
- Works for Proxmox VE, Synology and Windows servers. windows_exporter tiles show Windows' own OK / Pred Fail verdict.
- New About page with the version, what's new and links to GitHub.

## 1.8.0 (2026-12-01)
- Android app with a phone layout, touch console and on-screen key bar.
- Export for phone: move your logins and homelab tiles from Windows to the phone.

## 1.7.2 (2026-12-01)
- Tiles on port 8006 saved with the wrong type are turned into Proxmox VE tiles automatically.

## 1.7.1 (2026-12-01)
- Proxmox VE service type for the Overview: nodes, guests and storage.

## 1.7.0 (2026-12-01)
- Temperatures, Hardware and Disks tiles.
- More detailed Summary with last-hour charts and guest filesystems.
- Console resolution picker and view modes.

## 1.6.0 (2026-12-01)
- Create, clone, migrate, back up, restore and delete guests, and edit their hardware.
- Text terminal with copy and paste for containers and node shells.
- Firewall, HA, replication and Ceph views.
- Faster console (Tight and ZRLE encodings).

## 1.5.1 (2026-12-01)
- First public version, renamed from Proxmox Desk to Homelab Desk.
