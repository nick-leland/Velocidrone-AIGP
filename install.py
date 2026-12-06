#!/usr/bin/env python3
"""Interactive & scriptable CLI installer for Velocidrone-AIGP BepInEx 5 mods & custom AIGP tracks.

Installs, builds, checks status, or uninstalls:
  - AigpGateMod      : 270x270cm AIGP Gate (VADR-TS-002) as a dedicated Track Editor item (stock gates untouched)
  - VelocidroneBridge: Auto-launch, direct UDP sticks/500Hz FRD IMU, 640x360 AIGP FPV camera stream & race observer
  - Custom Tracks    : AIGP VQ1, AIGP VQ1 3D, AIGP VQ2, and AIGP Oval installed into user11.db (auto-backs up user11.db.bak)

Examples:
  python install.py                                    # Interactive menu
  python install.py --mods both --tracks --yes         # Install both mods + custom AIGP tracks
  python install.py --mods gates --yes                 # Install only AigpGateMod
  python install.py --mods bridge --build              # Build VelocidroneBridge from source and install
  python install.py --status                           # Inspect detected VelociDrone dir, mods & tracks
  python install.py --uninstall both --remove-tracks   # Remove mods and custom AIGP tracks
"""

from __future__ import annotations

import argparse
import os
from pathlib import Path
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import urllib.request
import zipfile

REPO_ROOT = Path(__file__).resolve().parent
MODS_DIR = REPO_ROOT / "mods"
PREBUILT_DIR = REPO_ROOT / "prebuilt"
TRACKS_SCRIPT = REPO_ROOT / "tracks" / "install_tracks.py"

BEPINEX_VERSION = "5.4.23.2"
BEPINEX_ZIP_URL = (
    f"https://github.com/BepInEx/BepInEx/releases/download/v{BEPINEX_VERSION}/"
    f"BepInEx_win_x64_{BEPINEX_VERSION}.zip"
)

DEFAULT_USER_DB = (
    Path.home() / "AppData" / "LocalLow" / "velocidrone" / "VelociDrone" / "user11.db"
)

AIGP_TRACK_NAMES = ("AIGP VQ1", "AIGP VQ1 3D", "AIGP VQ2", "AIGP Oval")

MOD_INFO = {
    "gates": {
        "name": "AigpGateMod",
        "desc": "270x270cm AIGP Gate (1.5m opening) as dedicated Track Editor item (stock gates untouched)",
        "csproj": MODS_DIR / "AigpGateMod" / "AigpGateMod.csproj",
        "build_dll": MODS_DIR / "AigpGateMod" / "bin" / "Release" / "net472" / "AigpGateMod.dll",
        "prebuilt_dll": PREBUILT_DIR / "AigpGateMod" / "AigpGateMod.dll",
        "asset_src": MODS_DIR / "AigpGateMod" / "assets" / "aigpgate",
        "prebuilt_asset": PREBUILT_DIR / "AigpGateMod" / "aigpgate",
    },
    "bridge": {
        "name": "VelocidroneBridge",
        "desc": "Auto-launch, direct UDP sticks/500Hz FRD IMU, 640x360 AIGP FPV camera stream & race observer",
        "csproj": MODS_DIR / "VelocidroneBridge" / "VelocidroneBridge.csproj",
        "build_dll": MODS_DIR / "VelocidroneBridge" / "bin" / "Release" / "net472" / "VelocidroneBridge.dll",
        "prebuilt_dll": PREBUILT_DIR / "VelocidroneBridge.dll",
    },
}

MOD_ALIASES = {
    "both": ("gates", "bridge"),
    "all": ("gates", "bridge"),
    "gates": ("gates",),
    "aigpgatemod": ("gates",),
    "aigp": ("gates",),
    "gate": ("gates",),
    "bridge": ("bridge",),
    "miniflight": ("bridge",),
    "velocidronebridge": ("bridge",),
}


def parse_mod_selection(spec: str) -> list[str]:
    selected: list[str] = []
    for raw in spec.split(","):
        key = raw.strip().lower().replace("-", "").replace("_", "")
        if not key:
            continue
        if key not in MOD_ALIASES:
            valid = ", ".join(sorted(set(MOD_ALIASES.keys())))
            raise ValueError(f"Unknown mod {raw!r}. Valid choices: {valid}")
        for m in MOD_ALIASES[key]:
            if m not in selected:
                selected.append(m)
    if not selected:
        raise ValueError("No mods selected.")
    return selected


def detect_velocidrone_dir(explicit: Path | None = None) -> Path | None:
    if explicit is not None:
        return explicit if (explicit / "velocidrone.exe").exists() else None
    env_dir = os.environ.get("VELOCIDRONE_DIR")
    if env_dir:
        p = Path(env_dir)
        if (p / "velocidrone.exe").exists():
            return p
    for candidate in (
        Path.home() / "Downloads" / "production-launcher-windows" / "app",
        Path(r"C:\VelociDrone"),
        Path(r"D:\VelociDrone"),
        Path(r"C:\Program Files\VelociDrone"),
        Path(r"C:\Program Files (x86)\VelociDrone"),
    ):
        if (candidate / "velocidrone.exe").exists():
            return candidate
    return None


def has_bepinex(vd_dir: Path) -> bool:
    return (vd_dir / "BepInEx" / "core" / "BepInEx.dll").exists() and (
        (vd_dir / "winhttp.dll").exists() or (vd_dir / "doorstop_config.ini").exists()
    )


def install_bepinex(vd_dir: Path) -> None:
    print(f"Downloading BepInEx {BEPINEX_VERSION} (win_x64)...")
    with tempfile.TemporaryDirectory() as tmp:
        zip_path = Path(tmp) / "bepinex.zip"
        urllib.request.urlretrieve(BEPINEX_ZIP_URL, zip_path)
        print(f"Extracting BepInEx into {vd_dir}...")
        with zipfile.ZipFile(zip_path, "r") as zf:
            zf.extractall(vd_dir)
    (vd_dir / "BepInEx" / "plugins").mkdir(parents=True, exist_ok=True)
    print("BepInEx 5 installed successfully.")


def build_mod(mod_key: str, vd_dir: Path) -> Path:
    info = MOD_INFO[mod_key]
    dotnet = shutil.which("dotnet")
    if not dotnet:
        raise RuntimeError(
            "dotnet SDK not found on PATH. Install .NET SDK 8+ or run without --build to use prebuilt binaries."
        )
    csproj = info["csproj"]
    print(f"Building {info['name']} from source ({csproj.name})...")
    cmd = [
        dotnet,
        "build",
        str(csproj),
        "-c",
        "Release",
        f"-p:VelocidroneDir={vd_dir}",
    ]
    res = subprocess.run(cmd, capture_output=True, text=True)
    if res.returncode != 0:
        print(res.stdout)
        print(res.stderr, file=sys.stderr)
        raise RuntimeError(f"dotnet build failed for {info['name']} (exit code {res.returncode})")
    built_dll: Path = info["build_dll"]
    if not built_dll.exists():
        raise FileNotFoundError(f"Expected built assembly at {built_dll}")
    print(f"  Built {built_dll.name} ({built_dll.stat().st_size:,} bytes)")
    return built_dll


def install_mod(mod_key: str, vd_dir: Path, *, build_from_source: bool, update_prebuilt: bool = False) -> None:
    info = MOD_INFO[mod_key]
    plugins_dir = vd_dir / "BepInEx" / "plugins"
    plugins_dir.mkdir(parents=True, exist_ok=True)

    if build_from_source:
        dll_src = build_mod(mod_key, vd_dir)
        if update_prebuilt:
            info["prebuilt_dll"].parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(dll_src, info["prebuilt_dll"])
            print(f"  Updated {info['prebuilt_dll'].relative_to(REPO_ROOT)}")
    else:
        dll_src = info["prebuilt_dll"]
        if not dll_src.exists():
            print(f"  Prebuilt {dll_src.name} missing; building from source...")
            dll_src = build_mod(mod_key, vd_dir)

    if mod_key == "gates":
        target_dir = plugins_dir / "AigpGateMod"
        target_dir.mkdir(parents=True, exist_ok=True)
        shutil.copy2(dll_src, target_dir / "AigpGateMod.dll")
        asset_src = info["asset_src"] if info["asset_src"].exists() else info["prebuilt_asset"]
        if not asset_src.exists():
            raise FileNotFoundError(f"Missing AIGP gate Unity AssetBundle: {asset_src}")
        shutil.copy2(asset_src, target_dir / "aigpgate")
        print(f"[OK] Installed AigpGateMod -> {target_dir}")
    elif mod_key == "bridge":
        target_dll = plugins_dir / "VelocidroneBridge.dll"
        shutil.copy2(dll_src, target_dll)
        print(f"[OK] Installed VelocidroneBridge -> {target_dll}")


def uninstall_mod(mod_key: str, vd_dir: Path) -> None:
    plugins_dir = vd_dir / "BepInEx" / "plugins"
    if mod_key == "gates":
        target_dir = plugins_dir / "AigpGateMod"
        if target_dir.exists():
            shutil.rmtree(target_dir)
            print(f"[OK] Removed {target_dir}")
        else:
            print("[--] AigpGateMod is not installed.")
    elif mod_key == "bridge":
        target_dll = plugins_dir / "VelocidroneBridge.dll"
        if target_dll.exists():
            target_dll.unlink()
            print(f"[OK] Removed {target_dll}")
        else:
            print("[--] VelocidroneBridge is not installed.")


def run_tracks_installer(db_path: Path, *, remove: bool = False) -> None:
    cmd = [sys.executable, str(TRACKS_SCRIPT), "--db", str(db_path)]
    if remove:
        cmd.append("--remove")
    res = subprocess.run(cmd)
    if res.returncode != 0:
        raise RuntimeError(f"install_tracks.py failed (exit code {res.returncode})")


def installed_aigp_tracks(db_path: Path) -> list[str]:
    if not db_path.exists():
        return []
    import urllib.parse

    candidates = []
    for n in AIGP_TRACK_NAMES:
        candidates.append(n)
        candidates.append(urllib.parse.quote_plus(n))
    try:
        conn = sqlite3.connect(db_path)
        try:
            placeholders = ",".join("?" for _ in candidates)
            rows = conn.execute(
                f"SELECT name FROM tracks WHERE name IN ({placeholders})",
                candidates,
            ).fetchall()
            return [urllib.parse.unquote_plus(r[0]) for r in rows]
        finally:
            conn.close()
    except sqlite3.Error:
        return []


def print_status(vd_dir: Path, db_path: Path) -> None:
    plugins_dir = vd_dir / "BepInEx" / "plugins"
    bep_ok = has_bepinex(vd_dir)
    gate_dll = plugins_dir / "AigpGateMod" / "AigpGateMod.dll"
    gate_bundle = plugins_dir / "AigpGateMod" / "aigpgate"
    bridge_dll = plugins_dir / "VelocidroneBridge.dll"
    tracks = installed_aigp_tracks(db_path)
    backup = db_path.with_suffix(db_path.suffix + ".bak")

    print(f"VelociDrone dir   : {vd_dir}")
    print(f"BepInEx 5         : {'INSTALLED' if bep_ok else 'MISSING'}")
    print(
        f"AigpGateMod       : "
        f"{f'INSTALLED ({gate_dll.stat().st_size:,} B + bundle)' if gate_dll.exists() and gate_bundle.exists() else 'NOT INSTALLED'}"
    )
    print(
        f"VelocidroneBridge : "
        f"{f'INSTALLED ({bridge_dll.stat().st_size:,} B)' if bridge_dll.exists() else 'NOT INSTALLED'}"
    )
    print(
        f"Custom AIGP tracks: "
        f"{', '.join(tracks) if tracks else 'NOT INSTALLED'} (db={db_path}, backup={'YES' if backup.exists() else 'NO'})"
    )
    print(f".NET SDK (build)  : {'available' if shutil.which('dotnet') else 'not found (prebuilt mode works without it)'}")


def prompt_velocidrone_dir() -> Path:
    while True:
        raw = input("Enter VelociDrone install directory (containing velocidrone.exe): ").strip().strip('"')
        p = Path(raw)
        if (p / "velocidrone.exe").exists():
            return p
        print(f"  velocidrone.exe not found in {p}. Please try again.")


def interactive_flow(vd_dir: Path, db_path: Path) -> int:
    print("=" * 64)
    print("  Velocidrone-AIGP Mod & Track Installer")
    print("=" * 64)
    print_status(vd_dir, db_path)
    print()
    print("Choose an action:")
    print("  1) Install BOTH mods + custom AIGP tracks (Recommended)")
    print("  2) Install BOTH mods only (AigpGateMod + VelocidroneBridge)")
    print("  3) Install AigpGateMod + custom AIGP tracks only")
    print("  4) Install VelocidroneBridge only")
    print("  5) Build BOTH mods from source and install")
    print("  6) Uninstall BOTH mods")
    print("  7) Remove custom AIGP tracks from user11.db")
    print("  8) Quit")
    choice = input("\nSelect [1-8] (default 1): ").strip() or "1"

    if choice == "8":
        return 0
    if choice == "6":
        for m in ("gates", "bridge"):
            uninstall_mod(m, vd_dir)
        return 0
    if choice == "7":
        run_tracks_installer(db_path, remove=True)
        return 0

    if not has_bepinex(vd_dir):
        ans = input("\nBepInEx 5 is not installed in VelociDrone. Download & install it now? [Y/n]: ").strip().lower()
        if ans in ("", "y", "yes"):
            install_bepinex(vd_dir)
        else:
            print("Cancelled (BepInEx 5 is required).")
            return 1

    if choice == "1":
        for m in ("gates", "bridge"):
            install_mod(m, vd_dir, build_from_source=False)
        run_tracks_installer(db_path, remove=False)
    elif choice == "2":
        for m in ("gates", "bridge"):
            install_mod(m, vd_dir, build_from_source=False)
    elif choice == "3":
        install_mod("gates", vd_dir, build_from_source=False)
        run_tracks_installer(db_path, remove=False)
    elif choice == "4":
        install_mod("bridge", vd_dir, build_from_source=False)
    elif choice == "5":
        for m in ("gates", "bridge"):
            install_mod(m, vd_dir, build_from_source=True)
    else:
        print(f"Unknown choice: {choice}")
        return 1

    print("\nDone! Updated status:")
    print_status(vd_dir, db_path)
    return 0


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description=__doc__,
        formatter_class=argparse.RawDescriptionHelpFormatter,
    )
    parser.add_argument("--velocidrone-dir", type=Path, default=None, help="VelociDrone install directory containing velocidrone.exe")
    parser.add_argument("--db", type=Path, default=DEFAULT_USER_DB, help=f"Path to VelociDrone user11.db (default: {DEFAULT_USER_DB})")
    parser.add_argument("--mods", default=None, help="Mods to install: 'both', 'gates', 'bridge', or comma-separated")
    parser.add_argument("--tracks", action="store_true", help="Install custom AIGP tracks (VQ1, VQ1 3D, VQ2, Oval) into user11.db (auto-backs up .bak)")
    parser.add_argument("--remove-tracks", action="store_true", help="Remove custom AIGP tracks from user11.db")
    parser.add_argument("--build", action="store_true", help="Build selected mods from C# source with dotnet instead of copying prebuilt DLLs")
    parser.add_argument("--update-prebuilt", action="store_true", help="When used with --build, also refresh prebuilt/ in this repo")
    parser.add_argument("--install-bepinex", action="store_true", help="Download and install BepInEx 5 if missing")
    parser.add_argument("--uninstall", default=None, help="Uninstall mods: 'both', 'gates', or 'bridge'")
    parser.add_argument("--status", action="store_true", help="Show detected VelociDrone install, mods & tracks")
    parser.add_argument("-y", "--yes", action="store_true", help="Non-interactive mode (auto-confirm prompts)")
    args = parser.parse_args(argv)

    vd_dir = detect_velocidrone_dir(args.velocidrone_dir)
    if vd_dir is None:
        if args.yes:
            print("ERROR: Could not auto-detect VelociDrone install. Pass --velocidrone-dir or set VELOCIDRONE_DIR.", file=sys.stderr)
            return 1
        vd_dir = prompt_velocidrone_dir()

    if args.status:
        print_status(vd_dir, args.db)
        return 0

    if not args.mods and not args.uninstall and not args.tracks and not args.remove_tracks and not args.install_bepinex:
        return interactive_flow(vd_dir, args.db)

    if args.uninstall:
        for m in parse_mod_selection(args.uninstall):
            uninstall_mod(m, vd_dir)

    if args.remove_tracks:
        run_tracks_installer(args.db, remove=True)

    if args.install_bepinex and not has_bepinex(vd_dir):
        install_bepinex(vd_dir)

    if args.mods:
        if not has_bepinex(vd_dir):
            if args.yes:
                install_bepinex(vd_dir)
            else:
                ans = input("BepInEx 5 is missing. Download and install it now? [Y/n]: ").strip().lower()
                if ans in ("", "y", "yes"):
                    install_bepinex(vd_dir)
                else:
                    print("Aborted (BepInEx 5 required).", file=sys.stderr)
                    return 1
        for m in parse_mod_selection(args.mods):
            install_mod(
                m,
                vd_dir,
                build_from_source=args.build,
                update_prebuilt=args.update_prebuilt,
            )

    if args.tracks:
        run_tracks_installer(args.db, remove=False)

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
