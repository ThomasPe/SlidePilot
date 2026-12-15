# Reflecta DigitDia 6000 & PIE Scanner Family — Complete Windows Protocol Specification

Reverse-engineered from `CVX5_Windows_5.16.75.msi` (CyberView X 5.16.75, Pacific Image Electronics), extracted to `extracted/`.

> [!NOTE]
> Every USB ID, Windows `usbscan.sys` IOCTL, bridge register, SCSI CDB, byte offset, DPI table, line header tag, and shading formula below was **directly observed** in static analysis of `PIEScanner.inf`, `DD6000.dll`, `MF5000.dll`, `PF7250PRO3.dll`, `PS008.dll`, and `CyberViewX.exe`. Inferences and remaining unknowns are called out explicitly in Section 9.

---

## 1. Multi-Model PIE Scanner Architecture (Windows)

All four hardware plugins shipped in CyberView X share the **exact same internal architecture**: a single `ScannerDeviceIO(cmd_id, arg)` dispatcher sitting on top of `CAspiemu` (SCSI command emulator) and `CUSBInterface` (USB bridge transport).

| CyberView X Plugin | Kernel Driver | USB VID / PID | Covered Models (Observed in `.inf` & Plugin Logs) |
| :--- | :--- | :--- | :--- |
| `DD6000.dll` / `_x64` | Windows inbox `usbscan.sys` | `0x05E3` / `0x0142` | **DigitDia 5000** (`0x2F`), **DigitDia 6000** (`0x3A`), **PowerSlide 5000** (`0x3C`), **DigitDia 7000** (`0x55`) |
| `PF7250PRO3.dll` / `_x64` | Windows inbox `usbscan.sys` | `0x05E3` / `0x0144` | RPS 7200, PrimeFilm 3650 Pro3, 7250 Pro3, PFX-AFL |
| `MF5000.dll` / `_x64` | Windows inbox `usbscan.sys` | `0x05E3` / `0x0143`, `0x0145`, `0x0146` | MF 5000 (120 film), CS 7200 / PS 7200, PF 3650U / 7250U, PFX / PFXE, PS 4000 |
| `PS008.dll` | Cypress `cyusb3.sys` | `0x04B4` (Cypress FX3) | FastSlide 3650 (USB 3.0) — still uses `CAspiemu` SCSI layer! |

**Design takeaway for a multi-model Windows driver**:
Implement **one** clean `UsbscanTransport` talking directly to Windows' inbox `usbscan.sys` (`\\.\Usbscan0`..`\\.\Usbscan15`) — no Zadig, no unsigned drivers, no WIA/TWAIN dependencies — and put a `ScannerModelProfile` table keyed by `(VID, PID, INQUIRY[0x74..0x75])` above the shared PIE SCSI-over-USB layer.

```mermaid
flowchart TD
    App["Your Modern App / CLI / GUI (64-bit Rust / C# / C++)"]
    Model["Model Profiles<br/>DD6000 (0x3A) | DD5000 (0x2F) | DD7000 (0x55) | MF5000 | RPS7200"]
    Img["Image Pipeline<br/>RR/GG/BB/II Line Demux -> CCD Offset Ring Buffer -> Q4.12 Shading -> 16-bit TIFF + IR"]
    SCSI["PIE SCSI-2 Command Layer<br/>INQUIRY, MODE SELECT, SCAN, READ, D1/DD Slide Control, D7/DC Calibration"]
    Bridge["Genesys Logic USB-SCSI Bridge<br/>Knock(0x30/0x00/0xE0), Phase State Machine (0x84), 0xFFF0 Chunked Bulk"]
    Win["Windows Native usbscan.sys Transport<br/>CreateFileW(\\.\UsbscanN) + DeviceIoControl + ReadFile/WriteFile"]

    App --> Model --> SCSI --> Bridge --> Win
    SCSI --> Img --> App
```

---

## 2. Windows Native `usbscan.sys` Transport Layer

`PIEScanner.inf` binds `USB\Vid_05e3&Pid_0142` directly to Microsoft's inbox `usbscan.sys`. You do **not** need `PIEWiaScnr.dll` or `CyberViewX.ds` at all.

### 2.1 Opening & Discovering Scanners (`0x1002F860–0x1002F918`)

1. Probe `\\.\Usbscan0` through `\\.\Usbscan15` with:
   ```c
   HANDLE h = CreateFileW(L"\\\\.\\Usbscan0",
                          GENERIC_READ | GENERIC_WRITE,
                          FILE_SHARE_READ | FILE_SHARE_WRITE,
                          NULL, OPEN_EXISTING, 0, NULL);
   ```
2. Query the USB device descriptor via `IOCTL_GET_DEVICE_DESCRIPTOR` (`0x80002018`, output buffer = 8 bytes):
   ```c
   typedef struct {
       uint16_t idVendor;   // 0x05E3 (Genesys Logic)
       uint16_t idProduct;  // 0x0142 (DigitDia 5000/6000/7000)
       uint16_t bcdDevice;
       uint16_t reserved;
   } USBSCAN_DEVICE_DESCRIPTOR;
   ```

### 2.2 The Only 4 `DeviceIoControl` IOCTLs Used (`DD6000.dll` verified)

```c
#define IOCTL_GET_VERSION           0x80002000
#define IOCTL_READ_REGISTERS        0x8000200C
#define IOCTL_WRITE_REGISTERS       0x80002010
#define IOCTL_GET_DEVICE_DESCRIPTOR 0x80002018

// 16 bytes on 32-bit, 24 bytes on 64-bit (check pointer alignment in 64-bit!)
typedef struct _IO_BLOCK {
    uint32_t uOffset;   // Bridge register / USB wValue
    uint32_t uLength;   // Byte count (wLength)
    uint8_t* pbyData;   // Data pointer
    uint32_t uIndex;    // USB wIndex (0, except 0x10 for wValue=0x8C)
} IO_BLOCK;
```

* **`WriteReg(uOffset, data, len, uIndex=0)`**: `DeviceIoControl(h, 0x80002010, &blk, sizeof(blk), NULL, 0, &ret, NULL)`
* **`ReadReg(uOffset, out, len, uIndex=0)`**: `DeviceIoControl(h, 0x8000200C, &blk, sizeof(blk), out, len, &ret, NULL)`
* **Bulk IN**: `ReadFile(h, buf, chunk_len, &read, NULL)`
* **Bulk OUT**: `WriteFile(h, buf, chunk_len, &written, NULL)`

> [!IMPORTANT]
> **64-bit `IO_BLOCK` note**: Because `pbyData` is a pointer, in 64-bit builds `sizeof(IO_BLOCK)` is 24 bytes (with 8-byte alignment for `pbyData`, matching Windows WDK `<usbscan.h>`). `usbscan.sys` natively handles both 32-bit and 64-bit `IO_BLOCK` structs (as used by `DD6000_x64.dll`).

---

## 3. Genesys Logic USB-to-SCSI Bridge Protocol

Observed in `CUSBInterface` (`0x1002D000–0x1002FB90` and `0x1002E6A0`).

### 3.1 Bridge Registers (`IO_BLOCK.uOffset`)

| `uOffset` | Dir | Length | Function |
| :--- | :--- | :--- | :--- |
| `0x82` | OUT | 8 B | **Bulk Transfer Framing Header**: `[uint32_le dir, uint32_le chunk_len]` (`dir = 0` for Bulk IN, `dir = 1` for Bulk OUT) |
| `0x84` | IN | 1 B | **SCSI Bus Phase / Status Register** |
| `0x85` | OUT | 1 B | **SCSI CDB / Small Data-OUT Register** (1 byte per IOCTL) |
| `0x86` | IN | 1 B | Single-byte bridge register read (`0x1002D180`) |
| `0x87` | OUT | 1 B | **Bridge Strobe / Control** (`0x04`, `0x05`) |
| `0x88` | OUT | 1 B | **Bridge Knock / Attention Port** |
| `0x8C` | OUT | 1 B | **USB 2.0 High-Speed Init**: `uIndex = 0x10`, `data = [0x84]` (`0x1002FB62`) |
| `0x8E` | IN | 1 B | **USB Speed Check**: `(val & 0x08) != 0` -> USB 2.0; `== 0` -> USB 1.1 (`0x1002D680`, `0x1001BD44`) |

### 3.2 Knock Sequences & Device Open Handshake

```text
Knock(mode):
  WriteReg(0x88, [0xFF]) -> [0xAA] -> [0x55] -> [0x00] -> [0xFF] -> [0x87] -> [0x78] -> [mode]
  WriteReg(0x87, [0x05])
  WriteReg(0x87, [0x04])
  WriteReg(0x88, [0xFF])
```

**On open (`0x1002F933–0x1002FB8A`)**:
1. `WriteReg(0x87, [0x04])`
2. `Knock(0x30)` **twice** (reset / deselect)
3. `Knock(0x00)` **once** (select)
4. Issue SCSI `INQUIRY` (`12 00 00 00 A4 00`, 164 bytes IN) -> verify `inquiry[0x78..0x7A] == "PIE"`.
5. For USB 2.0 devices: `WriteReg(uOffset=0x8C, uIndex=0x10, data=[0x84])`, then read `0x8E` to verify speed.

### 3.3 Mandatory `0xFFF0` (65,520-Byte) Bulk Chunking (`0x1002D2E0` & `0x1002E6A0`)

**Both Bulk IN and Bulk OUT MUST be split into chunks of at most `0xFFF0` (65,520) bytes!**
For every chunk:
* **Bulk IN (`ChunkedBulkRead`)**:
  1. `WriteReg(0x82, [uint32_le(0), uint32_le(chunk_len)])`
  2. `ReadFile(h, dst, chunk_len)`
* **Bulk OUT (`ChunkedBulkWrite`)**:
  1. `WriteReg(0x82, [uint32_le(1), uint32_le(chunk_len)])`
  2. `WriteFile(h, src, chunk_len)`

### 3.4 SCSI Command Execution State Machine (`0x1002F380`)

1. **Attention**: Call `Knock(0xE0)`.
2. **Send 6-byte CDB**: Write `cdb[0..5]` byte-by-byte via `WriteReg(0x85, &cdb[i], 1)`.
3. **Read Phase**: `phase = ReadReg(0x84)`.
   * `phase == 0x01` (**DATA IN**):
     * Execute `ChunkedBulkRead(buf, len)`.
     * Poll `phase = ReadReg(0x84)` until `phase == 0x03` (up to 6 retries, `500 ms` sleep between retries).
   * `phase == 0x00` (**DATA OUT**):
     * If `len < 256`: send every byte via `WriteReg(0x85, &buf[i], 1)`.
     * If `len >= 256`: send `buf[0]` via `WriteReg(0x85, &buf[0], 1)`, then `ChunkedBulkWrite(buf + 1, len - 1)`.
     * **Required mechanical/firmware sleeps**:
       * If `cdb[0] == 0xE5`: sleep `1000 ms`.
       * If `cdb[0] == 0xD1` with `payload[0] == 0x40` (Reload Magazine / Reset): sleep `6000 ms` after DATA OUT and `4000 ms` after STATUS phase (`0x100154C4`, `0x1002F55B`, `0x1002F5ED`).
     * Read `phase = ReadReg(0x84)` (expect `0x03`).
   * `phase == 0x03` (**STATUS**): No data phase.
4. **Read SCSI Status**: `status = ReadReg(0x84)`.
   * `0x00` (`GOOD`): Done.
   * `0x08` (`BUSY`): Sleep (`1500 ms` normal, or `1 ms` during bulk image streaming `0x10031DF4`) and **retry from Step 1**.
   * `0x02` (`CHECK CONDITION`): Issue **`REQUEST SENSE`** (`03 00 00 00 0E 00`, 14 bytes IN) via Steps 1–4. Extract `sense_key = sense[2]`, `asc = sense[12]`, `ascq = sense[13]`.
   * **Protocol Desync Recovery (`0x10030F2D`)**: Write `0x00`, `0x01`, `0x02` to `0x88`, then call `Knock(0x30)`.

---

## 4. Complete DigitDia 6000 SCSI Command Reference

All CDBs are 6 bytes. 24-bit transfer counts in `CDB[2..4]` are **big-endian**; data payload integers are **little-endian**.

### 4.1 Discovery, Geometry & Scan Control

#### `0x00` — `TEST UNIT READY` (No Data)
* **CDB**: `00 00 00 00 00 00`
* **Usage**: Poll every `1000 ms` while `status == 0x08` (`BUSY`) or Sense is `(Key=0x02, ASC=0x04, ASCQ=0x01)` ("becoming ready"). (`0x1000ECE0`)

#### `0x12` — `INQUIRY` (164 Bytes IN)
* **CDB**: `12 00 00 00 A4 00`
* **Observed Response Layout (`0x10018BA0`, `0x1000EE55`)**:
  * `0x08..0x0F` (8 B): Vendor ASCII
  * `0x10..0x1F` (16 B): Product ASCII
  * `0x20..0x23` & `0x60..0x63` (4 B): Firmware Version ASCII (`%c%c%c%c`)
  * `0x24..0x25` (`u16_le`): **Max Optical DPI** (`5000` on DigitDia 6000, `3600` on DD5000, `5000`/`10000` on DD7000)
  * `0x2A..0x2B` (`u16_le`): **Max Optical Scan Width** in optical pixels (`0x1000EE83`)
  * `0x35` (`u8`): Hardware revision / flag (`[ebx+0x1C1] == 8` special DD6000 flag @ `0x10018E5C`)
  * `0x64` (`u8`): Capability / calibration mode bits (`& 0x0A`, `& 0x06` -> written into `MODE SELECT` byte 12 @ `0x10018E20`)
  * `0x74..0x75` (`u16_le`): **PIE Model ID** (`0x2F`=DD5000, `0x3A`=**DD6000**, `0x3C`=PowerSlide 5000, `0x55`=DD7000)
  * `0x78..0x7A` (3 B): Signature `"PIE"` (`50 49 45`)

* **Valid DPI Tables per Model (`0x10018BC8–0x10018C93`)**:
  * **DigitDia 6000 (`0x3A`)**: `250, 500, 1000, 2500, 5000` DPI
  * **DigitDia 5000 (`0x2F`)**: `300, 600, 900, 1200, 1800, 2400, 3600` DPI
  * **DigitDia 7000 (`0x55`, 10k DPI)**: `250, 500, 1000, 2500, 5000, 7500, 10000` DPI
  * **PowerSlide 5000 (`0x3C`)**: `320, 400, 800, 1600, 3200, 6400` DPI

#### `0x0A` — `WRITE` (PIE Subcommands, Variable OUT)
* **CDB**: `0A 00 00 00 <len> 00`
* Payload starts with `[u16_le subcmd, u16_le payload_len]`:
  1. **`0x0012` — Set Scan Frame (14 B total, `0x1000EE20`)**:
     `[0x0012, 0x000A, 0x0080, u16_le x0, u16_le y0, u16_le x1, u16_le y1]`
     * Coordinates are in **optical DPI pixels**: `px = (uint16_t)(inches * inquiry.max_optical_dpi)`, clamped to `inquiry.max_scan_width`.
  2. **`0x0013` — Set Per-Channel Exposure (8 B total, sent 3x for R/G/B, `0x1000F1A0`)**:
     `[0x0013, 0x0004, u8 channel, 0x00, u16_le exposure]` (`channel`: `0x02`=R, `0x04`=G, `0x08`=B)
  3. **`0x0014` — Set Per-Channel Highlight/Shadow (8 B total, sent 3x for R/G/B, `0x1000F380`)**:
     `[0x0014, 0x0004, u8 channel, 0x00, 0x64, u8 shadow]`
     * **Live-verified on DD6000 FW 1.16**: Highlight is `0x64` (100%); `shadow` must be `< highlight` (use `0x00` — sending `100` fails with Sense `05/26/89`).
  4. **`0x0017` — Set Scan Option / Multi-Sample Count (6 B total, `0x10022F16`)**:
     `[0x0017, 0x0002, u8 count_or_opt, 0x00]` (`0x01` for normal 1x scan; `0x02` enables 2x hardware multi-sampling on DD6000 -> `2× RGB + 1× IR` = 7 channel-lines/row).
  5. **`0x0095` — Request Hardware Parameter Block (6 B total, `0x1000F560`)**:
     `[0x0095, 0x0000, 0x0000]` -> sleep `500 ms` -> `0x08` READ of `0x80` (128) bytes.
     * **Live-verified calibration descriptor layout (DD6000 FW 1.16)**: `[5] = entry_size` (6), `[6] = entry_count` (4), followed by 6-byte entries starting at offset `8`: `[+0] type (0x00/0x08/0x10/0x20)`, `[+1] sendBits`, `[+2] receiveBits`, `[+3] nLines` (`20`), `[+4..+5] pixelsPerLine (u16_le)` (`7383`).

#### `0x15` — `MODE SELECT` (16 Bytes OUT, `0x1001B980`, `0x10022E66–0x10022FC3`)
* **CDB**: `15 00 00 00 10 00`
* **Exact 16-Byte Payload**:

| Offset | Type | Value / Meaning |
| :--- | :--- | :--- |
| `0` | `u8` | `0x00` |
| `1` | `u8` | `0x0F` (remaining length = 15) |
| `2..3` | `u16_le` | **Target DPI** (must be in model's DPI table, e.g. `250`, `500`, `1000`, `2500`, `5000` for DD6000) |
| `4` | `u8` | **Color Channel Mask**: `0x80` = **RGB (3-ch)**, `0x90` = **RGB + IR (4-ch / Digital ICE)** |
| `5` | `u8` | **Bit Depth**: `0x04` = **8-bit/channel**, `0x20` = **16-bit/channel** |
| `6` | `u8` | **Packing Format**: `0x04` = **Line-indexed (self-tagged `RR`/`GG`/`BB`/`II` lines)**, `0x01` = pixel-packed (used for autofocus) |
| `7..8` | `u16_le` | `0x0100` (bytes `0x00, 0x01` -> little-endian 16-bit samples!) |
| `9` | `u8` | **Quality / Calibration Skip**: `0x00` = Preview/Fast, `0x01` = Normal/Quality; **bit 3 (`| 0x08`) = `skipCalibration`** (verified on DD6000 FW 1.16: skips emitting shading calibration lines after `0x1B`) |
| `10` | `u8` | **Mode Flags**: `0x00` normal, `| 0x04` = **Hardware Multi-Exposure** (verified on DD6000 FW 1.16: emits 10 channel-lines/row = `RR/GG/BB` + `R1/G1/B1` + `R2/G2/B2` + `II`), `0x08` = AutoFocus (unused on fixed-focus DD6000) |
| `11` | `u8` | `0x00` |
| `12` | `u8` | **Calibration / Hardware Mode Bits**: initialized from `INQUIRY[0x64]` (`0x00`/`0x02`/`0x06`/`0x12`), bit 0 (`0x01`) = calibration pass |
| `13` | `u8` | `0x80` (threshold = 128) |
| `14` | `u8` | **Scan Direction & Passes**: `0x10 | passes` (forward scan) or `0x20 | passes` (reverse/backscan) |
| `15` | `u8` | `0x00` |

#### `0x1B` — `SCAN` (No Data)
* **Start scan**: `1B 00 00 00 01 00` (`0x1001FA28`)
  * **Live-verified Sense codes**: `02/04/01` = warming up (retry after ~3 s); **`06/82/00` = calibration disable not granted (`MUST_CALIBRATE`)** — host must run the calibration phase even if `skipCalibration` was requested!
* **Stop / Park**: `1B 00 00 00 00 00` (`0x1000F7D0`)

#### `0x18` — `READ_CCD_MASK` (`SCSI_COPY`, `widthPx` Bytes IN, live-verified on DD6000 FW 1.16)
* **CDB**: `18 00 <be24 cal_width_px> 00` (e.g. `7383` bytes from `Block95`)
* **Response**: Active-pixel CCD mask (`0x00` = active pixel at current DPI, `0x70` = skipped). Used to subsample the full-width 7383-px Q4.12 shading table to any lower DPI (`250`/`500`/`1000`/`2500`).

#### `0x0F` — `GET_PARAM` (18 Bytes IN, `0x1000F6E0`, live-verified on DD6000 FW 1.16)
* **CDB**: `0F 00 00 00 12 00`
* **Response**:
  * `[0..1]` (`u16_le`): `width_px` (pixels per line)
  * `[2..3]` (`u16_le`): `height_lines` (total scan lines)
  * `[4..5]` (`u16_le`): `bytes_per_channel_line` (pixel payload only; **wire bytes per indexed line = `bytes_per_channel_line + 2`** for the 2-byte ASCII tag!)
  * `[6]` (`u8`): `filter_offset1` (reported `8` on DD6000, though firmware already aligns channels to `offset = 0`)
  * `[7]` (`u8`): `filter_offset2` (reported `8` on DD6000)
  * `[14..15]` (`u16_le`): `available_lines` / buffer count

#### `0x08` — `READ` (Variable IN, `0x1001BAF0`, `0x10031BB0`)
* **CDB**: `08 00 <be24 channel_lines> 00`
* **Transfer byte length**: `channel_lines * bytes_per_line` (split into `<= 0xFFF0` bulk chunks by the bridge!).
* **Note**: `CDB[2..4]` counts **channel-lines** (e.g. `4` = 1 full RGBI line: 1 R + 1 G + 1 B + 1 IR).

---

### 4.2 Slide Magazine, Transport, Focus & Status Commands (Verified Against `CyberScanner.cpp`)

Every single slide/magazine button in CyberView X maps directly to **`0xDD` (Status Read)** and **`0xD1` (4-Byte Hardware Action)**:

#### `0xDD` — `GET_CONTROL_BIT_LIST` (12 Bytes IN, `0x10014A10–0x10014C30`)
* **CDB**: `DD 00 00 00 0C 00`
* **Observed Byte Map**:
  * `[0..1]` (`u16_le`): Button / event state (`1` = flag `0x01`, `2` = flag `0x20`)
  * `[2]` (`u8`): **Current Slide Index (0-based: `0..99` → slots `1..100`)** (`cmd 12`) — **live-verified on DigitDia 6000 FW 1.16**: firmware stores a 0-based counter `0..99` (saturating at `99` = slot 100). Fresh power-on / `0xD1 0x40` sets `0` (slot 1); `0xD1 0x80` (`SetFilmIndex`) also takes a 0-based index (`slot - 1`), so CyberView X and SlidePilot map wire `0..99` ↔ UI slots `1..100`.
  * `[3]` (`u8`): **Magazine / Feeder Status** (`cmd 15`)
  * `[4]` (`u8`): **Slide Loaded / Hardware State** (`cmd 13`)
  * `[6]` (`u8`): **Status Flags**:
    * `(buf[6] & 0x07) == 5` -> Slide feeder ready for `0xD1` transport commands!
    * `(buf[6] & 0x03) == 1` -> Slide/feeder bit 1
    * `(buf[6] & 0x04) != 0` -> Slide feeder present
    * `(buf[6] & 0x20) != 0` -> **Last Frame / End of Magazine** (`GetStatusLastFrame`, `cmd 21`)

#### `0xD1` — `SLIDE / MAGAZINE / FOCUS CONTROL` (4 Bytes OUT: `D1 00 00 00 04 00`)

Payload is `[u8 action, u16_le param, u8 flags]` (always preceded by `TEST UNIT READY` `0x00` and, for magazine moves, checking `0xDD` `(buf[6] & 7) == 5`):

| `CyberScanner.cpp` Method | `ScannerDeviceIO` ID | `0xD1` Payload (`[0..3]`) | Hardware Effect on DigitDia 6000 |
| :--- | :--- | :--- | :--- |
| `FilmNextStep(steps)` | `cmd 10` (`arg=1`) | `[0x00, steps_le16, 0x00]` | Fine-step slide forward (`steps`) *(Note: **inverted** on DD5000 `0x2F` -> `0x01`!)* |
| `FilmPrevStep(steps)` | `cmd 10` (`arg=0`) | `[0x01, steps_le16, 0x00]` | Fine-step slide backward (`steps`) *(Note: **inverted** on DD5000 `0x2F` -> `0x00`!)* |
| `FilmEjectLeft()` | `cmd 8` (`arg=0`) | `[0x02, 0x00, 0x00, 0x00]` | Eject / push slide out to left (back into magazine) |
| `FilmEjectRight()` | `cmd 8` (`arg=1`) | `[0x03, 0x00, 0x00, 0x00]` | Load / pull slide to right (into scan gate) |
| `FilmNext(count)` | `cmd 9` | `[0x04, count_le16, 0x00]` | Move magazine **forward** `count` slides (pushes slide into scan gate; **verified on real DD6000 FW 1.16**) |
| `FilmPrev(count)` | `cmd 9` | `[0x05, count_le16, 0x00]` | Move magazine **backward** `count` slides (**verified on real DD6000 FW 1.16**) |
| *(Pre-scan Slide Init / Focus)* | internal (`0x1001F9BF`) | `[0x10, param_le16, 0x00]` | **Pre-scan `SLIDE_INIT`** right before `0x1B` SCAN (`param = 1` on fixed-focus DD6000; lens focus position on motorized-focus models) |
| `Reset()` | `cmd 36` (`0x24`) | `[0x40, 0x00, 0x00, 0x00]` | **Reload Magazine / Reset Transport** (`Tool_Main_ReloadMagazine`) — requires **6s + 4s** sleep! |
| `SetFilmIndex(idx)` | `cmd 38` (`0x26`) | `[0x80, idx_le16, 0x00]` | **Set Current Position counter only** — **verified on real DD6000 FW 1.16**: updates `0xDD[2]` without physically moving the magazine! |

#### Additional Factory / Engineering Commands Observed in `DD6000.dll`
* `0xF2` (`F2 00 00 00 06 00`, No Data): Pre-position / release before scan (`0x10019320`, followed by `2000 ms` sleep).
* `0xD2` (`D2 00 00 00 04 00`, 4 B OUT): Hardware calibration mode (`[0x02, 0x00, 0x00, 0x00]`, `0x1001EBB0`).
* `0xE8` (`E8 <00..04> 00 00 00 00`, No Data): Direct motor/feeder engineering subcommands (`0x10010E90–0x100110EB`).
* `0xDF` (`DF 00 00 00 05 00`, 5 B OUT): Raw motor step `[mode_bits, u16_le p1, u16_le p2]` (`0x100114C0`).
* `0xF4` (`F4 00 00 00 <00|01> 00`), `0xE1`, `0xE3`, `0xE9`, `0xEA`, `0xEC` (21 B IN), `0xED` (20 B IN/OUT), `0xF5` (2 B OUT): Engineering/diagnostic register accessors.

---

### 4.3 Calibration, Exposure & Shading Commands (`0xD7`, `0xDC`, `0xE0`, `0xEB`)

#### `0xD7` — `READ_CALIBRATION_INFO` (103 Bytes IN, live-verified on DD6000 FW 1.16)
Reads the scanner firmware's current/auto-calibrated exposure, ADC offset, light level, and analog gain:
* `+60, +62, +64` (`0x3C`, `u16_le[3]`): `IT_Set[R, G, B]` (typically `4100` on DD6000)
* `+66, +67, +68` (`0x42`, `u8[3]`): `ADC_Offset[R, G, B]`
* `+72, +73, +74` (`0x48`, `u8[3]`): `Gain_Set[R, G, B]`
* `+75` (`0x4B`, `u8`): `Light` (typically `0x05`)
* `+98..+99` (`0x62`, `u16_le`): `IT_Set[IR]`
* `+100` (`0x64`, `u8`): `ADC_Offset[IR]`
* `+102` (`0x66`, `u8`): `Gain_Set[IR]`
*(Note: Older static disassembly offsets `+0x00..+0x0E` in `DD6000.dll` are internal struct offsets after copying/remapping; the raw 103-byte wire payload from DD6000 FW 1.16 uses offsets `60..102` above.)*

#### `0xDC` — `WRITE_GAIN_OFFSET_EXPOSURE` (29 Bytes or 53 Bytes OUT, `0x1000F940`, `0x1001A297`)
* **Standard (29 B)**: `DC 00 00 00 1D 00`
  * `+0x00..+0x05` (`u16_le[3]`): `IT_Set_Low[R, G, B]`
  * `+0x06..+0x0B`: `ADC_Set[R, G, B]`
  * `+0x0C..+0x0E` (`u8[3]`): `Gain_Set[R, G, B]`
  * `+0x0F` (`u8`): `Light` (typically `0x05`)
  * `+0x10` (`u8`): **`InsertState`** *(observed in `DD6000.dll` `ScanStratagy` `0x1001AC53..0x1001AC93`, live-verified on DD6000 FW 1.16!)* — inserts CCD line wait cycles to match USB transfer speed and eliminate stepper motor backtracking (`3` at 5000 DPI RGBI, `2` at 5000 DPI RGB, `1` at 2500 DPI RGBI). Eliminates backtracking completely and cuts 5000-DPI streaming time from ~8 min to **~3 min**!
  * `+0x11` (`u8`): `DoubleSample` (`0x00` normal)
  * `+0x12..+0x13` (`u16_le`): `IT_Set[IR]`
  * `+0x14` (`u8`): `ADC_Set[IR]`
  * `+0x16` (`u8`): `Gain_Set[IR]`
  * `+0x17..+0x1C` (`u16_le[3]`): `Hi_IT_Set[R, G, B]` (upper 16 bits of 32-bit IT: `(Hi_IT << 16) + IT_Low`)
* **Multi-Exposure (53 B)**: `DC 00 00 00 35 00`
  * Appends `+0x1D..+0x28` (`u32_le[3]`: High Exposure Time R, G, B) and `+0x29..+0x34` (`u32_le[3]`: Low Exposure Time R, G, B).

#### `0xE0` / `0xEB` — Hardware Shading Read / Write (`0x1001AC90`, `0x1001AF80`)
* `0xE0`: Reads `(optical_pixels + 1) * 8` bytes (4-channel 16-bit self-tagged `RR`/`GG`/`BB`/`II` lines) of shading data.
* `0xEB`: Writes per-pixel shading flag/data (`optical_pixels` bytes) when `MODE SELECT[12] == 0x12`.

---

## 5. Raw Pixel Stream Format, Line Demux & Shading Math

This is the core image-reconstruction pipeline observed in `0x100190E0`, `0x10019870`, and `0x100130E0`:

### 5.1 Self-Identifying 2-Byte ASCII Line Headers (`0x10019126`, `0x100198B0`)

Every single channel-line returned by `0x08` (`READ`) is `bytes_per_line` bytes long and starts with a **2-byte little-endian ASCII tag**, followed by `width_px` samples (**little-endian `uint16_t`** for 16-bit or `uint8_t` for 8-bit):

| Tag (`uint16_le`) | ASCII Bytes | Meaning |
| :--- | :--- | :--- |
| `0x5252` | `"RR"` | **Red** channel line (standard 16-bit) |
| `0x4747` | `"GG"` | **Green** channel line (standard 16-bit) |
| `0x4242` | `"BB"` | **Blue** channel line (standard 16-bit) |
| `0x4949` | `"II"` | **Infrared (IR)** channel line (dust/scratch map, when `MODE SELECT[4] == 0x90`) |
| `0x3152` / `0x3252` | `"R1"` / `"R2"` | Red channel line (8-bit or Multi-Exposure pass 1 / pass 2) |
| `0x3147` / `0x3247` | `"G1"` / `"G2"` | Green channel line (8-bit or Multi-Exposure pass 1 / pass 2) |
| `0x3142` / `0x3242` | `"B1"` / `"B2"` | Blue channel line (8-bit or Multi-Exposure pass 1 / pass 2) |
| `0x3149` / `0x3249` | `"I1"` / `"I2"` | Infrared channel line (8-bit or Multi-Exposure) |

### 5.2 CCD Physical Line-Offset Realignment (`0x10019933–0x1001997A`)

Because the DigitDia's linear CCD places the R, G, B, and IR photodiode rows at distinct physical positions along the scan axis, lines arrive staggered in time.
* Maintain a **circular ring buffer** per channel of depth `D = filter_offset1 + filter_offset2 + 1` (from `GET_PARAM` `0x0F` bytes `[6]` and `[7]`).
* As each tagged line arrives, strip its 2-byte ASCII header and write the pixels into that channel's ring buffer slot, advancing its head pointer modulo `D`.
* Once the lagging channels catch up, read aligned `(R, G, B[, IR])` scanlines out of the ring buffers to assemble the final image!

### 5.3 Host-Side Per-Pixel White Shading Correction (`0x100130E0–0x1001318A`)

`DD6000.dll` applies a **fixed-point Q4.12 per-pixel gain table** (`uint16_t gain[width]`, where `4096 = 1.0x`) on the host to every channel line:

```c
// Identical for both 8-bit (max_val = 255) and 16-bit (max_val = 65535):
for (size_t x = 0; x < width; x++) {
    uint32_t v = ((uint32_t)raw_pixel[x] * (uint32_t)shading_gain_q4_12[x]) >> 12;
    out_pixel[x] = (v > max_val) ? max_val : v;
}
```

The shading table is generated during calibration (`0x1001C630` dark calibration + `0x1001D040` white shading) by reading calibration lines via `0x08` (`0x1001BAF0`).

---

## 6. Complete End-to-End Scan Sequence (`0x1001D840`, `0x1001F300` & Live DD6000 FW 1.16)

1. **Ready & Feeder Check**: `0xDD` (12 B IN) -> `0x00` (`TEST UNIT READY`).
2. **Slide Positioning**: `0xD1` (`action = 0x04` forward / `0x05` backward on DD6000) -> `0x00` (`TEST UNIT READY`) -> `0xDD`.
3. **Configure Scan**:
   * `0x0A` subcmd `0x0013` (per-channel R/G/B exposure = `100`)
   * `0x0A` subcmd `0x0014` (per-channel R/G/B highlight = `0x64`, shadow = `0x00`)
   * `0x0A` subcmd `0x0095` + `500 ms` + `0x08` (128 B IN -> parse shading `widthPx`, `nLines`)
   * `0x0A` subcmd `0x0012` (**Set Scan Frame** `x0, y0, x1, y1` in optical pixels, e.g. `(0,0) -> (7250,7250)` for full square mount)
   * `0x0A` subcmd `0x0017` (Set Scan Option = `1` normal, `2` multi-sample)
   * `0xD7` -> `0xDC` (initial exposure/gain/ADC/light)
   * `0x15` (**MODE SELECT**: DPI, `0x80` RGB / `0x90` RGBI, `0x04` 8-bit / `0x20` 16-bit, `0x04` line-indexed, byte `[9] |= 0x08` to skip calibration)
   * `0xD1` (`action = 0x10`, `param = 1` `SLIDE_INIT`) -> `0x00` (`TEST UNIT READY`)
4. **Start Hardware Scan**: `0x1B` (`1B 00 00 00 01 00`). Retry on `02/04/01`; if `06/82/00` (`MUST_CALIBRATE`), force step 5.
5. **Calibration Phase (if not skipped)**: `0xD7` -> `0xDC` -> read first 4 shading channel-lines via `0x08` -> `0x00` (`TEST UNIT READY`) -> read remaining `(nLines * 4 - 4)` lines -> build Q4.12 white shading table (7383 px).
6. **CCD Mask & Exact Dimensions**: `0x18` (`READ_CCD_MASK`, `7383` B IN) to subsample shading table for current DPI -> `0x0F` (`GET_PARAM`, 18 B IN) -> `width_px`, `height_lines`, `bytes_per_channel_line` (`+2` on wire).
7. **Stream Image Data**: Loop `0x08` (`READ`) requesting batches of channel-lines (retry with `1 ms` sleep on `BUSY` `0x08`), demux `"RR"`/`"GG"`/`"BB"`/`"II"` tags into unbounded per-channel queues (since `RR` leads `BB` by up to 9 lines at 2500 DPI and ~20 lines at 5000 DPI), apply Q4.12 shading, and emit aligned rows until `height_lines` are complete.
8. **Finish**: `0x1B` (`1B 00 00 00 00 00`) to stop/park.

---

## 7. Calibration & Color Profiles Included in the MSI

For reference when tuning your image post-processing pipeline, the DigitDia 6000 factory tuning parameters are plain text `.INI` files right inside the extracted MSI:
* `AUTOCROP_V2.INI` — Slide border/crop thresholds for positives & negatives.
* `RGB_Balance_V2-CCD.INI` — Positive/negative auto-balance & contrast tuning.
* `AUTOCOLOR-CCD.INI` — Hue/saturation color correction weights.
* `data/DD6000/*.ft` — FilmTerm LUT/matrix profiles (contains `FilmMatR/G/B`, `FilmLut`, `FilmGain`, `FilmExposure`, `DMinValue`).

---

## 8. Root Causes of CyberView X Crashes on Modern Windows

1. **Hardcoded `System32` write on IR scans**: At `0x10023797` in `DD6000.dll`, enabling Infrared/ICE attempts to write `C:\Windows\System32\ImageIR.Raw`, which fails under modern Windows UAC unless running elevated.
2. **32-bit virtual memory exhaustion**: `CyberViewX.exe`, `DD6000.dll`, and `DRAGPIE.DLL` (2D FFT dust removal) are 32-bit processes allocating full 16-bit RGBI + multi-exposure buffers and temp `.tmp` disk swaps (`~ReadImage_%d_%d.tmp`).
3. **Destructive USB error handling**: On a single unexpected phase byte, `CUSBInterface` (`0x10030ED1`) immediately calls `CloseHandle` and spawns a modal error dialog (`Send CDB Error(Block Send)`), tearing down the handle mid-scan without recovery.

---

## 9. Observations vs. Remaining Hardware-Verification Items

* **Directly Observed**: Everything in Sections 1–8 (USB IDs, `usbscan.sys` IOCTLs, 64KB `0xFFF0` bulk chunking, bridge registers, knock sequences, SCSI phase machine, all 6-byte SCSI opcodes, `CyberScanner.cpp` slide/magazine `0xD1`/`0xDD` mappings, DD5000 vs DD6000 step inversion, exact DPI tables, `MODE SELECT` flags, 2-byte ASCII `"RR"`/`"GG"`/`"BB"`/`"II"` line tags, CCD offset ring buffer, `0xD7`/`0xDC` exposure structs, and Q4.12 host shading).
* **Live-Verified on Reflecta DigitDia 6000 (`0x003A`, FW `1.16`, Dec 2026)**:
  * **Channel Alignment & Lead**: Firmware delivers `RR`/`GG`/`BB`/`II` lines **already vertically aligned (`offset=0`)**, even though `GET_PARAM[6..7]` reports `(8, 8)`. However, `RR` streams ahead of `BB` by up to `9` lines at 2500 DPI and `~20` lines at 5000 DPI — host demux buffers MUST be unbounded queues (not an 8-slot ring buffer) to prevent silent row wrap-around.
  * **Hardware Calibration & `INQUIRY[0x64]`**: DD6000 FW 1.16 reports `INQUIRY[0x64] = 0x00` and `Block95` shading descriptor `7383 px × 20 lines × 16-bit`; host-side Q4.12 white shading (subsampled via `0x18` CCD mask) works cleanly and `MODE SELECT[9] |= 0x08` (`skipCal=True`) is accepted on subsequent slides.
  * **Fixed Focus (`0xD1` action `0x10`)**: DD6000 is **fixed-focus** (`0xD1 0x10` is `SLIDE_INIT`; sweeping `param = 1 / 100 / 500` produces identical scan times and sharpness).
  * **Hardware Multi-Exposure & Multi-Sample**: Both are natively supported in single-pass hardware! `MODE SELECT[10] = 0x04` + 53-byte `0xDC` emits **10 channel-lines/row** (`RR/GG/BB` + `R1/G1/B1` + `R2/G2/B2` + `II`); `MultiSamplePasses = 2` emits **7 channel-lines/row** (`2× RGB + 1× IR`).
  * **Magazine End (`0xDD` bit `0x20`) & Jam Sense**: DD6000 FW 1.16 **never sets `LastFrame` (`0x20`)** even past slot 100; mechanical transport jams report `SCSI status=0x02, SenseKey=0x09, ASC=0x30, ASCQ=0x01` and recover cleanly via `resume` without power-cycling.
  * **Multi-Model Additions**: When adding `MF5000` (`0x0146`), `RPS7200` (`0x0144`), or `PS7200` (`0x0145`) later, check each plugin's `INQUIRY` DPI table and whether it uses film-strip motor commands (`0xD1` / `0xDF`) vs slide-magazine commands.

---

## 10. Recommended Windows Driver Implementation Path

Because you are targeting **Windows only** and want **modern stability + multi-model extensibility**:
* **Best Toolchain**: **Rust** (`windows-sys` for `CreateFileW` / `DeviceIoControl` / `ReadFile` / `WriteFile`, `tiff` / `image` crates for 16-bit RGB + IR TIFF output, `clap` for CLI or `egui`/`tauri` for GUI) — OR **C# / .NET 8** (P/Invoke to `kernel32.dll` for `\\.\Usbscan0`) — OR **Python** (`ctypes` to `kernel32.dll` + `numpy`/`tifffile`) for ultra-fast initial hardware bring-up before writing the compiled driver.
* **Zero Driver Hassle**: Because it speaks directly to Windows' existing `\\.\Usbscan0` (`usbscan.sys`), you **do not** need to replace drivers with Zadig or sign a kernel driver.
* **Suggested Bring-Up Milestones**:
  1. **Milestone 1 (Probe)**: Open `\\.\Usbscan0`, verify `0x05E3:0x0142`, run `Knock(0x30)`x2 + `Knock(0x00)`, issue `INQUIRY` (`0x12`), `GET_CONTROL_BIT_LIST` (`0xDD`), and `READ_CALIBRATION_INFO` (`0xD7`), and dump the exact live bytes from your DigitDia 6000.
  2. **Milestone 2 (Slide Control)**: Implement `FilmNext` (`0xD1 0x05`), `FilmPrev` (`0xD1 0x04`), `SetFilmIndex` (`0xD1 0x80`), and `Reset` (`0xD1 0x40` with proper waits).
  3. **Milestone 3 (250 DPI Test Scan)**: Run a fast 250 DPI 16-bit RGBI scan, log the first 30 line tags (`RR`/`GG`/`BB`/`II`) and `GET_PARAM` offsets, verify channel alignment, and write raw 16-bit RGB + IR TIFFs.
  4. **Milestone 4 (Full Pipeline)**: Add Dark/White Q4.12 shading, 5000 DPI full-res scanning, Multi-Exposure (`0xDC` 53-byte mode), and modern IR dust-removal inpainting!
