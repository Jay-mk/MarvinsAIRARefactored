# WheelTuner: plan to understand the problem

Status: Phase 0, understanding the problem (written 2026-10-14). Nothing here is built yet.

## 1. Goal

1. Make a direct-drive wheel feel like a real car's power-steered wheel, judged at the rim in physical terms. Motion and road effects get layered on later.
2. Make a tune portable. Describe the feel once, reproduce it on any base, rim or software version, and compare two setups by measuring them instead of reading their settings.

## 2. Why settings don't transfer today

The torque you feel passes through five layers, and each one uses its own units:

| # | Layer | What it does | Units | What we don't know |
|---|---|---|---|---|
| 1 | iRacing physics | Computes steering column torque from tire forces, using the wheel angle it reads from you | Nm (`SteeringWheelTorque` at 60 Hz, plus 6 samples per frame at 360 Hz) | Whether power steering assist is already in this number, and which steering dynamics it includes |
| 2 | MAIRA FFB graph | Processes the Nm signal at 360 Hz, then divides by *Max force* to get −1..1 | Nm bus, but some modules are normalized | *Wheel force* (the base's torque at full output) is typed in by you, never measured |
| 3 | DirectInput / USB | Constant force magnitude ±10000, updated at 360 Hz | counts | Transport latency |
| 4 | SimPro firmware | Overall strength, filter/smoothness, FFB detail, mechanical damper, friction, inertia, and more | % | What each % means in Nm, Nm·s/rad or kg·m², and the filter bandwidth |
| 5 | Motor and mechanics | Motor torque, rotor + quick release + rim inertia, bearing friction | physical | J, b, friction, how linear the torque is |

So "damper 10%" or a MAIRA strength of 0.3 means something different on every setup. Some concrete cases in MAIRA's own code:

- **Friction** is set in Nm at the wheel, converted through *Wheel force*. It carries over between setups only if *Wheel force* is correct ([SourceModules.cs:150](../MarvinsAIRARefactored/FFB/Modules/SourceModules.cs#L150)).
- **Wheel velocity (damping) and wheel centering** scale with *Max force*, so changing *Max force* changes your damping too ([SourceModules.cs:65](../MarvinsAIRARefactored/FFB/Modules/SourceModules.cs#L65), [SourceModules.cs:211](../MarvinsAIRARefactored/FFB/Modules/SourceModules.cs#L211)).
- **The output curve and soft limiter** act on the normalized signal, so their shape in Nm depends on *Max force* ([OutputModule.cs:40](../MarvinsAIRARefactored/FFB/Modules/OutputModule.cs#L40)).
- ***Wheel force*** is defined as "physical torque of the wheel at full output" ([FFBTickContext.cs:47](../MarvinsAIRARefactored/FFB/FFBTickContext.cs#L47)) but you type it in. If SimPro's overall strength isn't 100%, or the motor isn't linear, every knob labelled in Nm is off by that factor.

**The fix is the same idea as colour management (ICC profiles).** Define the feel in a space that doesn't depend on the device (physical units at the rim), measure a profile for each rig, and translate between them:

- **Feel profile** is what you want, defined at the rim in Nm, rad and s.
- **Rig profile** is what a given setup actually does, measured.
- **Translator** takes rig profile + feel profile and produces settings for iRacing, MAIRA and SimPro.

Comparing two setups then means comparing their rig profiles, or comparing the feel each one produces, never comparing raw settings.

## 3. The physics

### 3.1 Your rig with hands off

```
J·θ̈ = τ_m(t) − b·θ̇ − τ_c·sgn(θ̇) + τ_fw(θ, θ̇, θ̈)
τ_m(t) = K · F(s) · u(t − T_d)
```

| Symbol | Meaning |
|---|---|
| u | Command sent through DirectInput (−1..1) |
| K | Torque at the rim at full command, in Nm (includes SimPro overall strength) |
| T_d | Dead time (latency) from command to torque |
| F(s) | Firmware filtering (SimPro filter/smoothness) |
| J | Total inertia: rotor + quick release + rim |
| b | Viscous damping (bearings, plus any electrical damping) |
| τ_c | Coulomb (dry) friction |
| τ_fw | SimPro's own mechanical damper/friction/inertia/spring effects. Set to zero for the bare characterization. |

### 3.2 A real car with power steering

The chain runs rim → upper column → torsion bar → pinion → rack (+ assist) → tie rods → tires.

- **What the driver feels is the torsion bar torque**, plus rim and column inertia and column friction.
- **The assist adds torque at the rack** as a function of that torsion bar torque (and of speed, for electric power steering, EPS).
  - Hydraulic: the valve's boost curve gives little assist near centre and rises steeply as torque builds.
  - EPS: an assist map against vehicle speed, plus damping, inertia, friction and return compensation terms.
- **The net effect** is that hand torque is roughly a compressive function of rack load: steep near centre, flatter under load. On top of that come dynamics: torsion bar compliance, assist lag, friction hysteresis and damping. Kicks from the rack reach your hands low-pass filtered.
- **The inertia you feel is mostly rim + upper column.** At higher frequencies the torsion bar decouples the rack's mass.

Vehicle dynamics engineers judge steering feel with standard objective metrics, for example from the on-centre weave test (ISO 13674-1):

- Torque at 0.1 g, and torque gradient (Nm/g)
- Hysteresis, or friction width
- Torque deadband
- Steering stiffness (Nm/deg)
- Returnability (free release: overshoot and damping ratio)

These become the feel profile's targets and the yardstick for comparing setups.

### 3.3 Torque control vs position control

- **The DD base is torque-controlled.** In haptics terms it's an impedance device: it outputs torque, and the motion comes from your hands plus the rig's mass.
- **iRacing is position-in, torque-out.** It reads your wheel angle and returns a torque. MAIRA's own comments say the telemetry angle is about 2 frames stale and the loop is about 30 ms ([SourceModules.cs:81-97](../MarvinsAIRARefactored/FFB/Modules/SourceModules.cs#L81-L97)). Any stiffness or damping rendered through that loop lags. With enough lag, a spring or damper starts adding energy instead of removing it, and the wheel oscillates. That's why MAIRA lead-compensates its friction model, and why firmware effects run locally on the base.
- **What follows:** the slow content (tire and rack load) can come from the sim. The steering system's own feel (inertia, damping, friction, torsion bar, assist dynamics) should be rendered as close to the motor as possible.

Candidate architectures, to choose between after measuring:

- **A. Static.** An assist curve in MAIRA that works in Nm, with damping, friction and inertia set in SimPro from the measured rig profile.
- **B. Virtual column in MAIRA.** Run a torsion bar + rack + assist model at 360 Hz on the base's own encoder, with iRacing's torque driving the virtual rack. `DirectInput.TrySampleSteeringWheelPosition` already samples the encoder from the playout thread ([DirectInput.cs:401](../MarvinsAIRARefactored/Components/DirectInput.cs#L401)). This is position-coupled: the rim connects to a virtual pinion through a virtual spring. Whether it works depends on the measured encoder-to-torque latency.
- **C. Later, optional.** Feed iRacing the virtual pinion angle through vJoy (MAIRA already has a vJoy passthrough), so the tires steer by rim angle minus torsion bar twist, as in a real car.

**About inertia:** adding it is easy, either physical mass or a virtual term. Removing it needs feed-forward of measured acceleration, which is noisy and limited. So measure J first. If your rig is heavier than the target, a lighter rim beats software.

## 4. Measurement plan

### Phase 1: bench characterization (hands off, wheel free, iRacing closed)

With no hands on it the wheel is a pure inertia system, so a known torque in plus measured motion out identifies the rig. Run every test at low torque with short pulses.

| Test | Command | What it gives |
|---|---|---|
| Torque steps, ± at several sizes | step | K/J from the initial acceleration, T_d from the dead time, b/J from how velocity settles, the filter's shape |
| Slow ramp | ramp from 0 | Breakaway (Coulomb) friction τ_c |
| Coast-down | spin up, then zero torque | b and τ_c: exponential deceleration means viscous, linear means Coulomb |
| Chirp / multisine | small sine sweep, 0.5–50 Hz | Frequency response: filter bandwidth and the phase lag from latency |
| SimPro sweep | repeat steps and coast-downs per knob value | What each SimPro % means in physical units |

**Sensors**

1. **Encoder log (primary).** Log the commanded value and the wheel's encoder angle on every 360 Hz tick, with QPC timestamps. That gives high resolution on the same clock as the command. MAIRA records neither today: its recordings hold iRacing's input torque and the telemetry angle ([RecordingData.cs](../MarvinsAIRARefactored/Classes/RecordingData.cs)). This is the first code task.
2. **Video (ground truth).** Phone slow-mo at 240 fps (~4.2 ms per frame), a high-contrast marker on the rim, the camera fixed on the wheel's axis. Put a marker of the command moment in the same frame too: an on-screen flash (subtract the monitor's lag) or an LED driven over serial.
   - It shows the true end-to-end latency (USB + firmware + motor), which the encoder log can't see.
   - It checks that the encoder report isn't filtered or delayed.
   - It works for any base and software with no code.
   - Fit the model to angle-vs-time directly. Differentiating video twice amplifies noise.
   - Keep rotation speeds modest so rolling shutter doesn't distort the frames.
3. **An absolute torque anchor (required).** Free motion only identifies ratios like K/J and b/J, so you need one known reference to fix the scale. Do both of these and cross-check them:
   - **Static.** Hold the rim still with a luggage scale or force gauge at a known radius. τ = F·r at several command levels gives K and its linearity.
   - **Added inertia.** Clamp two known masses at a known radius, so ΔJ ≈ 2·m·r². For example, two 0.5 kg masses at 0.15 m add about 0.0225 kg·m². Repeat the steps, and the change in acceleration solves for both J and K.

**Output:** rig profile v1, a JSON or YAML file holding K, linearity, T_d, the filter response, J, b, τ_c, and the per-knob SimPro mapping.

**Safety:** a DD base can spin a free rim fast. Start around 1 Nm with short pulses. Set the rotation limit or bump stop, keep hands and cables clear, and test the abort path before each run.

### Phase 2: what iRacing actually sends

Open questions to answer by experiment:

1. **Is power steering already in `SteeringWheelTorque`?** Compare parked and low-speed torque, and torque against lateral g, between cars with and without assist. Start with iRacing's Porsches, since they're closest to the target (§6.1).
2. **Does iRacing add velocity-dependent (damping) terms?** Sweep the wheel at controlled speeds and regress torque on angular velocity.
3. **What is the end-to-end loop latency?** Measure from an encoder angle change, through the telemetry angle, to the torque response. This checks the ~30 ms figure in MAIRA's comments.
4. **How do iRacing's own FFB settings interact while MAIRA drives the wheel?** Confirm MAIRA's recommended iRacing settings.

### Phase 3: hand torque observer (a virtual torque sensor)

Once J, b, τ_c, K and T_d are known:

```
τ_hand ≈ J·θ̈ + b·θ̇ + τ_c·sgn(θ̇) − τ_m
```

Offline (non-causal) smoothing gives a clean θ̈. Validate the result against the luggage scale.

This measures what your hands actually felt during real laps. The on-centre metrics (torque vs angle loops, torque vs lateral g) can then be computed from real driving, the same way on any setup, which makes this the setup comparison tool.

### Phase 4: the target, real power steering

- **Collect reference data** for the car(s) you want to replicate: published on-centre metrics (weave test), and steering system parameters from papers (torsion bar stiffness, boost curve shape, ratio).
- **Optionally measure a real car yourself**, but only parked or on private ground, never on public roads. Measure static steering torque with a luggage scale, and film a free-release return at low speed.
- **Build a parametric steering model** (rim + column, torsion bar, assist law, rack friction and damping) and check that it reproduces the reference metrics.

### Phase 5: decide the architecture, then build

Choose between A, B and C from §3.3 using the measured latency and stability margins. Then build:

- An Nm-domain assist module in MAIRA
- A settings translator driven by the rig profile
- A view for comparing setups

## 5. Tooling

- **The fork:** C# changes go on branch `wheeltuner`. `main` stays a clean mirror of upstream so upstream changes merge easily.
  1. **Rig logger.** Records the command and the encoder angle at 360 Hz with QPC timestamps, to CSV.
  2. **Bench mode.** A test-signal generator (steps, ramps, chirps, coast-downs) that drives DirectInput while iRacing is closed, with a hard torque cap and an abort key.
  3. **Command marker** for syncing the video.
- **Analysis on the Mac (Python):** model fitting (system identification), video tracking (OpenCV), plots, profile files.
- **Build constraint:** MAIRA builds and runs only on Windows (Visual Studio MSBuild + COM references). Code can be edited here, but building and testing happen on the sim PC.

## 6. Inputs

Answered (2026-10-14):

- **Reference:** modern sports car EPS, Porsche GT products. See §6.1.
- **Build workflow:** building on the Windows sim PC. Code syncs through the private repo.
- **Camera:** a phone with 240 fps slow-mo is available.
- **Rim:** weight and diameter still to be measured.
- **Wheelbase:** Simagic Alpha Mini, 10 Nm, on SimPro Manager 2.0346 with the latest firmware. Its manual (v2.1) gives a 262,144-count encoder, force calculation 40,000 times a second, a USB link of up to 1 kHz, and 0.01 Nm minimum stable torque. It also says settings are stored in the base. MAIRA's wheel force table lists 10 Nm for this base.

Still needed:

- **Equipment:** a luggage scale or force gauge, and two known masses with clamps.

The signal path and every setting along it, with a lock/measure/tune role for each, are in the doc [WheelTuner: signal flow and tuning settings](https://claude.ai/code/artifact/dbfbdaa4-8d59-49fe-abc9-73d674b3083e).

### 6.1 Target: Porsche GT-style EPS

An EPS feel is shaped by a handful of separate control terms, so each one becomes a parameter in the feel profile:

| EPS term | What it shapes | How we'd measure it |
|---|---|---|
| Base assist map (assist vs torsion bar torque, per vehicle speed) | How torque builds with cornering load, and parking vs high-speed weight | Hand torque vs lateral g at several speeds |
| Torsion bar stiffness | On-centre crispness, and the small twist between rim and pinion | Steering stiffness near centre |
| Damping compensation | Free-release overshoot, and calmness at speed | Release test: overshoot and damping ratio |
| Inertia compensation | How heavy the rim feels when you flick it | Felt inertia, from the hand torque observer |
| Friction compensation | On-centre hysteresis and stiction | Width of the torque vs angle loop at 0 g |
| Active return | How the wheel self-centres at low speed | Low-speed release test |
| Feedback filtering | How much rack and road detail reaches your hands | Frequency response, rack torque to hand torque |

Porsche GT cars have a reputation for direct, detailed EPS steering. That reputation needs turning into numbers from reference data rather than assumed.

Open questions this adds:

1. **Road car target, race car physics.** iRacing's Porsches are race cars, such as the 911 GT3 Cup (992) and 911 GT3 R (992). Is the goal for any iRacing car to feel like it has road GT3 steering, or to replicate the race car's own system?
2. **Reference data sources.** Published EPS steering-feel studies, and your own real-car measurement if you have access to one: parked or on private ground only.

### 6.2 About the SimPro binary

SimPro Manager is the settings app. The effects themselves (damper, friction, inertia, filters) most likely run in the wheelbase firmware. A quick check settles it: close SimPro and see whether the effects still apply. If they do, decompiling the desktop app would mostly show how each slider is encoded and sent to the base, not the algorithms.

That encoding is still useful: it would let bench mode set SimPro knobs automatically during the Phase 1 sweeps, instead of you moving sliders by hand. The Linux driver project in the references may already document part of it.

Phase 1 black-box measurement gives the physical behaviour either way, so reverse engineering is an optional speed-up, not a prerequisite. Check Simagic's licence terms first, and keep any findings in this private repo.

## 7. First concrete steps

1. Rig logger in the fork.
2. Bench mode with safety caps.
3. Phase 1 run on your current setup with SimPro effects zeroed, giving rig profile v1.
4. Repeat while varying the SimPro knobs, giving the SimPro mapping.
5. Phase 2 iRacing experiments.

## References

- Simucube's definitions of damping, friction and inertia effects (generic, but similar across DD bases): https://docs.simucube.com/Tuner/wheelbase/WheelbaseEffects.html
- Community SimPro guides (starting values only, which they disagree on): https://simracingcockpit.gg/acc-simagic-settings/ and https://simracercentral.com/simagic-simpro-manager-guide/
- ISO 13674-1:2023, on-centre handling weave test: https://www.iso.org/standard/83233.html
- Simagic FFB protocol notes from the Linux driver project (useful if we ever need to bypass DirectInput): https://github.com/JacKeTUs/simagic-ff
