# DVR Compression for Jellyfin — design

Jellyfin 12.4 server plugin. 24 hours after a DVR recording completes, re-encode the broadcast
MPEG-TS to HEVC in Matroska at the same resolution, verify the result, swap it into the library and
delete the original.

## Encoding profile (approved in the NOVA S47E10 trial)

- `libx265 -preset medium -crf 21 -pix_fmt yuv420p`, audio and subtitle streams copied, metadata and
  chapters copied, all audio tracks kept (e.g. English 5.1 + Spanish/DVS mono).
- Result on the trial: 7.69 GiB → 2.82 GiB (63% smaller), decode check passed, quality approved.

### Per-file frame-rate treatment (cadence detection)

Probe the video stream, then run `idet` on several samples spread through the file (e.g. 4 × 60 s)
before choosing the filter. Re-check decisions against `fieldmatch` statistics where idet is
inconclusive.

| Source | Detection | Filter | Output |
|---|---|---|---|
| Progressive (720p ABC/FOX etc.) | field_order progressive, idet ≥ 95% progressive | none | 59.94p unchanged |
| Interlaced video (news, sports, SNL, game shows, most PBS) | TFF/BFF dominant, repeated fields low | `bwdif=mode=send_field:parity=auto:deint=all` | 59.94p |
| Telecined film (movies, most scripted shows) | consistent 3:2 cadence: repeated fields ≈ 40% across all samples | `fieldmatch,decimate` (+`bwdif` on combed frames via `fieldmatch` `combmatch`/postprocess) | 23.976p, ~60% fewer frames |
| Mixed / uncertain | cadence inconsistent between samples | bwdif (safe default) | 59.94p |

Never halve interlaced video to 29.97p. Record the decision and the evidence per job.

Measured x265 medium CRF 21 speed (5-minute samples):

| Host | 1080i (bwdif) | 720p | 480i (bwdif) |
|---|---:|---:|---:|
| z13 (Ryzen AI Max+ 395, 32 threads) | 1.9× real time | 2.2× | 3.6× |
| unas (A8-5600K, 4 cores; Jellyfin host) | 0.12× (NOVA trial) | — | — |

unas has no usable hardware HEVC encoder (Trinity HD 7560D), so it is a fallback only.

## Workers

- **Remote SSH workers** (configurable list): host, port, user, private key (stored in plugin
  config dir, 0600), pinned host-key fingerprint, remote ffmpeg path, max concurrent jobs, threads.
  Transport: stream the source over SSH stdin to remote `ffmpeg -i pipe:0`, output Matroska to
  stdout, written to a staging file next to the source; then a local `-c copy` remux to rebuild the
  index/duration. No shared filesystem needed. Use SSH.NET (the Jellyfin container has no ssh client).
- **Local fallback** on the Jellyfin host using Jellyfin's configured ffmpeg at lowest CPU priority
  and limited threads, used only when no worker has been reachable for a configurable time
  (default 12 h) and not while playback or recording is active.
- One job per worker by default. Cancel and requeue on worker loss; never resume partial output.
- Keep worker reachability separate from CPU and GPU utilization. Apply both limits before
  claiming queued work and recheck before SSH encoding. High load or missing telemetry
  defers dispatch without starting the outage timer or stopping sibling jobs. A worker
  explicitly marked CPU only skips GPU sampling; it still needs a valid CPU reading.

## Candidate selection

- New Jellyfin DVR recordings only (identified by DVR timers with status Completed and a recording
  path), `.ts`, at least 24 h after the recording ended, file size/mtime stable.
- Wait for Recording Health analysis when that plugin is installed (its report has a decode scan
  for the item); proceed anyway after a timeout (default 72 h) so compression never stalls.
  Damaged recordings are still compressed.
- Never touch a file that is open by an active recording, being played, or outside DVR recording
  folders.

## Verification and replacement

1. Output duration within 1 s of source (or 0.5% for long recordings), expected stream count and
   codecs, every audio track present, non-zero frames, full decode check of the output.
2. Write `<same basename>.mkv` next to the source via a `.partial` staging name and atomic rename.
3. Refresh the parent. Require two independent videos, rejecting ambiguous or merged versions.
   Copy user data and verify it against fresh catalog rows before removing anything.
4. Recheck identities, files, settings and activity. Delete only the original `.ts`, keeping
   shared `.nfo` and images. Notify Jellyfin and transfer the Recording Health evidence.
5. Log every action (source, output, sizes, hashes of decision inputs) to the plugin database.

Safety switch: replacement is enabled explicitly in settings. With it off, the plugin encodes and
verifies into staging and reports projected savings only (dry run).

## Open questions / risks

- **Closed captions**: ATSC A/53 captions live inside the MPEG-2 video and are lost on re-encode.
  Extract them to a subtitle track (e.g. `movie=…[out0+subcc]` → SRT/ASS) before encoding and mux
  them in; verify on real recordings.
- User data transfer when the item id changes; Jellyfin may treat the MKV as a new item.
- Interaction with Recording Health signal captures (keyed by path/item).

## Milestones

1. Scaffold, settings, SQLite job store, candidate selection, cadence probe, command builder,
   local ffmpeg runner, verification, dry-run staging. Unit tests for cadence decisions and
   command construction; integration test in a disposable Jellyfin container.
2. SSH workers (SSH.NET, pinned host keys), worker health, fallback policy, admin dashboard.
3. Replacement, user-data carry-over, closed captions, Recording Health hand-off.
