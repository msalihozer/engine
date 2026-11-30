# Broadcast Engine Control & Telemetry Protocol (v1)

## 1. Control Channel (TCP Length-Prefixed JSON-RPC)

- **Transport:** Persistent TCP connection (default `127.0.0.1:9550`, configurable for LAN MCR / Master-Backup).
- **Framing:** `[4-byte uint32 big-endian payload length][UTF-8 JSON payload]`
- **Max message size:** 4 MB.

### Request Envelope
```json
{
  "id": 1,
  "method": "transport.play",
  "params": {}
}
```

### Response Envelope
```json
{
  "id": 1,
  "ok": true,
  "result": {},
  "error": ""
}
```

### Supported Methods

| Method | Description | Params |
| :--- | :--- | :--- |
| `system.ping` | Health check / latency check | `{}` |
| `system.get_status` | Full engine telemetry, transport, hardware, ingest, VU meters, playlist summary | `{}` |
| `system.get_logs` | Recent structured log entries | `{ "limit": 100 }` |
| `clips.list` | Scan configured `clips_directory` (e.g. `D:\Clips`) and return MXF metadata | `{ "rescan": true }` |
| `playlist.get` | Return full active rundown/playlist | `{}` |
| `playlist.add_clip` | Append clip to rundown | `{ "path": "D:\\Clips\\spot1.mxf", "in_frame": 0, "out_frame": -1, "loop": false }` |
| `playlist.add_live` | Append Live SDI pass-through item to rundown | `{ "title": "LIVE SDI IN", "duration_frames": 0 }` |
| `playlist.remove` | Remove item by ID | `{ "item_id": "..." }` |
| `playlist.move` | Reorder item to new index | `{ "item_id": "...", "to_index": 0 }` |
| `playlist.clear` | Clear non-playing items (or all if stopped) | `{}` |
| `transport.cue` | Pre-roll specific playlist item | `{ "item_id": "..." }` |
| `transport.play` | Start / resume playout | `{}` |
| `transport.pause` | Hold current frame (freeze/black) | `{}` |
| `transport.stop` | Stop playout (switches to failsafe/black) | `{}` |
| `transport.next` | Instant frame-accurate cut to Next/Cued item | `{}` |
| `transport.take_live` | Toggle Live SDI pass-through on/off | `{ "enabled": true }` |
| `transport.emergency_slate` | Force Emergency Failsafe Bars/Slate | `{ "enabled": true }` |
| `ingest.start` | Start MXF OP1a XDCAM HD422 recording | `{ "source": "sdi_in" \| "program", "prefix": "INGEST", "segment_minutes": 60 }` |
| `ingest.stop` | Gracefully finalize MXF file(s) and stop recording | `{}` |
| `hardware.set_bypass` | Engage/release hardware SDI bypass relay (AJA) | `{ "enabled": true }` |

## 2. Live Preview Shared Memory (`Local\BroadcastEngine_Preview_v1`)

Zero-copy double-buffered memory-mapped structure updated at 25 fps:
- Fixed 256-byte header (`magic = 0x42435056`, `version = 1`, `width`, `height`, `active_slot`, `frame_seq`, `program_tc`, `sdi_in_tc`, `program_vu[16]`, `sdi_in_vu[16]`, `flags`)
- Slot 0 & Slot 1: `Program BGRA (640x360x4)` + `SDI In BGRA (640x360x4)`
- Total size: ~3.7 MB — read lock-free via atomic `active_slot` & `frame_seq` verification.
