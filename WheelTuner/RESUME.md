# WheelTuner: resume here

Status on 2026-10-19: the plan, the design doc and the rig logger are done and pushed (commit `2a35220`). The logger has not been compiled or run yet: it was written on the Mac, which can't build MAIRA. The next step is to run it once and check the output, then build bench mode.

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

## Rig logger (built, untested)

Files: `MarvinsAIRARefactored/Components/RigLogger.cs` (new), plus small changes to `DirectInput.cs`, `RacingWheel.cs`, `Debug.cs`, `App.xaml.cs` and `Pages/DebugPage.xaml(.cs)`.

- **What it records:** on every 360 Hz playout tick, in `RacingWheel.UpdatePlayout` right after the command goes to the wheel: time, the command (−1 to 1) and its ±10000 DirectInput count, the raw encoder count and normalized position (new `DirectInput.TrySampleSteeringWheelAxis`), whether the encoder read succeeded, the simulator's steering angle (60 Hz) and torque in Nm.
- **Files:** `Documents\MAIRA\WheelTuner\<timestamp>-rig.csv` and a `.json` of the settings in force (wheel force, max force, strength, graph, encoder axis range, tick rate). The `.json` has an empty `notes` field to fill in by hand with SimPro values, rim mass and diameter, and what the test was.
- **Threading:** the playout thread only copies a struct into a 65,536-row ring; a background thread writes the CSV. Rows are dropped and counted if the ring ever fills, never blocked on.
- **Control:** the Debug page has a "WheelTuner rig log" box with a Start/Stop button and a status line. The Debug page text is English-only like the rest of that page.
- **Limit:** it only records while force feedback is running (iRacing in the car), because the playout loop returns early when FFB is suspended. Bench mode must drive the wheel and call `RigLogger.RecordTick` from its own path.

### First test to run

1. Pull, build x64 Debug, run, open Debug, click Start rig log.
2. Drive for a minute or two in iRacing, then click Stop.
3. Check the `.json`: `dropped_rows` should be 0, and note `encoder_axis_min` and `encoder_axis_max`. A range near 262,144 counts means full encoder resolution; 65,535 means DirectInput is coarser than the base's encoder, which limits how finely motion can be measured.
4. Check the `.csv`: `time_s` should step by about 0.00278 s, `encoder_ok` should be 1, and `encoder_raw` should change as the wheel turns.
5. Send the `.json` and the first 20 lines of the `.csv` back to the session.

### 2. Bench mode (built 2026-10-19, compiles, not yet run on the wheel)

`Components/BenchMode.cs`, hooked into `RacingWheel.UpdatePlayout` (keeps FFB running with no sim and replaces the output with the test command) and `RacingWheel.Tick` (no suspend while active). UI is the "WheelTuner bench mode" box on the Debug page: Test and Torque cycle buttons, Arm, Start test, Abort, status line.

- Tests: step (3 cycles of +/− 0.15 s pulses, 1.5 s settle), ramp to breakaway (10 s), coast-down, log sine sweep 1–50 Hz (amplitude scaled by (f/4 Hz)² below 4 Hz). Sweep starts at 1 Hz, not 0.5 Hz: a free rim swings too far at 0.5 Hz.
- Each test starts and stops the rig log itself; the `.json` gets a `test` field.
- Safety as designed below: cap 2 Nm (hard ceiling 0.3 of full command), arm then start (arming lapses after 30 s), aborts on Esc, any joystick button, Abort button, wheel speed above 1.5 normalized/s, position beyond ±0.9, encoder silent for 20 ticks, or exception. It refuses to start if iRacing is connected or the wheel starts beyond ±0.9.
- Speed and position limits are in normalized axis units (full range = ±1), so they scale with the SimPro angle (900° now). First run: step at 0.5 Nm.
- Needs MAIRA's FFB power switch on and SimPro Wheel Rotation Speed at 100 (currently 50, see memory `simpro-settings-current`). Set SimPro damper and friction to 0 for the bare characterization.
- Still to do: the video sync marker (§3), and an automated SimPro knob sweep.

Original design notes:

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
