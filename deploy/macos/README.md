# macOS Remote MV-HEVC Server (UTM Bridge)

Runs native Apple Silicon ARM64 `x265_mv` (`NEON`, `Neon_DotProd`, `Neon_I8MM`) on macOS for a Windows 11 ARM64 VM in UTM. The VM only runs `BD3D2MK3D` / `avs2yuv64.exe` and streams raw Y4M over UTM's `bridge100` network (`192.168.64.1:5055`). When encoding finishes, the server sends `MKV3D_3D.265` and `x265_mv.csv` back over the same TCP connection and cleans up its staging folder, so `__ENCODE_3D_LAUNCHER.cmd` muxes into `output\` unattended.

## Files in this folder
- `mvhevc_server.py` — persistent single-TCP server (auto-wraps each encode in `caffeinate -i`)
- `com.amir.mvhevc-server.plist` — `launchd` LaunchAgent (`RunAtLoad` + `KeepAlive`)

## 1. Build native ARM64 `x265_mv` (matching Windows fleet `v4.1` / `1d117be`)

```bash
brew install cmake ninja
mkdir -p ~/src ~/bin && cd ~/src
git clone https://bitbucket.org/multicoreware/x265_git.git
cd x265_git && git checkout 1d117be

# CMake 4.x compatibility + AppleClang detection
sed -i '' 's/CMP0025 OLD/CMP0025 NEW/g; s/CMP0054 OLD/CMP0054 NEW/g; s/STREQUAL "Clang"/MATCHES "Clang"/g' source/CMakeLists.txt

mkdir -p build-mv && cd build-mv
cmake -G Ninja ../source \
  -DCMAKE_BUILD_TYPE=Release \
  -DCMAKE_POLICY_VERSION_MINIMUM=3.5 \
  -DENABLE_MULTIVIEW=ON \
  -DENABLE_ALPHA=OFF \
  -DENABLE_SHARED=OFF \
  -DHIGH_BIT_DEPTH=OFF \
  -DENABLE_ASSEMBLY=ON
ninja -j$(sysctl -n hw.ncpu)
cp x265 ~/bin/x265_mv && chmod +x ~/bin/x265_mv
~/bin/x265_mv --version
```

## 2. Install `mvhevc_server.py` and the LaunchAgent

```bash
mkdir -p ~/bin ~/Library/LaunchAgents ~/Movies/mvhevc_stage
cp mvhevc_server.py ~/bin/mvhevc_server.py
chmod +x ~/bin/mvhevc_server.py

# Adjust /Users/amir if your macOS username differs
sed "s|/Users/amir|$HOME|g" com.amir.mvhevc-server.plist > ~/Library/LaunchAgents/com.amir.mvhevc-server.plist
launchctl bootout "gui/$(id -u)" ~/Library/LaunchAgents/com.amir.mvhevc-server.plist 2>/dev/null || true
launchctl bootstrap "gui/$(id -u)" ~/Library/LaunchAgents/com.amir.mvhevc-server.plist
```

Verify it is listening on UTM's `bridge100` interface (confirm IP with `ifconfig bridge100`):

```bash
lsof -nP -iTCP:5055 -sTCP:LISTEN
tail -n 20 ~/Movies/mvhevc_stage/server.log
```

## 3. Configure the UTM Windows ARM64 VM

- Recommended VM sizing (tested on 10-core / 16 GB M5 Air): **2 vCPUs**, **6 GB RAM** (limits Windows background tasks from starving `x265_mv`; Y4M decoding uses ~0.7–1.4 cores).
- Add to `%LOCALAPPDATA%\BD3DOrchestrator\appsettings.local.json`:
  ```json
  "RemoteEncoderHost": "192.168.64.1",
  "RemoteEncoderPort": 5055
  ```
- Launch via `Launch-BD3DOrchestrator.cmd`.

## Logs
- Server lifecycle log: `~/Movies/mvhevc_stage/server.log`
- Active encode progress: `~/Movies/mvhevc_stage/<job>_*/encode.log`
