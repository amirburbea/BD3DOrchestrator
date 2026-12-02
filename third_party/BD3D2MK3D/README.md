# Patched BD3D2MK3D v1.40

BD3DOrchestrator drives a patched build of BD3D2MK3D v1.40. This folder holds **only our changes**, as patches
against the original source. BD3D2MK3D's own source is not redistributed here: it ships with BD3D2MK3D as
`src.7z` next to `BD3D2MK3D.exe`.

| Patch | Applies to (path inside `src.7z`) |
| --- | --- |
| `BD3D2MK3D.tcl.patch` | `src/BD3D2MK3D.tcl` |
| `MPLSParser.tcl.patch` | `toolset/MPLSParser.tcl` |
| `SRTtoASS3D.tcl.patch` | `toolset/SRTtoASS3D.tcl` |

The sources use CRLF line endings, and so do the patches. `.gitattributes` marks `*.patch` as `-text` so Git
never converts them; if a patch stops applying, check its line endings first.

## What the patches change

### 1. Tcl 9 compatibility (all three files)

The patched exe is wrapped with **freewrap 7.01**, which runs on Tcl 9. The original v1.40 targets Tcl 8.

- `-encoding binary` no longer exists in Tcl 9. Where it was paired with `-translation binary`, it is dropped
  (`-translation binary` already means raw bytes). Where it was used alone (two places in `SRTtoASS3D.tcl`), it
  becomes `-encoding iso8859-1`, which reads bytes the same way but keeps normal line-ending handling.
- Globals read inside procs are written fully qualified (`$::argc`, `$::argv`,
  `$::tcl_platform(osVersion)`); freewrap 7.01 requires it.
- `::tcl_platform(osVersion)` gets a fallback of `10.0` if it isn't set, since the Windows version check reads it.
- The Tcl console is explicitly hidden unless the `showConsole` setting is on.

### 2. Sub3DConverter for 3D subtitles (`BD3D2MK3D.tcl`)

Converting 2D PGS subtitles to Half-SBS/Half-TAB 3D originally ran ImageMagick once per subtitle image,
thousands of times per movie (up to ~45 minutes). `ConvertXMLto3D_IM` now first looks for
`toolset\Sub3DConverter\Sub3DConverter.exe` and, if present, makes a single call:

```
Sub3DConverter.exe --inxml <in> --outxml <out> --sbs 0|1 --leftfirst <n> --adddepth <n> --filter <name>
                   --onlyforced 0|1 --verifysubs 0|1 --appname <name> --appversion <version>
```

It reads back from stdout:

- `RESULT|<converted>|<errors>|<warnings>|<message>`: the outcome, returned to BD3D2MK3D as its own routine would.
- `ELAPSED_MS=<ms>`: logged as the conversion time.
- Any other non-empty line: copied to BD3D2MK3D's log.

If there is no `RESULT` line (the exe crashed or isn't a working build), BD3D2MK3D logs the output and falls back
to the original ImageMagick path. A missing or broken converter makes the job slow, never wrong.

Sub3DConverter's source is in this repository: [`Sub3DConverter/`](../../Sub3DConverter) (SkiaSharp, `Parallel.ForEach`).
It typically finishes in 2-3 seconds.

## Rebuilding the patched exe

1. Install BD3D2MK3D v1.40 and extract its `src.7z` into an empty folder.
2. From that folder, apply the patches:
   ```powershell
   git apply (Get-ChildItem <repo>\third_party\BD3D2MK3D\*.patch)
   ```
3. Wrap `src\BD3D2MK3D.tcl` with freewrap 7.01, as BD3D2MK3D's own `src\wrap.cmd` does (it hardcodes the
   author's freewrap path and icon; adjust both). The comment at the top of `wrap.cmd` explains a path inside
   `BD3D2MK3D.tcl` that freewrap may need changed.
4. Replace `BD3D2MK3D.exe` in the install folder (keep the original as `BD3D2MK3D.exe.orig`), and copy the patched
   `toolset\MPLSParser.tcl` and `toolset\SRTtoASS3D.tcl` over the installed ones.
5. Publish Sub3DConverter into the toolset (framework-dependent, so the PC needs the matching .NET runtime):
   ```powershell
   dotnet publish <repo>\Sub3DConverter -c Release -o <install>\toolset\Sub3DConverter
   ```

## Also part of the install: the mkvinfo stub

[`tools/mkvinfo_stub.cs`](../../tools/mkvinfo_stub.cs) builds an `mkvinfo.exe` that exits immediately; it replaces
`toolset\mkvinfo.exe`. BD3D2MK3D runs mkvinfo only to read the writing application (used for MakeMKV-version
warnings) and each audio track's start delay, which it scans the whole MKV to find when a track is missing,
re-reading 30-40 GB files over the network. With the stub every delay is taken as 0. That is correct for our
sources: the EAC3 track is muxed from a raw stream, so it always starts at 0. The JobRunner watchdog that kills
mkvinfo after 5 seconds stays as a backup for any PC without the stub.
