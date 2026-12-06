# Velocidrone-AIGP

BepInEx 5 mod pack and custom track installer for running **AI Grand Prix (AIGP)** gates, courses, and closed-loop **Vision + IMU** autonomous flight in **VelociDrone**.

## What's Included

1. **`AigpGateMod`** (`mods/AigpGateMod/`)
   - Registers the official **AIGP Gate** (`2.70 × 2.70 m` outer frame, `1.50 × 1.50 m` inner opening, `0.14 m` depth, VADR-TS-002 spec) as a dedicated Track Editor item (`prefabId=9001`, `"DefaultAigpGate"`).
   - **Stock VelociDrone gates and tracks are 100% untouched.**
   - Exact 4-bar solid frame collider + `1.50 × 1.50 × 0.60 m` CheckPoint trigger aligned to `+Z` forward passage, plus `F8` preview spawn.

2. **`VelocidroneBridge`** (`mods/VelocidroneBridge/`)
   - **100% dormant during normal play** when no `MINIFLIGHT_*` environment variables are set.
   - Auto-launches any scenery/track + quad, injects direct local UDP sticks/arm/reset (`127.0.0.1:9012`, zero `vgamepad`, zero window focus), streams `FixedUpdate` 500 Hz NED kinematics + true FRD specific-force IMU (`127.0.0.1:9011`), streams HUD-free `640×360` AIGP-spec FPV camera frames (`fx=fy=320`, `cx=320`, `cy=180`, `+20°` tilt, `127.0.0.1:9015`), and publishes native gate centers and race lifecycle events to `race-status.jsonl`.

3. **Custom AIGP Tracks** (`tracks/install_tracks.py`)
   - Installs four native VelociDrone tracks on `Empty Scene Day` (`BlankCanvas`, flat `y=0` plateau) using the AIGP Gate item:
     - **`AIGP VQ1`** — 6-gate VQ1 slalom (flat ground-level)
     - **`AIGP VQ1 3D`** — 6-gate VQ1 preserving 3D elevation profile
     - **`AIGP VQ2`** — 17-gate VQ2 technical 3D course
     - **`AIGP Oval`** — 8-gate closed AIGP circuit
   - Automatically creates a one-time backup (`user11.db.bak`) alongside VelociDrone's `user11.db` before making any edits.

## Quick Install

Requires **Python 3** and **VelociDrone** (Windows). Prebuilt deterministic DLLs are bundled in `prebuilt/`, so no .NET SDK is required unless building from source (`--build`).

```powershell
# Interactive menu
.\install.ps1

# One-shot install of both mods + all 4 custom AIGP tracks (auto-installs BepInEx 5 if missing)
.\install.ps1 --mods both --tracks --yes

# Check installation status
.\install.ps1 --status

# Build from C# source (requires .NET 8 SDK)
.\install.ps1 --mods both --build --update-prebuilt

# Uninstall mods and/or remove custom tracks
.\install.ps1 --uninstall both --remove-tracks
```

## Closed-Loop Vision Flight (with `miniflight` + `AIGP_MPE`)

```powershell
# High-speed PUM 3D trajectory on pure Vision + IMU (~15.3 m/s, 12.66 s)
$env:MF_MODEL='kpt8'
python -m target.velocidrone.simulator `
  --vision `
  --track "AIGP VQ1" `
  --quad "TBS Oblivion" `
  --laps 1 `
  --profile target/velocidrone/.runtime/tbs_oblivion.profile.json `
  --plan target/velocidrone/.runtime/aigp_vq1_pum_fast.npz `
  --hz 100 `
  --mute

# Baseline 4 m/s gate-to-gate Vision + IMU pilot
$env:MF_MODEL='kpt8'
python -m target.velocidrone.simulator `
  --vision `
  --track "AIGP VQ1" `
  --quad "TBS Oblivion" `
  --laps 1 `
  --profile target/velocidrone/.runtime/tbs_oblivion.profile.json `
  --hz 50 `
  --mute
```

Verified live on `AIGP VQ1` (`TBS Oblivion`, zero-shot 8-keypoint YOLO + `VisionImuEKF`, zero ground-truth position/attitude used for control):
- **PUM + Vision + IMU (`15.3 m/s`):** **6/6 gates**, `completed=True`, `valid=True`, **0 collisions**, `12.66 s` official (`11.2 s` flight), `280` accepted fixes (`1` chi² rejection), `0.147 m` 3D MAE (`0.021 m` vertical MAE), `0.056° / 0.028° / 0.236°` attitude MAE.
- **Gate-to-gate Vision + IMU (`4.0 m/s`):** **6/6 gates**, `completed=True`, `valid=True`, **0 collisions**, `42.68 s`, `918` accepted fixes (`0` chi² rejections), `0.259 m` 3D MAE (`0.042 m` vertical MAE).
