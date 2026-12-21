# DVR Compression for Jellyfin

Version 0.3.3.0 targets Jellyfin Server 10.11.6 (.NET 9). **Dry run is the default.**
Enabling compression writes real HEVC copies and consumes extra disk space.
**Replace originals now deletes the TS** after verification and successful library import.
If upgrading from a staging-only version, check that setting before starting the server.

## Install

Download the `DvrCompression` CI artifact or build with Python 3 and the .NET 9 or 10 SDK:

```sh
python3 assemble.py
dotnet build -c Release
dotnet test tests/Unit
```

Copy **all** `bin/Release/net9.0/*.dll` from a clean build or the artifact into the
`DvrCompression` folder under Jellyfin's plugins directory (`/config/plugins/DvrCompression/`
in Docker). This includes `Jellyfin.Plugin.DvrCompression.dll`, `Renci.SshNet.dll` and
`BouncyCastle.Cryptography.dll`. The project filters out Jellyfin-provided dependencies.
Restart Jellyfin. Open **Dashboard → DVR Compression** as an administrator.
Jellyfin supplies SQLite and its configured FFmpeg/ffprobe. Use FFmpeg 7.1 with
`lavfi`, `movie`, EIA-608 decoding and SubRip encoding, and libx265 with `-a53cc` on each encoder.
The server needs write access to the recording directories and its data directory.

## Settings

| Setting | Default | Effect |
|---|---:|---|
| Enable compression | Off | Start discovery and dispatch one job per available worker. |
| Replace originals | Off | Publish verified MKVs and remove the original TS. Leave off for dry runs. |
| Compress recordings that finished after | First launch | Inclusive cutoff, shown in your local time and stored in UTC. Move it earlier to backfill. |
| Delay | 24 h | Minimum age since the `.ts` file's last write. |
| Recording Health timeout | 72 h | Maximum age since last write to wait for a decode scan, even for damaged media. No wait if the reports database is absent. |
| Local fallback | 12 h | Continuous outage required before starting a local job. With no enabled workers, local-only mode starts immediately. |
| Local threads | 2 | FFmpeg decoder/filter threads and x265 pool size (1–256). |

Every five minutes while idle, the plugin checks completed built-in DVR timers in
`<DataPath>/livetv/timers.json`. Jellyfin 10.11.6 omits completed timers from the live API.
Only `.ts` files under current DVR roots with matching size and modification time across
two scans qualify. The cutoff also applies to previously queued jobs. It uses the timer's
`EndDate`, falling back to file modification time, and initializes on the first startup
after install or upgrade from a version without a cutoff. Eligible jobs run newest first.
The live API
and session manager are checked every 15 seconds during work; playback, recording or
disabling compression interrupts encoding and queues it for a fresh attempt. If publication
has begun, interruption leaves the original in place and records a replacement failure.

## SSH workers

1. Use a dedicated account on a worker with a POSIX shell and FFmpeg including `libx265`,
   `idet`, `fieldmatch`, `decimate` and `bwdif`. Authorize a dedicated SSH public key there.
2. Put the matching unencrypted private key directly in `<DataPath>/dvr-compression/`
   (`/config/data/dvr-compression/` in Docker). Set the owner to the Jellyfin service user
   and mode to exactly `0600`. Use a regular file on a Unix filesystem, not a symlink.
   Only the filename goes in plugin configuration.
3. Choose **Add worker**, enter a unique name other than `local`, host, port (22), username,
   key filename, executable (`ffmpeg` or an absolute path) and thread count.
4. **Test** shows the presented `SHA256:…` host key. Missing or mismatched pins stop the
   handshake before authentication. Compare with the host fingerprint from a trusted
   source, then choose **Pin this fingerprint**. Test again to confirm the FFmpeg version,
   enable the worker and save. The admin-only `POST /DvrCompression/Workers/Test` accepts
   one worker object and does not save settings.

Workers are preferred in list order. A pinned connection and `ffmpeg -version` are checked
every five minutes while enabled. Busy workers still count as online. The outage timer
starts at the first failed health cycle and resets on recovery or server restart.
Worker loss deletes the transfer partial, invalidates cached health and queues a new
attempt for the next scan. A loss on the third attempt marks the job failed.

Probing and `idet` stay local so seeking needs no extra network transfers. SSH.NET streams
the read-only source into FFmpeg stdin and receives Matroska on stdout, with progress on
stderr. No shared filesystem or SSH executable in the Jellyfin container is required.
The worker shell uses `exec` so FFmpeg is the session process. Cancellation requests
`KILL` over SSH and disconnects the channel, closing the pipes even when the server
ignores signals. Ten minutes without advancing frames also aborts the transfer.
The server remuxes the partial into a seekable temporary MKV with `-c copy`, verifies
it and renames it atomically. Allow space for two compressed copies during remux.

## Staging and captions

Four 60-second `idet` samples guide progressive passthrough, double-rate deinterlacing,
or inverse telecine. Mixed material uses double-rate deinterlacing. The profile uses
x265 medium CRF 21, copying audio, subtitle streams, metadata and chapters. Local FFmpeg runs at idle priority.
After a strict video decode and duration, codec, track and frame checks,
`.Example.partial.mkv` becomes `.Example.compressed.mkv` beside `Example.ts`.
For SSH jobs, the server streams the indexed MKV back to the encoding worker for this
decode, falling back to local verification if the worker is unavailable. A video decode
failure rejects the job. Copied audio and subtitles are checked by codec, stream count,
packet presence and packet time span. The separate audio-only decode is diagnostic:
`decision_json.audioDecodeWarnings` counts warning/error log lines, not damaged frames.
Pre-existing broadcast audio damage alone does not prevent staging or replacement.
Interrupted local copies are retained as `.Example.interrupted-<id>.mkv`. A failed or abruptly
stopped job may leave a partial file. Existing staging files are never overwritten;
inspect and clean up unused copies manually. **Skip** excludes a queued job. **Retry**
resets attempts on failed or skipped jobs; normal eligibility checks still apply.

FFmpeg's local `movie` source exposes MPEG-2 A/53 side data via `[out0+subcc]`. A full
pass catches captions that begin after the initial probe. The plugin normalizes video
timestamps, extracts the 608 compatibility text to a temporary SRT and muxes it during
the local stream-copy remux. An empty extraction adds no track. Verification requires
an additional SubRip track whenever extraction succeeded. This pass also runs for SSH jobs.

FFmpeg 7.1's `ccaption` decoder skips native 708 packets. `-a53cc 1` additionally asks
libx265 to carry the A/53 data inside HEVC SEI. Native 708-only services do not become
SRT; playback depends on client support. The probe checks for A/53 when the input
reports captions but no text was extracted. It cannot verify every service or cue.

## Replacement

When enabled at job start and still enabled at publication, the plugin atomically moves
the verified hidden file to `Example.mkv` without overwriting any existing destination.
The original must be indexed. Jellyfin refreshes its parent and has two minutes to find
the new item. The plugin copies each user's played state, play count, resume position,
favorite, rating and last-played date **before** removing the original. It checks both
files' SHA-256 fingerprints, size and modification time, library identities, DVR root,
activity and the live setting again before deleting only `Example.ts`. It notifies
Jellyfin's library monitor rather than using an item deletion that can remove shared
NFO files or artwork.

If those checks or the import fail, `replace_failed` records the reason. Both files
may be present for inspection. Interrupted replacements are not retried automatically.
Enabling replacement does not retroactively publish earlier dry runs.

Recording Health sees the new MKV before the TS disappears. After deletion, the plugin
transfers the v4 report, scans, damage, analysis job and capture references in one
transaction. A busy, conflicting or unsupported database results in a warning and
does not undo a successful replacement.

The admin dashboard shows the latest 200 jobs, worker, progress, captions and savings
(`GET /DvrCompression/Jobs`). Total savings (`GET /DvrCompression/SavedBytes`) are net
bytes across all replaced jobs, excluding staged copies. The jobs, event log, fingerprints
and cadence evidence are in `<DataPath>/dvr-compression/jobs.db`.

## Integration test

With Docker and a release build, run
`python3 integration.py jellyfin/jellyfin:10.11.6 bin/Release/net9.0 --stage`.
This starts a disposable offline server, tests access control and configuration,
and stages synthetic video through the real stability delay (about six minutes).
Omit `--stage` for a short smoke test. Run again with `--worker` instead of `--stage`
to build a temporary Alpine OpenSSH/FFmpeg image and run both containers on an internal
Docker network. This checks fingerprint discovery, wrong-pin rejection, authenticated
version reporting, remote staging and the original checksum. Building the image requires
access to Alpine packages; no SSH ports are published.

`--replace` builds a real Jellyfin library, injects a synthetic CC1 pop-on caption into
MPEG-2 picture user data and marks the recording played. It checks that the new MKV
contains the caption text, the original is gone, the new item is played, and reported
savings match the sizes. `--stage` damages one AC-3 frame and checks that the warning
is recorded without rejecting the copy. `--worker` checks that video verification runs remotely.

License: [GPL-3.0](LICENSE).
