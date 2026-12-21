# DVR Compression for Jellyfin

Version 0.2.0.0 targets Jellyfin Server 10.11.6 (.NET 9). **Milestone 2 is dry-run only.**
Enabling compression writes real HEVC staging copies and consumes extra disk space.
The plugin never replaces or deletes originals, even with **Replace originals** checked.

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
Jellyfin supplies SQLite and its configured FFmpeg/ffprobe; FFmpeg must support libx265.
The server needs write access to the recording directories and its data directory.

## Settings

| Setting | Default | Effect |
|---|---:|---|
| Enable compression | Off | Start discovery and dispatch one job per available worker. |
| Replace originals | Off | Reserved for milestone 3. Leave off for dry runs. |
| Delay | 24 h | Minimum age since the `.ts` file's last write. |
| Recording Health timeout | 72 h | Maximum age since last write to wait for a decode scan, even for damaged media. No wait if the reports database is absent. |
| Local fallback | 12 h | Continuous outage required before starting a local job. With no enabled workers, local-only mode starts immediately. |
| Local threads | 2 | FFmpeg decoder/filter threads and x265 pool size (1–256). |

Every five minutes while idle, the plugin checks completed built-in DVR timers in
`<DataPath>/livetv/timers.json`. Jellyfin 10.11.6 omits completed timers from the live API.
Only `.ts` files under current DVR roots with matching size and modification time across
two scans qualify. Existing completed timers can qualify on first enable. The live API
and session manager are checked every 15 seconds during work; playback, recording or
disabling compression interrupts active jobs and queues them for a fresh attempt.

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

## Staging

Four 60-second `idet` samples guide progressive passthrough, double-rate deinterlacing,
or inverse telecine. Mixed material uses double-rate deinterlacing. The profile uses
x265 medium CRF 21, copying audio, subtitle streams, metadata and chapters. Local FFmpeg runs at idle priority.
After a full video/audio decode check and duration, codec, track and frame checks,
`.Example.partial.mkv` becomes `.Example.compressed.mkv` beside `Example.ts`.
Interrupted local copies are retained as `.Example.interrupted-<id>.mkv`. A failed or abruptly
stopped job may leave a partial file. Existing staging files are never overwritten;
inspect and clean up unused copies manually. Failed jobs are not automatically retried.

The dashboard lists the latest 200 jobs, worker and progress (`GET /DvrCompression/Jobs`,
admin only). Encoding progress is live; 100% means verified and staged.
Details and cadence evidence are stored in `<DataPath>/dvr-compression/jobs.db`.
Replacement, user-data transfer, library refresh, embedded broadcast
caption extraction and Recording Health hand-off are future work. See [DESIGN.md](DESIGN.md).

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

License: [GPL-3.0](LICENSE).
