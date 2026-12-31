# DVR Compression for Jellyfin

Version 0.8.0.0 targets Jellyfin Server 12.4 (.NET 10). **Dry run is the default.**
Enabling compression writes real HEVC copies and consumes extra disk space.
**Replace originals now deletes the TS** after verification and successful library import.
If upgrading from a staging-only version, check that setting before starting the server.

## Install

Download the `DvrCompression` CI artifact or build with Python 3 and the .NET 10 SDK:

```sh
python3 assemble.py
dotnet build -c Release
dotnet test tests/Unit
```

Copy **all** `bin/Release/net10.0/*.dll` from a clean build or the artifact into the
`DvrCompression` folder under Jellyfin's plugins directory (`/config/plugins/DvrCompression/`
in Docker). This includes `Jellyfin.Plugin.DvrCompression.dll`, `Renci.SshNet.dll` and
`BouncyCastle.Cryptography.dll`. The project filters out Jellyfin-provided dependencies.
Restart Jellyfin. Open **Dashboard → DVR Compression** as an administrator.
The Modern and Legacy dashboards use the same configuration XML and schema v3 `jobs.db`.
Keep a separate pre-upgrade Jellyfin backup for server rollback. The plugin files alone
cannot roll back Jellyfin's catalog or restore deleted recordings.
Jellyfin supplies SQLite and FFmpeg/ffprobe 8.1. Use an FFmpeg build with
`lavfi`, `movie`, EIA-608 decoding and SubRip encoding, and libx265 with `-a53cc` on each encoder.
The server needs write access to the recording directories and its data directory.

## Settings

| Setting | Default | Effect |
|---|---:|---|
| Enable compression | Off | Start discovery and dispatch one job per available slot. |
| Replace originals | Off | Publish verified MKVs and remove the original TS. Leave off for dry runs. |
| Compress recordings that finished after | First launch | Inclusive cutoff, shown in your local time and stored in UTC. Move it earlier to backfill. |
| Delay | 24 h | Minimum age since the `.ts` file's last write. |
| Recording Health timeout | 72 h | Maximum age since last write to wait for a decode scan, even for damaged media. No wait if the reports database is absent. |
| Local fallback | 12 h | Continuous outage required before starting a local job. With no enabled workers, local-only mode starts immediately. |
| Local threads | 2 | FFmpeg decoder/filter threads and x265 pool size (1–256). Also sets the size of the shared CPU set on Linux with taskset. |
| Worker busy threshold | High | SSH workers only. High requires CPU and GPU ≤10%, Medium ≤50%, Low ≤75%. Off skips both load checks. |

On Linux the plugin starts its local FFmpeg and FFprobe commands with `/usr/bin/nice -n 19`
before they create threads. This requires GNU `nice` (included in Jellyfin's Docker
image). When `/usr/bin/taskset` is available, all these commands share the last
`Local threads` logical CPUs allowed to Jellyfin, including local probes and
verification for SSH jobs. For example, two threads on CPUs 0–3 selects CPUs 2–3.
Niceness controls priority under contention; the selected CPUs can still reach
100% utilization. These settings leave Jellyfin playback and SSH processes alone.

Every five minutes while idle, the plugin checks completed built-in DVR timers in
`<DataPath>/livetv/timers.json`. Jellyfin 12.4 omits completed timers from the live API.
Only `.ts` files under current DVR roots with matching size and modification time across
two scans qualify. The cutoff also applies to previously queued jobs. It uses the timer's
`EndDate`, falling back to file modification time, and initializes on the first startup
after install or upgrade from a version without a cutoff. Eligible jobs run newest first.
Playback and active recordings block new jobs. The scheduler checks every 15 seconds
during work and requeues jobs still probing (including cadence and captions) and all
local encodes, including local fallback. Once an SSH job reaches `encoding`, it continues
through download, remux and verification to `staged`. If remote verification needs a
local video decode, it waits for idle and restarts only that decode if activity resumes.
Worker health checks, shutdown and disable still apply during playback.

## SSH workers

1. Use a dedicated account on a worker with a POSIX shell and FFmpeg including `libx265`,
   `idet`, `fieldmatch`, `decimate` and `bwdif`. Authorize a dedicated SSH public key there.
2. Put the matching unencrypted private key directly in `<DataPath>/dvr-compression/`
   (`/config/data/dvr-compression/` in Docker). Set the owner to the Jellyfin service user
   and mode to exactly `0600`. Use a regular file on a Unix filesystem, not a symlink.
   Only the filename goes in plugin configuration.
3. Choose **Add worker**, enter a unique name other than `local`, host, port (22), username,
   key filename, executable (`ffmpeg` or an absolute path), threads **per job** and maximum
   concurrent jobs (`MaxJobs`, 1–8, default 1). Two slots named `z13#1` and `z13#2` each
   get the full thread setting. Local fallback always runs at most one job.
4. **Test** shows the presented `SHA256:…` host key. Missing or mismatched pins stop the
   handshake before authentication. Compare with the host fingerprint from a trusted
   source, then choose **Pin this fingerprint**. Test again to confirm the FFmpeg version,
   enable the worker and save. The admin-only `POST /DvrCompression/Workers/Test` accepts
   one worker object and does not save settings.

Use the **Worker busy threshold** slider or click a label. A higher setting waits
for a quieter worker. Existing custom limits appear as **Custom** until replaced.
**Off** skips load sampling during dispatch, before encoding, on retry and in **Test**.
Connection and FFmpeg health checks, playback and recording safeguards still apply.

With load checks enabled, use **Test** to confirm
both readings. The worker needs Linux `/proc/stat`, a POSIX shell with `head`, `cat`
and `sleep`, and GPU telemetry from `gpu_busy_percent` in DRM sysfs (AMD) or
`nvidia-smi` in the SSH account's PATH (NVIDIA). NVIDIA readings include GPU,
encoder and decoder utilization. Unsupported video counters marked `N/A` are ignored;
the GPU counter is required. A driver that rejects the combined query needs an update.

When checks are enabled, missing or invalid readings keep jobs queued indefinitely without triggering local
fallback. For a worker with no GPU or no supported GPU monitoring, select **CPU only
(ignore GPU activity)** on that worker, test again and save. This option allows work
even while a GPU is busy. CPU readings are still required in this mode. Leave the option off
to enforce both limits.

With jobs waiting and slots available, each scheduler tick (15 seconds) checks
each available worker once. CPU usage is the aggregate over two seconds, counting
I/O wait as idle. GPU usage is the highest reading across cards at either end of
the interval. A worker qualifies when both values are at or below their respective
limits. Other idle workers can still take jobs. A second check immediately before
each SSH encode, including a caption retry, catches load changes during local probing.
If that check fails the job returns to the queue with its attempt refunded and is
eligible at the next five-minute discovery scan. Changes in load leave running
encodes and verification alone. Local encoding has no worker load check.

Slots fill in worker list order. A pinned connection and `ffmpeg -version` are checked
every five minutes while enabled. Busy workers still count as online. The outage timer
starts at the first failed health cycle and resets on recovery or server restart.
An interrupted SSH encode triggers a fresh pinned connection and `ffmpeg -version`
check before the plugin declares a worker outage. Only a failed check cancels sibling
slots. Playback, recording, shutdown and worker-loss interruptions refund the current
attempt. A job's own transfer failures on a reachable worker count toward three tries,
with requeue on the next discovery scan. Existing failed rows need **Retry**.

If remote FFmpeg dies by signal or closes without an exit status on a healthy worker,
the plugin retries just that recording once with `-a53cc 0`, within the attempt budget.
It records `captions not embedded: damaged caption data` in the captions column and
`decision_json.captionWarning`. Extracted SRT is still muxed and verified. A second
crash or a nonzero exit (including filter reinitialization errors) fails the job and
keeps the TS. The retry mode survives interruption in the existing v3 database.

Probing and `idet` stay local so seeking needs no extra network transfers. SSH.NET streams
the read-only source into FFmpeg stdin and receives Matroska on stdout, with progress on
stderr. No shared filesystem or SSH executable in the Jellyfin container is required.
The worker shell uses `exec` so FFmpeg is the session process. Cancellation requests
`KILL` over SSH and disconnects the channel, closing the pipes even when the server
ignores signals. Ten minutes without advancing frames also aborts the transfer.
The server remuxes the partial into a seekable temporary MKV with `-c copy`, verifies
it and renames it atomically. Allow space for two compressed copies during remux.

SSH.NET 2026.0.1 advertises a 64 KiB receive packet and a 2,147,483,647-byte receive
window. The peer controls upload packet/window limits; SSH.NET splits writes as needed.
Three dedicated pumps keep the blocking channel writer, output reader and diagnostic
reader independent. File transfers use pooled 512 KiB buffers with no per-block flush.
AES-128-GCM and ChaCha20-Poly1305 are preferred over the default AES-CTR ordering.
**Test** shows the negotiated upload cipher; encode logs record both directions.
Each transfer logs byte counts, wall time, source read time, SSH write time and destination
write time. The pumps overlap, so these durations are not additive. SSH writes include
time waiting for the remote consumer (such as x265) to accept more input.

## Staging and captions

Four 60-second `idet` samples guide progressive passthrough, double-rate deinterlacing,
or inverse telecine. Mixed material uses double-rate deinterlacing. The profile uses
x265 medium CRF 21, copying audio, subtitle streams, metadata and chapters. Local FFmpeg runs at idle priority.
After a strict video decode and duration, codec, track and frame checks,
`.Example.partial.mkv` becomes `.Example.compressed.mkv` beside `Example.ts`.
Video packet duration is checked separately so full-length audio cannot mask a short
picture. The decoded count must reach 90% of source duration × source frame rate,
adjusted for progressive (1×), inverse telecine (0.8×) or field-rate deinterlacing
(2×). Missing rate or video timing fails verification. The 10% allowance accommodates
moderate broadcast damage; matching end timestamps alone cannot pass the check.
For SSH jobs, the server streams the indexed MKV back to the encoding worker for this
decode. After a transport failure it rechecks worker health and retries once on a fresh
connection before falling back locally. An abnormal close without a numeric exit status
is never success; its retry uses one decoder thread. A nonzero FFmpeg exit rejects the
job without retry. Copied audio and subtitles are checked by codec, stream count,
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

FFprobe 8.1 requires frame analysis for `closed_captions`. The probe samples the first
128 packets, including on remote jobs. The full packet-span scan does not decode video.
FFmpeg's `ccaption` decoder skips native 708 packets. `-a53cc 1` additionally asks
libx265 to carry the A/53 data inside HEVC SEI. Native 708-only services do not become
SRT; playback depends on client support. The probe checks for A/53 when the input
reports captions but no text was extracted. It cannot verify every service or cue.

## Replacement

Replacement must be enabled at job start, staging and publication. A verified job records
its publish intent in the same database update that marks it `staged`, freeing its encoder
slot. A single publisher waits for idle and rechecks both SHA-256 hashes, file metadata,
DVR location, library entry, current settings and destination. It then atomically moves
the verified hidden file to `Example.mkv` without overwriting any existing destination.
The original must be indexed. The publisher snapshots user data before the move.
It validates the original parent and, when Jellyfin expands a single Movie into a
Folder, that folder's direct children. Each reconciliation has a two-minute limit;
none requests a recursive scan. Both paths must resolve to unique, independent videos
in the same physical directory. The TS may change parent but not ID, type or path.
An owned, merged or alternate version can be pruned with its primary, so the plugin
retains the TS even if the MKV has a different ID in that case. It copies and reads
back each user's played state, play count, resume position, favorite, rating, stream
indices and last-played date **before** removing the original. It checks both
files' SHA-256 fingerprints, size and modification time, library identities, DVR root,
activity and the live setting again before deleting only `Example.ts`. It notifies
Jellyfin's library monitor rather than using an item deletion that can remove shared
NFO files or artwork. If playback or recording starts during import, both files stay in
place until idle, then the publisher repeats the checks before deleting the TS.

On refusal before deletion the publisher tries to move the verified MKV back to
hidden staging, reindex the TS and restore its user data. If unsafe, it leaves both
files in place. `replace_failed` records the outcome, including any failure after
deletion. On restart, `staged` jobs with explicit intent resume
waiting for publication. Jobs already in `replacing` become `replace_failed` for manual
inspection: the move or deletion may have happened before the interruption. Schema v3
preserves old jobs and events and defaults all migrated rows to no intent. Enabling
replacement does not retroactively publish earlier dry runs.

Recording Health sees the new MKV before the TS disappears. After deletion the
publisher reconciles any folder collapse and confirms the sole MKV and its user
data again. Using that final ID for `new_item_id` and Recording Health, the plugin
transfers the report, scans, damage, analysis job and capture references in one
transaction on schema v4 or newer after checking the required columns.
A busy, conflicting or incompatible database results in a warning and
does not undo a successful replacement.

The admin dashboard shows the latest 200 jobs, worker, progress, captions and savings
(`GET /DvrCompression/Jobs`). Total savings (`GET /DvrCompression/SavedBytes`) are net
bytes across all replaced jobs, excluding staged copies. The jobs, event log, fingerprints
and cadence evidence are in `<DataPath>/dvr-compression/jobs.db`.

## Integration test

With Docker and a release build, run
`python3 integration.py jellyfin/jellyfin:12.4 bin/Release/net10.0 --stage`.
This starts a disposable offline server, tests access control and configuration,
and stages synthetic video through the real stability delay (about six minutes).
Omit `--stage` for a short smoke test. Run again with `--worker` instead of `--stage`
to build a temporary Debian OpenSSH/FFmpeg image and run both containers on an internal
Docker network. This checks fingerprint discovery, wrong-pin rejection, authenticated
version reporting, remote staging and the original checksum. Building the image requires
access to Debian packages; no SSH ports are published.

`--replace` builds a real Jellyfin library, injects a synthetic CC1 pop-on caption into
MPEG-2 picture user data and marks the recording played. It checks that the new MKV
contains the caption text, the original is gone, the new item is played, and reported
savings match the sizes. `--stage` damages one AC-3 frame and checks that the warning
is recorded without rejecting the copy. `--worker` injects SIGABRT during a sibling
encode, checks that the sibling stages on its first run, verifies SRT on the recovered
job, and checks a persistent crash and a filter error both leave originals intact.
It also simulates a busy NVIDIA encoder before dispatch and during an active encode,
missing telemetry, a CPU-only worker and an AMD card with an unusable NVIDIA utility.
`--worker-case defer` checks attempt refunds when load rises after probing and before
a caption retry. `--worker-case outage` stops a two-slot SSH worker during encoding
and checks that interrupted jobs requeue and a third job falls back locally.
Combine `--worker --replace` to report playback of another library item during a slowed
remote encode. The test checks that the TS remains intact through staging and that
replacement finishes on the first attempt after playback stops.
Replacement tests force a library rescan and verify user data and Recording Health
evidence. `--layouts` checks a mixed Recordings library before and after a full
refresh: a collapsed single Movie, two recordings together, a season and a loose
episode in a Series. `--versions` tests refusal for a linked group. With the Playwright dependencies
installed, `python3 tests/jellyfin_web.py jellyfin/jellyfin:12.4 bin/Release/net10.0`
exercises worker editing and persistence in Modern and Legacy.

### SSH upload benchmark

```sh
python3 integration.py jellyfin/jellyfin:12.4 bin/Release/net10.0 --throughput
```

Run alone to bypass the discovery delay, or combine with `--worker`. The test container
sets `DVR_COMPRESSION_BENCHMARK=1` to enable the admin-only `POST /DvrCompression/Workers/Throughput`.
It streams a sparse 1 GiB file through the same SSH upload pump to `wc -c`, validates the
received count, and reports MB/s, MiB/s and negotiated ciphers. Timing excludes SSH login.
The private Docker network measures transport capacity on the Docker host, not the actual
NAS-to-worker LAN, recording disk, FFmpeg backpressure or simultaneous MKV download.

License: [GPL-3.0](LICENSE).
