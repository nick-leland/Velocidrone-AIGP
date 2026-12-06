"""Generate and install native VelociDrone tracks using the AIGP Gate (prefab ID 9001).

Tracks installed into VelociDrone's local user11.db (Empty Scene Day / BlankCanvas, scene_id=16):
  - AIGP VQ1  (6 AIGP gates matching official AIGP Virtual Qualifier 1 relative 3D layout)
  - AIGP VQ2  (17 AIGP gates matching official AIGP Virtual Qualifier 2 relative 3D layout)
  - AIGP Oval (8-gate closed AIGP circuit for continuous multi-lap vision & planning tests)

Requires AigpGateMod.dll + aigpgate AssetBundle installed in VelociDrone's BepInEx/plugins.
"""

from __future__ import annotations

import argparse
import json
import math
from pathlib import Path
import sqlite3
import urllib.parse

AIGP_GATE_PREFAB_ID = 9001
START_GRID_PREFAB_ID = 90
BLANK_CANVAS_SCENE_ID = 16
GATE_LIFT_M = 1.35  # AigpGateMod places opening center at y = +1.35m above gate root

DEFAULT_USER_DB = Path.home() / "AppData" / "LocalLow" / "velocidrone" / "VelociDrone" / "user11.db"

# Official AIGP VQ1 gate centers in NED (relative to start pad at (0, 0, 0)).
VQ1_GATES_NED: list[tuple[float, float, float]] = [
    (-23.298, -0.400, -1.100),
    (-46.894, -2.500, +4.000),
    (-74.594, +1.200, +12.600),
    (-111.494, -5.100, +23.500),
    (-135.494, -0.800, +24.287),
    (-159.194, -4.400, +24.900),
]

# Official AIGP VQ2 gate centers in NED (relative to start pad at (0, 0, 0)).
VQ2_GATES_NED: list[tuple[float, float, float]] = [
    (0.062, -10.978, -0.600),
    (8.914, -26.665, -3.063),
    (11.614, -34.865, -2.363),
    (3.463, -43.897, -1.200),
    (-13.301, -58.572, -0.500),
    (-21.801, -78.372, -0.500),
    (-21.801, -93.272, -5.600),
    (-11.801, -103.672, -6.000),
    (-0.601, -107.172, -5.200),
    (10.234, -114.652, -4.636),
    (9.099, -124.252, -4.100),
    (3.799, -139.372, -0.600),
    (-9.301, -152.572, -2.700),
    (-19.101, -161.372, -3.200),
    (-13.301, -171.472, -3.200),
    (-3.615, -181.600, -1.138),
    (-2.201, -202.172, -0.600),
]


def _ned_to_unity(n: float, e: float, d: float) -> tuple[float, float, float]:
    """Convert NED (north, east, down) to Unity (x=east, y=-down, z=north)."""
    return (e, -d, n)


def _yaw_quat_vd(dx: float, dz: float) -> list[int]:
    """Unity Y-up yaw quaternion facing (dx, 0, dz), encoded as VelociDrone [w, x, y, z] * 1000."""
    yaw = math.atan2(dx, dz)
    w = math.cos(0.5 * yaw)
    y = math.sin(0.5 * yaw)
    return [int(round(w * 1000.0)), 0, int(round(y * 1000.0)), 0]


def _start_grid_quat_vd(dx: float, dz: float) -> list[int]:
    """Quaternion for VelociDrone's DefaultStartGrid (prefab 90) so spawned quad sits level facing (dx, 0, dz).

    DefaultStartGrid's internal spawn child carries a cyclic axis permutation
    (quad +X = grid +Y, quad +Y = grid +Z, quad +Z = grid +X, i.e. q_child = (+0.5,+0.5,+0.5,+0.5)),
    so we post-multiply q_y(yaw) by q_child^-1 = (-0.5,-0.5,-0.5,+0.5).
    """
    yaw = math.atan2(dx, dz)
    w1, x1, y1, z1 = math.cos(0.5 * yaw), 0.0, math.sin(0.5 * yaw), 0.0
    w2, x2, y2, z2 = 0.5, -0.5, -0.5, -0.5
    w = w1 * w2 - x1 * x2 - y1 * y2 - z1 * z2
    x = w1 * x2 + x1 * w2 + y1 * z2 - z1 * y2
    y = w1 * y2 - x1 * z2 + y1 * w2 + z1 * x2
    z = w1 * z2 + x1 * y2 - y1 * x2 + z1 * w2
    return [int(round(w * 1000.0)), int(round(x * 1000.0)), int(round(y * 1000.0)), int(round(z * 1000.0))]


def _pos_vd(x: float, y: float, z: float) -> list[int]:
    return [int(round(x * 100.0)), int(round(y * 100.0)), int(round(z * 100.0))]


def build_track_json(
    gates_ned: list[tuple[float, float, float]],
    *,
    spawn_ned: tuple[float, float, float] = (0.0, 0.0, 0.0),
    offset_ne: tuple[float, float] = (0.0, 0.0),
    vertical_lift_m: float = 0.0,
    circuit: bool = False,
    flatten_vertical: bool = False,
) -> str:
    """Build a plain-text VelociDrone track JSON string using AIGP Gate (ID 9001)."""
    off_n, off_e = offset_ne
    pts_u = []
    for n, e, d in gates_ned:
        x, y, z = _ned_to_unity(n + off_n, e + off_e, d)
        if flatten_vertical:
            y = GATE_LIFT_M + vertical_lift_m
        else:
            y = y + vertical_lift_m
        pts_u.append((x, y, z))

    sx, sy, sz = _ned_to_unity(spawn_ned[0] + off_n, spawn_ned[1] + off_e, spawn_ned[2])
    if flatten_vertical:
        sy = 0.0
    else:
        sy = max(0.0, sy + vertical_lift_m)

    # Shift gates vertically so even the lowest gate bottom rests at or above y=0.
    min_center_y = min(p[1] for p in pts_u)
    if min_center_y < GATE_LIFT_M:
        extra = GATE_LIFT_M - min_center_y
        pts_u = [(x, y + extra, z) for (x, y, z) in pts_u]
        if not flatten_vertical:
            sy += extra

    gate_entries = []
    n_gates = len(pts_u)
    for i, (x, y, z) in enumerate(pts_u):
        # Compute smooth horizontal gate normal along track tangent.
        if i == 0:
            prev_x, _, prev_z = (pts_u[-1] if circuit else (sx, sy, sz))
            next_x, _, next_z = pts_u[1] if n_gates > 1 else (x, y, z + 1.0)
        elif i == n_gates - 1:
            prev_x, _, prev_z = pts_u[i - 1]
            next_x, _, next_z = (pts_u[0] if circuit else (x + (x - prev_x), y, z + (z - prev_z)))
        else:
            prev_x, _, prev_z = pts_u[i - 1]
            next_x, _, next_z = pts_u[i + 1]

        dx = next_x - prev_x
        dz = next_z - prev_z
        if math.hypot(dx, dz) < 1e-3:
            dx, dz = 0.0, 1.0

        # AigpGateMod lifts visual & trigger by +GATE_LIFT_M above the gate root,
        # so place the gate root at y - GATE_LIFT_M to put opening_center at exact y!
        root_y = max(0.0, y - GATE_LIFT_M)
        gate_entries.append({
            "prefab": AIGP_GATE_PREFAB_ID,
            "trans": {
                "pos": _pos_vd(x, root_y, z),
                "rot": _yaw_quat_vd(dx, dz),
                "scale": [100, 100, 100],
            },
            "gate": i,
            "start": (i == 0),
            "finish": ((not circuit and i == n_gates - 1) or (circuit and i == 0)),
            "lap1only": False,
        })

    # Place DefaultStartGrid flush on BlankCanvas's flat y=0 grass (+0.05m to avoid z-fighting).
    g0x, _, g0z = pts_u[0]
    start_rot = _start_grid_quat_vd(g0x - sx, g0z - sz)
    barriers = [
        {
            "prefab": START_GRID_PREFAB_ID,
            "trans": {
                "pos": _pos_vd(sx, sy + 0.05, sz),
                "rot": start_rot,
                "scale": [100, 100, 100],
            },
        }
    ]

    return json.dumps({"gates": gate_entries, "barriers": barriers}, separators=(",", ":"))


def build_all_tracks() -> dict[str, tuple[int, str]]:
    """Return mapping of display track name -> (scene_id, track_json).

    BlankCanvas (Empty Scene Day) flat y=0 grass plateau sits over roughly
    N in [20, 150], E in [-155, -80] (matching stock 'level 02 gates' at
    N in [22, 146], E in [-144, -89]), so every track is anchored squarely on
    the flat plateau preserving exact relative AIGP geometry.
    """
    vq1_flat_json = build_track_json(
        VQ1_GATES_NED, spawn_ned=(0.0, 0.0, 0.0), offset_ne=(145.0, -110.0), flatten_vertical=True
    )
    vq1_3d_json = build_track_json(
        VQ1_GATES_NED, spawn_ned=(0.0, 0.0, 0.0), offset_ne=(145.0, -110.0), vertical_lift_m=1.0, flatten_vertical=False
    )
    vq2_json = build_track_json(
        VQ2_GATES_NED, spawn_ned=(0.0, 0.0, 0.0), offset_ne=(85.0, -90.0), vertical_lift_m=0.85, flatten_vertical=False
    )

    oval_gates: list[tuple[float, float, float]] = [
        (16.0, 0.0, -1.35),
        (36.0, -6.0, -1.85),
        (52.0, -22.0, -2.35),
        (36.0, -38.0, -1.85),
        (16.0, -44.0, -1.35),
        (-4.0, -38.0, -1.85),
        (-16.0, -22.0, -1.35),
        (-4.0, -6.0, -1.35),
    ]
    oval_json = build_track_json(
        oval_gates, spawn_ned=(0.0, 0.0, 0.0), offset_ne=(80.0, -90.0), circuit=True, flatten_vertical=False
    )

    return {
        "AIGP VQ1": (BLANK_CANVAS_SCENE_ID, vq1_flat_json),
        "AIGP VQ1 3D": (BLANK_CANVAS_SCENE_ID, vq1_3d_json),
        "AIGP VQ2": (BLANK_CANVAS_SCENE_ID, vq2_json),
        "AIGP Oval": (BLANK_CANVAS_SCENE_ID, oval_json),
    }


def install_tracks(db_path: Path = DEFAULT_USER_DB, *, remove: bool = False) -> list[tuple[str, int]]:
    if not db_path.exists():
        raise FileNotFoundError(f"VelociDrone user11.db not found at {db_path}")

    # Create a one-time backup alongside user11.db before modifying it.
    backup_path = db_path.with_suffix(db_path.suffix + ".bak")
    if not backup_path.exists():
        import shutil
        shutil.copy2(db_path, backup_path)
        print(f"Backed up {db_path} -> {backup_path}")

    tracks = build_all_tracks()
    installed: list[tuple[str, int]] = []
    conn = sqlite3.connect(str(db_path))
    try:
        cur = conn.cursor()
        for name, (scene_id, payload) in tracks.items():
            encoded_name = urllib.parse.quote_plus(name)
            existing = cur.execute(
                "SELECT id FROM tracks WHERE name = ? OR name = ?",
                (encoded_name, name),
            ).fetchall()
            if remove:
                for (tid,) in existing:
                    cur.execute("DELETE FROM tracks WHERE id = ?", (tid,))
                continue
            if existing:
                tid = existing[0][0]
                cur.execute(
                    "UPDATE tracks SET scene_id = ?, name = ?, value = ?, protected_track = 0, date = datetime('now') WHERE id = ?",
                    (scene_id, encoded_name, payload, tid),
                )
            else:
                cur.execute(
                    "INSERT INTO tracks (scene_id, name, value, protected_track, online_id, rating, favourite, date, type) "
                    "VALUES (?, ?, ?, 0, 0, 0, 1, datetime('now'), 0)",
                    (scene_id, encoded_name, payload),
                )
                tid = cur.lastrowid
            installed.append((name, int(tid)))
        conn.commit()
    finally:
        conn.close()
    return installed


def main(argv: list[str] | None = None) -> None:
    parser = argparse.ArgumentParser(description="Install custom AIGP tracks into VelociDrone user11.db.")
    parser.add_argument("--db", type=Path, default=DEFAULT_USER_DB, help="Path to VelociDrone user11.db")
    parser.add_argument("--remove", action="store_true", help="Remove installed AIGP tracks from user11.db")
    args = parser.parse_args(argv)

    if args.remove:
        install_tracks(args.db, remove=True)
        print(f"Removed custom AIGP tracks from {args.db}")
    else:
        res = install_tracks(args.db)
        for name, tid in res:
            print(f"Installed '{name}' (id={tid}, scene=Empty Scene Day / BlankCanvas) into {args.db}")


if __name__ == "__main__":
    main()
