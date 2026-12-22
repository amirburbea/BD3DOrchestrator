#!/usr/bin/env python3
"""Persistent single-TCP MV-HEVC encoder server for UTM Windows ARM64 -> native macOS ARM64 x265_mv."""
import argparse
import json
import os
import shlex
import shutil
import socket
import subprocess
import sys
import tempfile
import time
from pathlib import Path

CHUNK = 4 * 1024 * 1024

def recv_line(sock: socket.socket) -> bytes:
    data = bytearray()
    while True:
        b = sock.recv(1)
        if not b:
            raise ConnectionError("Client disconnected before sending header line")
        if b == b"\n":
            return bytes(data)
        data.extend(b)
        if len(data) > 65536:
            raise ValueError("Header line too long")

def send_file(sock: socket.socket, path: Path) -> int:
    total = 0
    with path.open("rb") as f:
        while True:
            chunk = f.read(CHUNK)
            if not chunk:
                break
            sock.sendall(chunk)
            total += len(chunk)
    return total

def enable_keepalive(sock: socket.socket) -> None:
    try:
        sock.setsockopt(socket.SOL_SOCKET, socket.SO_KEEPALIVE, 1)
        if sys.platform == "darwin":
            sock.setsockopt(socket.IPPROTO_TCP, getattr(socket, "TCP_KEEPALIVE", 0x10), 60)
        elif hasattr(socket, "TCP_KEEPIDLE"):
            sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_KEEPIDLE, 60)
        if hasattr(socket, "TCP_KEEPINTVL"):
            sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_KEEPINTVL, 30)
        if hasattr(socket, "TCP_KEEPCNT"):
            sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_KEEPCNT, 10)
    except OSError as exc:
        print(f"[mvhevc_server] Keepalive setup skipped: {exc}", flush=True)

def handle_client(conn: socket.socket, addr, x265_bin: str, stage_root: Path, keep: bool) -> None:
    enable_keepalive(conn)
    print(f"[mvhevc_server] Connected from {addr[0]}:{addr[1]}", flush=True)
    header_raw = recv_line(conn)
    header = json.loads(header_raw.decode("utf-8"))
    job = str(header.get("job", "job"))
    flags_raw = header.get("flags", "")
    if isinstance(flags_raw, list):
        flags = [str(x) for x in flags_raw]
    else:
        flags = shlex.split(str(flags_raw))
    pools = header.get("pools")

    safe_job = "".join(c if c.isalnum() or c in " -_.()" else "_" for c in job).strip() or "job"
    stage_dir = Path(tempfile.mkdtemp(prefix=f"{safe_job}_", dir=str(stage_root)))
    mv_cfg = stage_dir / "mv_config.cfg"
    mv_cfg.write_text("--num-views 2\n--format 2\n--input -\n", encoding="utf-8")
    out_265 = stage_dir / "MKV3D_3D.265"
    out_csv = stage_dir / "x265_mv.csv"
    log_file = stage_dir / "encode.log"

    cmd = [
        "/usr/bin/caffeinate", "-i",
        x265_bin,
        "--y4m",
        "--multiview-config", str(mv_cfg),
        *flags,
        "--csv", str(out_csv),
        "--output", str(out_265),
    ]
    if pools:
        cmd += ["--pools", str(pools)]

    print(f"[mvhevc_server] Job='{job}' stage={stage_dir}", flush=True)
    print(f"[mvhevc_server] Cmd: {' '.join(cmd)}", flush=True)

    t0 = time.monotonic()
    total_in = 0
    buf = bytearray(CHUNK)
    view = memoryview(buf)
    rc = 1
    try:
        with log_file.open("wb") as lf:
            proc = subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=lf, stderr=subprocess.STDOUT)
            assert proc.stdin is not None
            try:
                while True:
                    n = conn.recv_into(view)
                    if n == 0:
                        break
                    proc.stdin.write(view[:n])
                    total_in += n
            except BrokenPipeError:
                print("[mvhevc_server] x265_mv closed stdin early", flush=True)
            finally:
                try:
                    proc.stdin.close()
                except BrokenPipeError:
                    pass
            rc = proc.wait()

        dt = time.monotonic() - t0
        hevc_bytes = out_265.stat().st_size if out_265.exists() else 0
        csv_bytes = out_csv.stat().st_size if out_csv.exists() else 0
        print(
            f"[mvhevc_server] Finished '{job}': exit={rc}, in={total_in/1e9:.2f}GB, "
            f"hevc={hevc_bytes/1e9:.2f}GB, csv={csv_bytes}B, time={dt:.1f}s",
            flush=True,
        )

        resp = json.dumps({"exit": rc, "hevc_bytes": hevc_bytes, "csv_bytes": csv_bytes}) + "\n"
        confirmed = False
        try:
            conn.sendall(resp.encode("utf-8"))
            if hevc_bytes > 0:
                send_file(conn, out_265)
            if csv_bytes > 0:
                send_file(conn, out_csv)

            conn.settimeout(300.0)
            ack = recv_line(conn).decode("utf-8", errors="replace").strip()
            confirmed = ack == "OK"
            if not confirmed:
                print(f"[mvhevc_server] Client did not confirm OK (got {ack!r}); keeping {stage_dir}", flush=True)
        except (BrokenPipeError, ConnectionResetError, OSError) as exc:
            print(f"[mvhevc_server] Client connection lost before transfer finished ({exc}); keeping {stage_dir}", flush=True)
        except Exception as exc:
            print(f"[mvhevc_server] No client OK confirmation ({exc}); keeping {stage_dir}", flush=True)
    finally:
        conn.close()
        if not keep and rc == 0 and locals().get("confirmed", False):
            shutil.rmtree(stage_dir, ignore_errors=True)
            print(f"[mvhevc_server] Cleaned up {stage_dir}", flush=True)
        else:
            print(f"[mvhevc_server] KEEPING stage={stage_dir}", flush=True)

def main() -> int:
    ap = argparse.ArgumentParser(description="Persistent MV-HEVC TCP server for UTM macOS host.")
    ap.add_argument("--bind", default="192.168.64.1")
    ap.add_argument("--port", type=int, default=5055)
    ap.add_argument("--x265", default=str(Path.home() / "bin" / "x265_mv"))
    ap.add_argument("--stage-dir", default=str(Path.home() / "Movies" / "mvhevc_stage"))
    ap.add_argument("--keep", action="store_true", help="Keep staged files after sending back")
    args = ap.parse_args()

    stage_root = Path(args.stage_dir).expanduser().resolve()
    stage_root.mkdir(parents=True, exist_ok=True)

    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind((args.bind, args.port))
    srv.listen(4)
    print(f"[mvhevc_server] Listening on {args.bind}:{args.port} (stage={stage_root})", flush=True)

    while True:
        conn, addr = srv.accept()
        try:
            handle_client(conn, addr, args.x265, stage_root, args.keep)
        except Exception as exc:
            print(f"[mvhevc_server] ERROR: {exc}", flush=True)
            try:
                conn.close()
            except Exception:
                pass

if __name__ == "__main__":
    sys.exit(main())
