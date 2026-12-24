#!/usr/bin/env python3
"""Persistent single-TCP encoder server for UTM Windows ARM64 -> native macOS ARM64 (x265_mv / x264)."""
import argparse
import json
import os
import re
import secrets
import shlex
import shutil
import socket
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path
from typing import Dict

CHUNK = 4 * 1024 * 1024
X264_ENCODED_RE = re.compile(r"encoded\s+(\d+)\s+frames", re.IGNORECASE)
X265_PROGRESS_RE = re.compile(r"(\d+)\s+frames:\s+([\d.]+)\s+fps,\s+([\d.]+)\s+kb/s")
X264_PROGRESS_RE = re.compile(
    r"(?:\[\s*([\d.]+)%\]\s+)?(\d+)/(\d+)\s+frames,\s+([\d.]+)\s+fps,\s+([\d.]+)\s+kb/s(?:,\s+eta\s+([\d:]+))?"
)
PENDING_ACKS: Dict[str, Path] = {}
ACK_CAFFEINATE: Dict[str, subprocess.Popen] = {}
ACK_CAFFEINATE_SECONDS = 300
ENCODE_LOCK = threading.Lock()
STATUS_LOCK = threading.Lock()
CURRENT_STATUS: Dict = {"state": "idle"}


def start_caffeinate(timeout_s: int = 0) -> subprocess.Popen:
    args = ["/usr/bin/caffeinate", "-ims", "-w", str(os.getpid())]
    if timeout_s > 0:
        args += ["-t", str(timeout_s)]
    return subprocess.Popen(args, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


def stop_caffeinate(proc) -> None:
    if proc is None:
        return
    try:
        proc.terminate()
        proc.wait(timeout=2)
    except Exception:
        try:
            proc.kill()
        except Exception:
            pass


def recv_line(sock: socket.socket) -> bytes:
    data = bytearray()
    while True:
        b = sock.recv(1)
        if not b:
            raise ConnectionError("Client disconnected before sending header line")
        if b == b"\n":
            return bytes(data)
        data.extend(b)
        if len(data) > 262144:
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
        print(f"[encode_server] Keepalive setup skipped: {exc}", flush=True)


def parse_x264_encoded_frames(log_file: Path):
    if not log_file.exists():
        return None
    try:
        text = log_file.read_text(encoding="utf-8", errors="replace")
    except OSError:
        return None
    m = X264_ENCODED_RE.search(text)
    return int(m.group(1)) if m else None


def read_log_tail(log_file: Path, max_bytes: int = 2048) -> str:
    if not log_file.exists():
        return ""
    try:
        with log_file.open("rb") as f:
            f.seek(0, os.SEEK_END)
            size = f.tell()
            if size > max_bytes:
                f.seek(size - max_bytes)
            else:
                f.seek(0)
            return f.read().decode("utf-8", errors="replace")
    except OSError:
        return ""


def get_status_snapshot() -> Dict:
    with STATUS_LOCK:
        snap = dict(CURRENT_STATUS)
    if snap.get("state") != "encoding":
        return snap
    log_path = snap.pop("_log_file", None)
    out_path = snap.pop("_out_video", None)
    t0 = snap.pop("_t0", None)
    if isinstance(t0, float):
        snap["elapsed_s"] = round(time.monotonic() - t0, 1)
    if isinstance(out_path, Path) and out_path.exists():
        try:
            snap["output_bytes"] = out_path.stat().st_size
        except OSError:
            pass
    if isinstance(log_path, Path):
        tail = read_log_tail(log_path).replace("\r", "\n")
        codec = snap.get("codec", "x265_mv")
        if codec == "x264":
            matches = list(X264_PROGRESS_RE.finditer(tail))
            if matches:
                m = matches[-1]
                if m.group(1):
                    snap["pct"] = float(m.group(1))
                snap["frames"] = int(m.group(2))
                snap["total_frames"] = int(m.group(3))
                snap["fps"] = float(m.group(4))
                snap["kbps"] = float(m.group(5))
                if m.group(6):
                    snap["eta"] = m.group(6)
        else:
            matches = list(X265_PROGRESS_RE.finditer(tail))
            if matches:
                m = matches[-1]
                snap["frames"] = int(m.group(1))
                snap["fps"] = float(m.group(2))
                snap["kbps"] = float(m.group(3))
    return snap


def handle_client(conn: socket.socket, addr, x265_bin: str, x264_bin: str, stage_root: Path, keep: bool) -> None:
    enable_keepalive(conn)
    header_raw = recv_line(conn)
    header = json.loads(header_raw.decode("utf-8"))
    if header.get("status"):
        try:
            snap = get_status_snapshot()
            conn.sendall((json.dumps(snap) + "\n").encode("utf-8"))
        finally:
            conn.close()
        return

    print(f"[encode_server] Connected from {addr[0]}:{addr[1]}", flush=True)
    ack_token = header.get("ack")
    if isinstance(ack_token, str) and ack_token:
        stop_caffeinate(ACK_CAFFEINATE.pop(ack_token, None))
        target = PENDING_ACKS.pop(ack_token, None)
        if target is not None and target.exists():
            shutil.rmtree(target, ignore_errors=True)
            print(f"[encode_server] ACK received; cleaned up {target}", flush=True)
            conn.sendall(b"OK\n")
        else:
            print(f"[encode_server] ACK token unknown/already cleaned: {ack_token}", flush=True)
            conn.sendall(b"MISS\n")
        conn.close()
        return

    job = str(header.get("job", "job"))
    codec = str(header.get("codec", "x265_mv")).strip().lower()
    flags_raw = header.get("flags", "")
    if isinstance(flags_raw, list):
        flags = [str(x) for x in flags_raw]
    else:
        flags = shlex.split(str(flags_raw))
    pools = header.get("pools")

    safe_job = "".join(c if c.isalnum() or c in " -_.()" else "_" for c in job).strip() or "job"
    stage_dir = Path(tempfile.mkdtemp(prefix=f"{safe_job}_", dir=str(stage_root)))
    log_file = stage_dir / "encode.log"

    if codec == "x264":
        out_video = stage_dir / "MKV3D_3D.264"
        out_csv = None
        qpfile_args = []
        qpfile_text = header.get("qpfile")
        if isinstance(qpfile_text, str) and qpfile_text.strip():
            qp_path = stage_dir / "chapters_3D.qpfile"
            qp_path.write_text(qpfile_text, encoding="utf-8")
            qpfile_args = ["--qpfile", str(qp_path)]
        cmd = [
            x264_bin,
            "--demuxer", "y4m",
            *flags,
            *qpfile_args,
            "--output", str(out_video),
            "-",
        ]
    elif codec in ("x265_mv", "x265", "mvhevc"):
        codec = "x265_mv"
        mv_cfg = stage_dir / "mv_config.cfg"
        mv_cfg.write_text("--num-views 2\n--format 2\n--input -\n", encoding="utf-8")
        out_video = stage_dir / "MKV3D_3D.265"
        out_csv = stage_dir / "x265_mv.csv"
        cmd = [
            x265_bin,
            "--y4m",
            "--multiview-config", str(mv_cfg),
            *flags,
            "--csv", str(out_csv),
            "--output", str(out_video),
        ]
        if pools:
            cmd += ["--pools", str(pools)]
    else:
        raise ValueError(f"Unsupported codec: {codec!r}")

    print(f"[encode_server] Job='{job}' codec={codec} stage={stage_dir}", flush=True)
    print(f"[encode_server] Cmd: {' '.join(cmd)}", flush=True)

    t0 = time.monotonic()
    total_in = 0
    buf = bytearray(CHUNK)
    view = memoryview(buf)
    rc = 1
    ack_token = ""
    caffeinate_proc = None
    with ENCODE_LOCK:
        with STATUS_LOCK:
            CURRENT_STATUS.clear()
            CURRENT_STATUS.update({
                "state": "encoding",
                "job": job,
                "codec": codec,
                "_log_file": log_file,
                "_out_video": out_video,
                "_t0": t0,
            })
        try:
            caffeinate_proc = start_caffeinate()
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
                    print(f"[encode_server] {codec} closed stdin early", flush=True)
                finally:
                    try:
                        proc.stdin.close()
                    except BrokenPipeError:
                        pass
                rc = proc.wait()

            dt = time.monotonic() - t0
            out_bytes = out_video.stat().st_size if out_video.exists() else 0
            csv_bytes = out_csv.stat().st_size if (out_csv is not None and out_csv.exists()) else 0
            encoded_frames = parse_x264_encoded_frames(log_file) if codec == "x264" else None
            print(
                f"[encode_server] Finished '{job}' ({codec}): exit={rc}, in={total_in/1e9:.2f}GB, "
                f"out={out_bytes/1e9:.2f}GB, csv={csv_bytes}B, frames={encoded_frames}, time={dt:.1f}s",
                flush=True,
            )

            ack_token = secrets.token_hex(16)
            resp_obj = {
                "codec": codec,
                "exit": rc,
                "output_bytes": out_bytes,
                "hevc_bytes": out_bytes if codec == "x265_mv" else 0,
                "csv_bytes": csv_bytes,
                "ack_token": ack_token,
            }
            if encoded_frames is not None:
                resp_obj["encoded_frames"] = encoded_frames
            resp = json.dumps(resp_obj) + "\n"

            with STATUS_LOCK:
                CURRENT_STATUS.clear()
                CURRENT_STATUS.update({"state": "sending", "job": job, "codec": codec, "output_bytes": out_bytes})

            try:
                conn.sendall(resp.encode("utf-8"))
                if out_bytes > 0:
                    send_file(conn, out_video)
                if out_csv is not None and csv_bytes > 0:
                    send_file(conn, out_csv)
                if not keep and rc == 0:
                    PENDING_ACKS[ack_token] = stage_dir
                    ACK_CAFFEINATE[ack_token] = start_caffeinate(ACK_CAFFEINATE_SECONDS)
                    print(f"[encode_server] Sent output; awaiting ACK token {ack_token[:8]}... before cleanup", flush=True)
            except (BrokenPipeError, ConnectionResetError, OSError) as exc:
                print(f"[encode_server] Client connection lost before transfer finished ({exc}); keeping {stage_dir}", flush=True)
        finally:
            with STATUS_LOCK:
                CURRENT_STATUS.clear()
                CURRENT_STATUS["state"] = "idle"
            stop_caffeinate(caffeinate_proc)
            conn.close()
            if not keep and rc == 0 and ack_token in PENDING_ACKS:
                pass
            else:
                print(f"[encode_server] KEEPING stage={stage_dir}", flush=True)


def main() -> int:
    ap = argparse.ArgumentParser(description="Persistent x265_mv / x264 TCP encoder server for UTM macOS host.")
    ap.add_argument("--bind", default="192.168.64.1")
    ap.add_argument("--port", type=int, default=5055)
    ap.add_argument("--x265", default=str(Path.home() / "bin" / "x265_mv"))
    ap.add_argument("--x264", default="/opt/homebrew/bin/x264")
    ap.add_argument("--stage-dir", default=str(Path.home() / "Movies" / "encode_stage"))
    ap.add_argument("--keep", action="store_true", help="Keep staged files after sending back")
    args = ap.parse_args()

    stage_root = Path(args.stage_dir).expanduser().resolve()
    stage_root.mkdir(parents=True, exist_ok=True)

    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind((args.bind, args.port))
    srv.listen(4)
    print(
        f"[encode_server] Listening on {args.bind}:{args.port} "
        f"(x265={args.x265}, x264={args.x264}, stage={stage_root})",
        flush=True,
    )

    def _serve(conn, addr):
        try:
            handle_client(conn, addr, args.x265, args.x264, stage_root, args.keep)
        except Exception as exc:
            print(f"[encode_server] ERROR: {exc}", flush=True)
            try:
                conn.close()
            except Exception:
                pass

    while True:
        conn, addr = srv.accept()
        threading.Thread(target=_serve, args=(conn, addr), daemon=True).start()


if __name__ == "__main__":
    sys.exit(main())
