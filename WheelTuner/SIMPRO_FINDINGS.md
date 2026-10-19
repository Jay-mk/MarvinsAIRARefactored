# SimPro 2.0.346: what the app reveals about the base's internal values

Written 2026-10-19 from static reading of the SimPro Manager 2.0.346 installer you supplied. Nothing was run, no firmware was decrypted, and no Simagic source is stored in this repo. The extracted files live only in the session scratchpad.

## How it was read

1. The installer is an NSIS archive, which a normal archive tool opens without running it.
2. SimPro 2.0 is an Electron app. Its logic is JavaScript in `resources/app.asar`, and the package ships source maps, so the original TypeScript names and comments are readable.
3. Firmware images are bundled in `resources/firmware/`. The Alpha base images (`base_4pin_6195.sfu`, `base_1pin_16195.sfu`) are encrypted: a 64-byte readable header (`SIMPROSFU100`, model `alpha_gen1` or `alpha_gen2`, version, size), then data at 7.997 to 7.998 bits of entropy per byte. They are only 72 KB and 101 KB, so they are likely one of the base's several processors, not the whole motor-control firmware. Decrypting them would mean defeating Simagic's protection, so it was not attempted.

## How SimPro talks to the base

- SimPro doesn't touch USB itself. It sends JSON-RPC 2.0 requests to a local helper, `sdb.exe`, at `http://127.0.0.1:56789/jsonrpc`.
- The methods are `query` (live status), `get_config` and `set_config` (settings). There is also a `production_ret` method for a factory loop test, which we should never call.
- Live status exposes only axes, buttons and the wheel angle. The base reports no internal torque, current or temperature to the PC. The only extra read-backs are `alarm_code` (0 normal, 1 over current, 2 reference voltage error, 5 position error limit exceeded, 9 emergency stop), supply voltage and firmware version.
- SimPro also runs a local WebSocket server that broadcasts status and preset changes to other apps. That is a possible route for automating knob sweeps during bench tests.

## The base's parameters (SimPro 2.0.346)

Each row is a field in the app's base preset. Ranges are the slider limits in the UI. Descriptions paraphrase the app's own tooltips.

| Internal name | UI label | Range | What it does |
| --- | --- | --- | --- |
| `total_force` | Force Feedback | 0 to 100 % (the sign flips the force direction) | Overall strength of the force feedback |
| `torque_limit` | Max Torque | 0 to 100 %, where 100 % is off. The app shows Nm as % × base rating (10 for the Alpha Mini) | A hard clip: anything above the threshold is cut, not scaled |
| `smooth_level` | Smoothness | 0 to 10, 0 is off | Smooths the force signal. Lower is more detail and more noise |
| `interpolation_level` | Feedback Frequency | 0 to 9, 0 is off | Simagic's "zero latency" upsampling of low-rate force signals |
| `vehicle_suspension` | Feedback Detail | 0 to 20, 0 is off | Boosts road and suspension detail from the game signal |
| `wheel_return_speed` | Wheel Rotation Speed | 0 to 100 % | A limit on how fast the wheel can rotate and react. 100 % allows maximum speed |
| `mechanical_spring` | Mechanical Spring | 0 to 100, 0 is off | Constant centring spring. Not recommended on direct drive |
| `mechanical_damper` | Mechanical Damper | 0 to 100, 0 is off | Constant damping |
| `mechanical_friction` | Mechanical Friction | 0 to 100, 0 is off | Constant friction |
| `mechanical_inertia` | Mechanical Inertia | 0 to 100, 0 is off | Virtual rotating mass |
| `central_damper` | Center Damper | 0 to 100, 0 is off | Extra damping near centre that grows with car speed. Needs telemetry |
| `game_spring`, `game_damper`, `game_friction`, `game_inertia` | Game Spring, Damper, Friction, Inertia | 0 to 200 %, default 100 | Gains for effects the game itself sends. MAIRA sends only constant force |
| `max_wheel_angle` | Angle | 90 to 2520 degrees | Rotation range |
| `wheel_angle_limit` | Hard Lock Angle | 90 up to the angle | Where soft lock starts |
| `soft_lock_strength` | Limit Strength | 0 soft, 1 normal, 2 or 3 firm | End-stop firmness |

Everything is an integer percentage or level. The app contains no conversion to Nm, Nm·s/rad or kg·m² for damper, friction or inertia, so those mappings still have to be measured on the bench.

## Hardware and how flashing works

What the code says directly:

- **The base is a USB HID device.** The helper has a HID device class per product (`BaseHidDevice`, `WheelHidDevice`, `PedalHidDevice`, `SShifterHidDevice`, `HShifterHidDevice`, `HandbrakeHidDevice`, `RigHidDevice`). A separate updater class exists for the base (`baseUpdater.cpp`), and others for wheel generations 1, 2 and 3, each pedal model, the shifters and the handbrakes.
- **The flash sequence** (from the helper's error messages): find the device, put it into bootloader mode, erase the flash, program it, reboot it. The device then re-enumerates as a new "bootloader mode" device. Each step has its own failure message, such as "Can not erase flash" and "Can not program".
- **SimPro starts it with one JSON-RPC call:** `fw_update` with a file path and `operation: start_update`, then polls `fw_update` with `get_status` every second for a percentage and a status string. At 100 % it waits 5 seconds and moves to the next file. A manual-update path also exists (`IPC_MANUAL_DOWNLOAD_FIRMWARE_THEN_WRITE`).
- **Checksums:** the code to verify an MD5 of the downloaded file is commented out in 2.0.346. The checksum list is still passed in, but the check isn't running in this version.
- **File format:** `.sfu`. A 64-byte header (`SIMPROSFU100`, model, version, size), then an encrypted body. The base files are named `alpha_gen1` (`base_4pin_6195.sfu`, 71,872 bytes) and `alpha_gen2` (`base_1pin_16195.sfu`, 101,056 bytes). The 4-pin and 1-pin names most likely refer to the connector generation. Which one the Alpha Mini takes is not stated.

What the code does not say:

- **No chip is named anywhere.** There is no microcontroller part number, memory map or bootloader address in the app or the helper. Rim firmware files carry an `n32` prefix (for example `n32_gt4_8032.sfu`), which hints at a Nations N32-family chip in some rims. That is an inference from a file name, not a statement, and it says nothing about the base.
- **The Alpha Mini is not named in the update tables** that we read. The manual says the base has three processors, so the 72 KB and 101 KB images are probably only part of it.

## What this changed in the design doc (applied 2026-10-19)

- **Wheel Rotation Speed** (`wheel_return_speed`) is a speed limit, not a return-to-centre speed. It is what we flagged as unclear. It would cap the free-spin bench tests, so set it to 100 % for those.
- **Feedback Detail** (`vehicle_suspension`, 0 to 20) is the "FFB detail" row. The "Suspension stiffness" row in the doc was a misreading of the same parameter. Lock it at 0.
- **Settings missing from the doc:** Max Torque (a clip, lock at 100 %), Center Damper (lock at 0), Mechanical Spring (lock at 0), Feedback Frequency (lock at 0 at first, then measure its delay).
- **"Filter level"** is Smoothness in this version. It is the main candidate for added delay.
- **Torque scale:** the app's own table rates the Alpha Mini at 10 Nm, matching MAIRA's wheel force table. Phase 1 still checks the real figure.

## Open questions this leaves

- The base's firmware does the damper, friction and inertia maths, but the Phase 1 sweeps are still the only way to turn those percentages into physical units.
- Whether `set_config` from outside SimPro is stable enough to automate sweeps. The helper is Simagic's, so it can change between versions.
- Whether the Alpha Mini runs the `alpha_gen2` image. The manual says three processors, and these files are small.
