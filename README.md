# DVR Compression for Jellyfin

Version 0.1.0.0 targets Jellyfin Server 10.11.6 (.NET 9). **Milestone 1 is dry-run only.**
Enabling compression writes real HEVC staging copies and consumes extra disk space.
The plugin never replaces or deletes originals, even with **Replace originals** checked.

## Install

Download the `DvrCompression` CI artifact or build with Python 3 and the .NET 9 or 10 SDK:

```sh
python3 assemble.py
dotnet build -c Release
dotnet test tests/Unit
```

Copy `bin/Release/net9.0/Jellyfin.Plugin.DvrCompression.dll` into a new `DvrCompression`
folder under Jellyfin's plugins directory (`/config/plugins/DvrCompression/` in Docker).
Restart Jellyfin. Open **Dashboard → DVR Compression** as an administrator.
Jellyfin supplies SQLite and its configured FFmpeg/ffprobe; FFmpeg must support libx265.
The server needs write access to the recording directories and its data directory.

## Settings

| Setting | Default | Effect |
|---|---:|---|
| Enable compression | Off | Start discovery and one local job at a time. |
| Replace originals | Off | Reserved for milestone 3. Leave off for dry runs. |
| Delay | 24 h | Minimum age since the `.ts` file's last write. |
| Recording Health timeout | 72 h | Maximum age since last write to wait for a decode scan, even for damaged media. No wait if the reports database is absent. |
| Local fallback | 12 h | Reserved for milestone 2's SSH workers. Local encoding is immediate once eligible in this release. |
| Local threads | 2 | FFmpeg decoder/filter threads and x265 pool size (1–256). |

Every five minutes while idle, the plugin checks completed built-in DVR timers in
`<DataPath>/livetv/timers.json`. Jellyfin 10.11.6 omits completed timers from the live API.
Only `.ts` files under current DVR roots with matching size and modification time across
two scans qualify. Existing completed timers can qualify on first enable. The live API
and session manager are checked every 15 seconds during work; playback, recording or
disabling compression interrupts the local job and queues it for a fresh attempt.

Four 60-second `idet` samples guide progressive passthrough, double-rate deinterlacing,
or inverse telecine. Mixed material uses double-rate deinterlacing. FFmpeg runs at idle
priority with x265 medium CRF 21, copying audio, subtitle streams, metadata and chapters.
After a full video/audio decode check and duration, codec, track and frame checks,
`.Example.partial.mkv` becomes `.Example.compressed.mkv` beside `Example.ts`.
Interrupted copies are retained as `.Example.interrupted-<id>.mkv`. A failed or abruptly
stopped job may leave a partial file. Existing staging files are never overwritten;
inspect and clean up unused copies manually. Failed jobs are not automatically retried.

The dashboard lists the latest 200 jobs (`GET /DvrCompression/Jobs`, admin only).
Details and cadence evidence are stored in `<DataPath>/dvr-compression/jobs.db`.
SSH workers, replacement, user-data transfer, library refresh, embedded broadcast
caption extraction and Recording Health hand-off are future work. See [DESIGN.md](DESIGN.md).

## Integration test

With Docker and a release build, run
`python3 integration.py jellyfin/jellyfin:10.11.6 bin/Release/net9.0 --stage`.
This starts a disposable offline server, tests access control and configuration,
and stages synthetic video through the real stability delay (about six minutes).
Omit `--stage` for a short smoke test.

License: [GPL-3.0](LICENSE).
