using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DvrCompression;

internal sealed class LibraryReplacement(Jobs jobs, ILibraryManager library, ILibraryMonitor monitor,
    IUserManager users, IUserDataManager userData, IFileSystem fileSystem, IApplicationPaths paths,
    ILogger<LibraryReplacement> logger)
{
    private static bool Enabled => Plugin.Instance?.Configuration is { Enabled: true, ReplaceOriginals: true };

    public async Task Publish(Publication job, Func<bool> inDvrFolder,
        Func<CancellationToken, Task<bool>> busy, CancellationToken ct)
    {
        var (id, source, _, staged, bytes, _) = job;
        var path = source.Path;
        var final = job.Final;
        bool replacing = false, published = false, deleted = false;
        try
        {
            Source stagedFile;
            BaseItem old;
            Folder parent;
            do
            {
                stagedFile = await job.CheckWhenIdle(null, () => Enabled, inDvrFolder, busy, ct);
                old = library.FindByPath(path, false) ?? throw new IOException("Original is not indexed by Jellyfin");
                if (old.Path != path || old.GetParent() is not Folder folder)
                    throw new IOException("Cannot identify original library folder");
                parent = folder;
            } while (await busy(ct));
            var oldId = old.Id.ToString("N");
            ct.ThrowIfCancellationRequested();
            if (!Enabled) throw new IOException("Replacement disabled before publication");
            if (!inDvrFolder() || Source.Inspect(path) != source || Source.Inspect(staged) != stagedFile)
                throw new IOException("File changed before publication");
            jobs.Move(id, "replacing");
            replacing = true;
            // Same filesystem, no overwrite. The Health removal listener must see this path
            // before the original goes away. A failed import leaves both files for inspection.
            File.Move(staged, final);
            published = true;
            jobs.Log(id, $"Published {final}; indexing before deletion");
            logger.LogInformation("Published {Output} ({Bytes} bytes), retaining {Source} ({Size} bytes) during import",
                final, bytes, path, source.Size);

            var item = await Index(parent, final, ct);
            if (item.Id == old.Id) throw new IOException("Jellyfin did not create a distinct replacement item");
            var newId = item.Id.ToString("N");
            var expected = stagedFile with { Path = final };
            do
            {
                await job.CheckWhenIdle(expected, () => Enabled, inDvrFolder, busy, ct);
                if (library.FindByPath(final, false)?.Id != item.Id || library.FindByPath(path, false)?.Id != old.Id)
                    throw new IOException("Library identity changed during replacement");
                // Playback while waiting may have changed the old item's resume position.
                int imported = 0;
                foreach (var user in users.Users)
                {
                    var data = userData.GetUserData(user, old);
                    if (data == null) continue;
                    // SaveUserData changes Key; don't mutate Jellyfin's cached old user data.
                    var copy = new UserItemData
                    {
                        Key = item.GetUserDataKeys().First(), Played = data.Played,
                        PlaybackPositionTicks = data.PlaybackPositionTicks, IsFavorite = data.IsFavorite,
                        PlayCount = data.PlayCount, LastPlayedDate = data.LastPlayedDate, Rating = data.Rating
                    };
                    userData.SaveUserData(user, item, copy, UserDataSaveReason.Import, ct);
                    imported++;
                }
                jobs.Log(id, $"Imported user data for {imported} users: {oldId} → {newId}");
                if (library.FindByPath(final, false)?.Id != item.Id || library.FindByPath(path, false)?.Id != old.Id)
                    throw new IOException("Library identity changed during import");
            } while (await busy(ct));
            if (!inDvrFolder() || Source.Inspect(final) != expected || Source.Inspect(path) != source)
                throw new IOException("File changed before deletion");
            ct.ThrowIfCancellationRequested();
            if (!Enabled) throw new InvalidOperationException("Replacement disabled before deletion");
            // DeleteItem may remove shared sidecars. Remove exactly the TS and let the
            // library monitor reconcile the old item; never delete the parent directory.
            File.Delete(path);
            deleted = true;
            logger.LogInformation("Deleted {Source} ({Size} bytes); verified {Output} ({Bytes} bytes)",
                path, source.Size, final, bytes);
            jobs.Move(id, "replaced", output: final, newItemId: newId);
            try { monitor.ReportFileSystemChanged(path); }
            catch (Exception ex) { logger.LogWarning(ex, "Could not notify library about {Path}", path); }
            TransferHealth(id, oldId, path, newId, final, bytes);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !replacing)
        {
            // Still staged; the persistent intent survives shutdown.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Replacement error for {Source} ({Size} bytes) → {Output} ({Bytes} bytes); deleted={Deleted}",
                path, source.Size, final, bytes, deleted);
            if (!deleted) jobs.Move(id, "replace_failed", ex.Message, output: published ? final : staged);
        }
    }

    private async Task<BaseItem> Index(Folder parent, string path, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            var options = new MetadataRefreshOptions(new DirectoryService(fileSystem));
            await parent.ValidateChildren(new Progress<double>(), options, recursive: false,
                cancellationToken: timeout.Token).WaitAsync(timeout.Token);
            while (true)
            {
                if (library.FindByPath(path, false) is { } item && item.Path == path) return item;
                await Task.Delay(1000, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Jellyfin did not index the MKV within two minutes; original retained");
        }
    }

    private void TransferHealth(long id, string oldId, string path, string newId, string final, long bytes)
    {
        var file = Path.Combine(paths.DataPath, "recording-health", "reports.db");
        if (!File.Exists(file)) return;
        try
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = file, Mode = SqliteOpenMode.ReadWrite, ForeignKeys = true,
                Pooling = false, DefaultTimeout = 1
            }.ToString());
            db.Open();
            HealthHandoff.Transfer(db, oldId, path, newId, final, bytes);
            jobs.Log(id, "Recording Health hand-off complete");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Skipped Recording Health hand-off for {Path}", path);
            jobs.Log(id, "Skipped Recording Health hand-off: " + ex.Message);
        }
    }
}
