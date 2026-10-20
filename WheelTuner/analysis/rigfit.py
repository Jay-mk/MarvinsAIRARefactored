"""WheelTuner rig analysis: fits the hands-off rig model to a bench-mode log.

    J * theta'' = K * u(t - Td) - b * theta' - tau_c * sgn(theta')

The log only identifies ratios (a = K/J, beta = b/J, c = tau_c/J) and the delay Td, because the torque scale is not
measured. Passing --full-scale-nm (the base's torque at full command, nominally the wheel force setting) turns them
into J, b and tau_c in SI units; treat those as provisional until a luggage-scale / known-mass anchor confirms the
torque scale. The model is fitted to angle against time by simulation, never by differentiating the signal.

Usage:
    python rigfit.py LOG.csv [--range-deg 900] [--full-scale-nm 10] [--out DIR]
"""

import argparse
import json
import math
import sys
from pathlib import Path

import numpy as np
import pandas as pd
from scipy.optimize import least_squares

import matplotlib

matplotlib.use("Agg")
import matplotlib.pyplot as plt


def load(csv_path: Path, range_deg: float):
    frame = pd.read_csv(csv_path)
    meta_path = csv_path.with_suffix(".json")
    meta = json.loads(meta_path.read_text()) if meta_path.exists() else {}

    frame = frame[frame["encoder_ok"] == 1].reset_index(drop=True)

    # normalized axis -1..1 spans the steering range; angle in radians, positive = the axis's positive direction
    frame["theta"] = frame["encoder_norm"] * math.radians(range_deg) / 2.0

    return frame, meta


def select_window(frame: pd.DataFrame):
    """The part of the log to fit: the marker==1 span if there is one, else from just before the first command."""
    if "marker" in frame.columns and (frame["marker"] == 1).any():
        selected = frame[frame["marker"] == 1]
        start = selected["time_s"].iloc[0]
        end = selected["time_s"].iloc[-1]
    else:
        moving = frame[frame["command"].abs() > 1e-6]

        if moving.empty:
            raise SystemExit("no command in this log - nothing to fit")

        start = max(frame["time_s"].iloc[0], moving["time_s"].iloc[0] - 0.3)
        end = frame["time_s"].iloc[-1]

    window = frame[(frame["time_s"] >= start) & (frame["time_s"] <= end)].reset_index(drop=True)

    return window.assign(t=window["time_s"] - window["time_s"].iloc[0])


def simulate(params, t, command):
    """Semi-implicit Euler on the logged sample times, with the command delayed by Td."""
    a, beta, c, delay = params

    delayed = np.interp(t - delay, t, command, left=0.0)

    theta = np.empty_like(t)
    omega = 0.0
    theta[0] = 0.0

    for i in range(1, len(t)):
        step = t[i] - t[i - 1]
        friction = c * math.tanh(omega / 0.02)
        omega += (a * delayed[i - 1] - beta * omega - friction) * step
        theta[i] = theta[i - 1] + omega * step

    return theta


def fit(window: pd.DataFrame):
    t = window["t"].to_numpy()
    command = window["command"].to_numpy()
    theta = window["theta"].to_numpy()
    theta = theta - theta[0]

    def residual(params):
        return simulate(params, t, command) - theta

    best = None

    # a few starting points, because friction and damping trade off against each other
    for a0, beta0, c0 in [(50.0, 1.0, 0.5), (200.0, 5.0, 2.0), (20.0, 0.2, 0.1)]:
        result = least_squares(
            residual,
            x0=[a0, beta0, c0, 0.005],
            bounds=([0.1, 0.0, 0.0, 0.0], [5000.0, 200.0, 100.0, 0.1]),
            x_scale=[50.0, 1.0, 0.5, 0.005],
        )

        if best is None or result.cost < best.cost:
            best = result

    rms = math.sqrt(2 * best.cost / len(t))

    return best.x, rms, theta, simulate(best.x, t, command)


def sweep_response(window: pd.DataFrame, out_base: Path):
    """Command-to-angle frequency response of a sweep. A free inertia shows -40 dB/decade and -180 degrees, the extra
    phase lag growing with frequency is the delay, and any bend in the magnitude is the firmware filter."""
    from scipy import signal

    rate = 360.0
    grid = np.arange(0.0, window["t"].iloc[-1], 1.0 / rate)
    command = np.interp(grid, window["t"], window["command"])
    theta = np.interp(grid, window["t"], window["theta"])
    theta = signal.detrend(theta)

    freqs, cross = signal.csd(command, theta, fs=rate, nperseg=1024, noverlap=768)
    _, power = signal.csd(command, command, fs=rate, nperseg=1024, noverlap=768)

    response = cross / np.maximum(power, 1e-18)
    band = (freqs >= 1.5) & (freqs <= 45.0) & (power > 1e-4 * power.max())

    figure, (top, bottom) = plt.subplots(2, 1, sharex=True, figsize=(10, 6))
    top.semilogx(freqs[band], 20 * np.log10(np.abs(response[band])))
    top.set_ylabel("|angle / command| (dB re rad)")
    bottom.semilogx(freqs[band], np.degrees(np.unwrap(np.angle(response[band]))))
    bottom.set_ylabel("phase (deg)")
    bottom.set_xlabel("frequency (Hz)")
    figure.suptitle(out_base.name + " - sweep frequency response")
    figure.tight_layout()
    figure.savefig(out_base.with_name(out_base.name + "-response.png"), dpi=110)

    print(f"wrote {out_base.name}-response.png")


BREAKAWAY_DEG = 0.5


def looks_like_ramp(window: pd.DataFrame, meta: dict) -> bool:
    if "ramp" in str(meta.get("test", "")).lower():
        return True

    magnitude = window["command"].abs().to_numpy()
    distinct = len(np.unique(np.round(magnitude, 5)))

    # many distinct command values that only ever grow (then possibly hold) can only be a ramp
    return distinct > 50 and bool(np.all(np.diff(magnitude) >= -1e-5))


def analyse_ramp(window: pd.DataFrame, full_scale_nm, out_base: Path):
    """Breakaway: the command at which the rim has moved BREAKAWAY_DEG from where it sat."""
    theta = window["theta"].to_numpy()
    moved = np.abs(theta - theta[0]) >= math.radians(BREAKAWAY_DEG)

    if not moved.any():
        print("no breakaway: the rim never moved by half a degree")

        return {}

    index = int(np.argmax(moved))
    command = float(abs(window["command"].iloc[index]))

    print(f"breakaway at t = {window['t'].iloc[index]:.2f} s, command {command:.4f} of full scale")

    summary = {"breakaway_command": command, "breakaway_t_s": float(window["t"].iloc[index])}

    if full_scale_nm:
        print(f"breakaway torque = {command * full_scale_nm:.3f} Nm  (UNVERIFIED torque scale)")

        summary["breakaway_nm_assumed"] = command * full_scale_nm

    figure, (top, bottom) = plt.subplots(2, 1, sharex=True, figsize=(10, 6))
    top.plot(window["t"], np.degrees(theta - theta[0]))
    top.axvline(window["t"].iloc[index], color="r", linestyle=":")
    top.set_ylabel("angle from start (deg)")
    bottom.plot(window["t"], window["command"])
    bottom.set_ylabel("command")
    bottom.set_xlabel("time (s)")
    figure.suptitle(out_base.name + " - ramp to breakaway")
    figure.tight_layout()
    figure.savefig(out_base.with_suffix(".png"), dpi=110)

    return summary


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("csv", type=Path)
    parser.add_argument("--range-deg", type=float, default=900.0, help="steering range the axis spans (SimPro angle)")
    parser.add_argument("--full-scale-nm", type=float, default=None, help="torque at full command, for SI conversion")
    parser.add_argument("--out", type=Path, default=None)
    arguments = parser.parse_args()

    frame, meta = load(arguments.csv, arguments.range_deg)
    window = select_window(frame)

    if meta.get("test"):
        print(f"test: {meta['test']}")

    print(f"{len(window)} samples, {window['t'].iloc[-1]:.2f} s")

    out_dir = arguments.out or arguments.csv.parent / "analysis"
    out_dir.mkdir(parents=True, exist_ok=True)

    base = out_dir / arguments.csv.stem

    if looks_like_ramp(window, meta):
        summary = analyse_ramp(window, arguments.full_scale_nm, base)

        base.with_suffix(".fit.json").write_text(json.dumps(summary, indent=2))

        return

    if "sweep" in str(meta.get("test", "")).lower():
        sweep_response(window, base)

    (a, beta, c, delay), rms, measured, fitted = fit(window)

    print(f"a = K/J        = {a:8.2f} rad/s^2 per full command")
    print(f"beta = b/J     = {beta:8.3f} 1/s")
    print(f"c = tau_c/J    = {c:8.3f} rad/s^2")
    print(f"Td (delay)     = {delay * 1000:8.2f} ms")
    print(f"fit rms        = {math.degrees(rms):8.3f} deg  (peak travel {math.degrees(np.ptp(measured)):.1f} deg)")

    summary = {"a_rad_s2": a, "beta_per_s": beta, "c_rad_s2": c, "delay_s": delay, "rms_rad": rms}

    if arguments.full_scale_nm:
        inertia = arguments.full_scale_nm / a
        summary.update(
            {
                "full_scale_nm_assumed": arguments.full_scale_nm,
                "J_kg_m2": inertia,
                "b_Nm_s_per_rad": beta * inertia,
                "tau_c_Nm": c * inertia,
            }
        )

        print(f"-- with {arguments.full_scale_nm:g} Nm at full command (UNVERIFIED torque scale) --")
        print(f"J              = {inertia:8.4f} kg*m^2")
        print(f"b              = {beta * inertia:8.4f} Nm*s/rad")
        print(f"tau_c          = {c * inertia:8.4f} Nm")

    figure, (top, bottom) = plt.subplots(2, 1, sharex=True, figsize=(10, 6))
    top.plot(window["t"], np.degrees(measured), label="measured")
    top.plot(window["t"], np.degrees(fitted), "--", label="fit")
    top.set_ylabel("angle (deg)")
    top.legend()
    bottom.plot(window["t"], window["command"])
    bottom.set_ylabel("command")
    bottom.set_xlabel("time (s)")
    figure.suptitle(arguments.csv.name)
    figure.tight_layout()

    figure.savefig(base.with_suffix(".png"), dpi=110)
    base.with_suffix(".fit.json").write_text(json.dumps(summary, indent=2))

    print(f"wrote {base.with_suffix('.png')}")


if __name__ == "__main__":
    sys.exit(main())
