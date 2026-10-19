# WheelTuner: resume here

Status on 2026-10-14: the plan and the design doc are done. The next step is building the rig logger and bench mode. Nothing has been built yet.

A new session (on the Windows PC or the Mac) should read this file, then [PLAN.md](PLAN.md), then the design doc.

## Where things are

| What | Where |
|---|---|
| Code | Private fork https://github.com/Jay-mk/MarvinsAIRARefactored, branch `wheeltuner`. `main` is a clean mirror of upstream. |
| Remotes | `origin` = the private fork. `upstream` = mherbold/MarvinsAIRARefactored, fetch only, push disabled. |
| Plan | [WheelTuner/PLAN.md](PLAN.md) |
| Signal flow and settings doc | https://claude.ai/code/artifact/dbfbdaa4-8d59-49fe-abc9-73d674b3083e (the source of truth for each setting's lock/measure/tune role) |
| Full conversation export | On the Mac: `~/Downloads/session-export-1792010009027.zip`. Not in git. |

## Decisions so far

- **Target:** a Porsche GT-style EPS feel, defined in physical units at the rim (Nm, kg·m², Nm·s/rad, Hz) so it transfers between setups. Motion effects come later.
- **Hardware:** Simagic Alpha Mini, 10 Nm, SimPro Manager 2.0346, latest firmware. MAIRA wheel force is 10 Nm.
- **Where each EPS term runs:**
  - Damping, friction and inertia: SimPro mechanical effects, computed in the firmware at the motor.
  - Assist map and feedback filtering: MAIRA, working in Nm and Hz.
  - Friction lives in SimPro only, and MAIRA's friction source stays at 0. Decided in a doc comment on 2026-10-14.
- **SimPro internals:** [SIMPRO_FINDINGS.md](SIMPRO_FINDINGS.md) lists every base parameter with its range, taken from SimPro's own code. For the bench tests, lock Force Feedback, Max Torque and Wheel Rotation Speed at 100 %, and Feedback Detail, Feedback Frequency, Center Damper and Mechanical Spring at 0. SimPro talks to the base through a local JSON-RPC helper at `127.0.0.1:56789`, which could automate knob sweeps later.
- **Measurement:** hands-off bench tests. The encoder log is the primary sensor, and 240 fps phone video is the ground truth. A luggage scale and known clamped masses give the absolute torque scale.
- **Logger and bench mode go inside the MAIRA fork,** not a separate tool, so the tests measure the exact signal path MAIRA uses when driving.
- **Upstream's Claude config is not ours.** Don't use the `commitpush`, `release` or `update-donate-page` skills. Commit with plain git on `wheeltuner`, and push to `origin` only when asked.

## Next build: rig logger and bench mode

### 1. Rig logger

- **Hook point:** `RacingWheel.UpdatePlayout`, the 360 Hz playout thread, where `outputTorque` goes to `DirectInput.UpdateForceFeedbackEffect` (`Components/RacingWheel.cs`, around line 950).
- **Per tick, record:**
  - a `Stopwatch.GetTimestamp()` timestamp
  - the command sent (−1 to 1), and in Nm (× `RacingWheelWheelForce`)
  - the encoder position from `DirectInput.TrySampleSteeringWheelPosition` (−1 to 1). Convert it to degrees using the SimPro steering angle.
  - when iRacing is connected: its 360 Hz torque sample and the telemetry steering angle
  - the bench test id and phase marker
- **Writing:** the playout thread fills a lock-free ring buffer, and a background thread writes the CSV. The 360 Hz thread must never wait on the disk.
- **Output:** `Documents\MAIRA\WheelTuner\<timestamp>-<run>.csv`, plus a JSON sidecar holding a settings snapshot: wheel force, max force, graph name, and the SimPro values and rim mass/diameter typed in by the user.
- **Watch out:** the accessibility passthrough already calls `TrySampleSteeringWheelPosition`, which locks the `JoystickInfo` (see the comments near the top of `Components/DirectInput.cs`). Sample once per tick and share the value.

### 2. Bench mode

- **Runs only while iRacing is not connected.** MAIRA suspends FFB when `!Simulator.IsConnected` (`Components/RacingWheel.cs:1420`). Add a narrow exception that applies only while a bench test is armed and running.
- **Tests:**
  - torque steps, ± at several sizes
  - a slow ramp until breakaway
  - coast-down: spin up, then zero torque
  - a small sine sweep, 0.5–50 Hz
  - each of the above repeated per SimPro knob value
- **Safety:**
  - Torque is capped at 2 Nm by default (0.2 of full command at 10 Nm), and the first tests use about 1 Nm.
  - Each test has to be armed, then started.
  - A test aborts on Esc, on any wheel button, on wheel speed above a limit (computed from encoder differences), or on position beyond ±90% of the range.
  - Torque goes to 0 on test end, abort, exception or app close.
- **UI:** a section on the Debug page, or a new page. Follow CLAUDE.md conventions: `Maira*` controls only, and UI strings localized through the `localization` skill.

### 3. Video sync marker

An on-screen block turns white at the start of each step, and the logger records that timestamp. An LED over serial can replace it later.

### 4. Analysis (Mac, Python)

`WheelTuner/analysis/` reads the CSVs, fits inertia (J), damping (b), dry friction (τ_c), delay (T_d) and torque gain (K), and plots the fits. Fit the model to angle against time; never differentiate the signal twice.

### 5. Compile check without a Windows PC

The `PR Build` workflow (`.github/workflows/pr-build.yml`) has a manual trigger:

```bash
gh workflow run pr-build.yml --ref wheeltuner
```

It uses the private repo's Actions minutes, and Windows minutes count double.

## Windows PC setup

1. Install Visual Studio 2022 with the ".NET desktop development" workload and the .NET 9 SDK.
2. Clone the repo to a folder that OneDrive doesn't sync, such as `C:\dev`. A synced Documents folder caused the same git hangs on the Mac with iCloud.
   ```powershell
   git clone https://github.com/Jay-mk/MarvinsAIRARefactored.git C:/dev/Simracing-wheeltuner
   cd C:/dev/Simracing-wheeltuner
   git switch wheeltuner
   git remote add upstream https://github.com/mherbold/MarvinsAIRARefactored.git
   git remote set-url --push upstream DISABLED
   ```
3. Back up `Documents\MAIRA`. The dev build shares the installed MAIRA's settings folder.
4. Open `MarvinsAIRARefactored.sln` and build x64 Debug. Don't use `dotnet build`: the COM references make it fail with MSB4803. The MSBuild command in CLAUDE.md works, with your own solution path.
5. Close the installed MAIRA before running the dev build, because both would try to drive the wheel.
6. Optional: run Claude Code in that folder and ask it to read `WheelTuner/RESUME.md`.

## Open items

From the design doc:

- [ ] Screenshot of the SimPro 2.0346 settings page, to confirm setting names and ranges
- [ ] Does SimPro have a hands-off protection or speed limit that would cut torque during free-spin tests?
- [ ] Do the mechanical damper, friction and inertia still apply with SimPro closed?
- [ ] How does iRacing set the steering range for the Alpha Mini?
- [ ] Road GT3 steering on every car, or each race car's own system?
- [ ] Rim weight and diameter
- [ ] Luggage scale or force gauge, and two known masses with clamps
