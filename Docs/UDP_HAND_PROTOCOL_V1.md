# HC-Teleop Hand Joint UDP Protocol v1 (`PICH`)

This protocol streams bare-hand 26-joint skeleton tracking data from PICO XR headsets to a PC receiver without breaking the existing `PICO` v2 controller teleoperation protocol.

## 1. Transport & Mutual Exclusion

- **Hand Data Port**: UDP `5008` (`HandJointUdpPacket.DefaultPort`), binary little-endian.
- **Discovery Port**: Reuses existing UDP `5006` (`PICO_DISCOVER_V1` -> `PICO_RECEIVER_V1|<pose_port>`) on the same PC host IP.
- **Packet Separation**: Left (`handSide = 0`) and Right (`handSide = 1`) hands are emitted as separate **807-byte** packets at up to `sendRateHz` (default `60 Hz`).
- **Mode Exclusivity**: Controller Mode (`PICO`, port `5005`) and Hand Mode (`PICH`, port `5008`) are **strictly mutually exclusive** in the headset app. Switching modes automatically stops active transmission and sends a stop packet on the outgoing protocol before activating the target mode.

## 2. Binary Packet Layout (`807` Bytes, Little-Endian)

Python `struct` format: `<4sBBIdBBfB7f26B182f`

| Offset | Size | Type | Field | Description |
| --- | --- | --- | --- | --- |
| `0` | `4` | `char[4]` | `magic` | ASCII `"PICH"` |
| `4` | `1` | `uint8` | `version` | Protocol version (`1`) |
| `5` | `1` | `uint8` | `handSide` | `0 = Left`, `1 = Right` |
| `6` | `4` | `uint32` | `sequence` | Per-hand monotonic packet counter |
| `10` | `8` | `float64` | `timestamp` | `Time.realtimeSinceStartupAsDouble` (seconds) |
| `18` | `1` | `uint8` | `flags` | Hand & gesture bitmask (see below) |
| `19` | `1` | `uint8` | `controlFlags` | Teleop arm-follow control flags (virtual Right Grip) |
| `20` | `4` | `float32` | `handScale` | PICO `handScale` (`1.0` default / when unknown) |
| `24` | `1` | `uint8` | `jointCount` | Valid joint count (`26`) |
| `25` | `28` | `7 x float32` | `headPose` | `(px, py, pz, rx, ry, rz, rw)` in `referenceFrame` space |
| `53` | `26` | `26 x uint8` | `jointStatus[0..25]` | Per-joint `HandLocationStatus` low bits |
| `79` | `728` | `26 x 7 float32` | `joints[0..25]` | Per-joint `(px, py, pz, rx, ry, rz, rw)` in `referenceFrame` space |

Total: `4 + 1 + 1 + 4 + 8 + 1 + 1 + 4 + 1 + 28 + 26 + 728 = 807` bytes.

## 3. Bitmasks

### Header `flags` (`uint8`)

- `bit 0 (0x01)`: `Tracked` (`HandJointLocations.isActive != 0`, including brief anti-flicker grace hold)
- `bit 1 (0x02)`: `AimValid` (`HandAimStatus.AimRayValid`)
- `bit 2 (0x04)`: `IndexPinching` (`AimIndexPinching` / stabilized pinch hysteresis)
- `bit 3 (0x08)`: `MiddlePinching` (`AimMiddlePinching`)
- `bit 4 (0x10)`: `RingPinching` (`AimRingPinching`)
- `bit 5 (0x20)`: `LittlePinching` (`AimLittlePinching`)
- `bit 6 (0x40)`: `RayTouched` (`AimRayTouched`)
- `bit 7 (0x80)`: `StopPacket` (transmission stopped / paused / mode switched / closing)

### Header `controlFlags` (`uint8`) — Virtual Controller Right Grip & Robot Home

Both Left and Right packets in the same tick carry the same `controlFlags`:

- `bit 0 (0x01)`: `ArmFollowEnabled` — latched follow state (`1` = synchronized robot arm follow active / virtual Right Grip `held`, `0` = stopped)
- `bit 1 (0x02)`: `ArmFollowPressed` — one-shot rising edge on the send tick when follow toggles ON (virtual Right Grip `pressed`)
- `bit 2 (0x04)`: `ArmFollowReleased` — one-shot falling edge when follow toggles OFF or stops on pause/stop/emergency stop (virtual Right Grip `released`)
- `bit 3 (0x08)`: `BothDorsalUp` — diagnostic flag (`1` when both hands are currently dorsal-up)
- `bit 4 (0x10)`: `BothFistArmed` — diagnostic flag (`1` when both hands held dorsal-up fists >= `0.25s`, ready to toggle upon opening)
- `bit 5 (0x20)`: `RobotHomeTriggered` — one-shot rising edge emitted when both palms are held together (`PalmsTogetherHolding`) for >= `0.65s` (equivalent to Controller Left-Stick-Left + Right-Stick-Right robot homing)
- `bit 6 (0x40)`: `PalmsTogetherHolding` — diagnostic flag (`1` while both open palms are held facing each other prior to triggering `RobotHomeTriggered`)

**Headset Gestures**:
- **Arm Follow Toggle**: In Hand Mode with UDP `5008` streaming enabled, face **both hands' backs upward** (dorsal up), **close both fists for >= 0.25s** (skeleton turns gold + short tone), then **open both hands** to toggle `ArmFollowEnabled` ON/OFF (equivalent to pressing/releasing Right Grip in Controller Mode). Safety stop, pausing, disabling UDP, or switching back to Controller Mode automatically resets `ArmFollowEnabled` to `0` and emits `ArmFollowReleased`.
- **Palms-Together Robot Home ("合掌回零")**: In Hand Mode with UDP `5008` streaming enabled, bring **both open palms together facing each other and hold >= 0.65s** (skeleton shifts toward vivid purple as charge progresses, then plays an ascending chime when `RobotHomeTriggered` fires). Must separate palms and wait `2.0s` cooldown before re-triggering. If `ArmFollowEnabled` was active when homing triggers, `ArmFollowEnabled` is safely reset to `0` with `ArmFollowReleased` emitted on the same tick.

### Per-Joint `statusFlags` (`uint8`)

- `bit 0 (0x01)`: `OrientationValid`
- `bit 1 (0x02)`: `PositionValid`
- `bit 2 (0x04)`: `OrientationTracked`
- `bit 3 (0x08)`: `PositionTracked`

## 4. Coordinate Frame & Joint Order

- Coordinates follow Unity's left-handed frame (`+X` right, `+Y` up, `+Z` forward), expressed in `UdpPoseSender.referenceFrame` (`Camera Offset` in `SampleScene`). Positions are in meters; rotations are unit quaternions `(x, y, z, w)`.
- Joint indices `0..25` directly match `ByteDance.PICO.XR.HandJoint`:
  - `0`: `JointPalm`
  - `1`: `JointWrist`
  - `2..5`: `ThumbMetacarpal`, `ThumbProximal`, `ThumbDistal`, `ThumbTip`
  - `6..10`: `IndexMetacarpal`, `IndexProximal`, `IndexIntermediate`, `IndexDistal`, `IndexTip`
  - `11..15`: `MiddleMetacarpal`, `MiddleProximal`, `MiddleIntermediate`, `MiddleDistal`, `MiddleTip`
  - `16..20`: `RingMetacarpal`, `RingProximal`, `RingIntermediate`, `RingDistal`, `RingTip`
  - `21..25`: `LittleMetacarpal`, `LittleProximal`, `LittleIntermediate`, `LittleDistal`, `LittleTip`
