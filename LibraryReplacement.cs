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
    // Two workers can finish episodes in the same folder at once. Serialize library mutations.
    private readonly SemaphoreSlim _gate = new(1, 1);

    private static bool Enabled => Plugin.Instance?.Configuration is { Enabled: true, ReplaceOriginals: true };

    public async Task Publish(long id, Source source, string fingerprint, string staged, long bytes, string outputHash,
        Verification verification, Func<bool> inDvrFolder, Func<CancellationToken, Task<bool>> busy, CancellationToken ct)
    {
        var path = source.Path;
        var final = Path.ChangeExtension(path, ".mkv");
        bool acquired = false, published = false, deleted = false;
        try
        {
            await _gate.WaitAsync(ct);
            acquired = true;
            jobs.Move(id, "replacing");
            var old = library.FindByPath(path, false) ?? throw new IOException("Original is not indexed by Jellyfin");
            if (old.Path != path || old.GetParent() is not Folder parent)
                throw new IOException("Cannot identify original library folder");
            var oldId = old.Id.ToString("N");
            var saved = users.Users.Select(user => (user, data: userData.GetUserData(user, old))).ToList();
            var stagedFile = Source.Inspect(staged);
            if (stagedFile == null || stagedFile.Size != bytes) throw new IOException("Staging file changed");
            var active = await busy(ct);
            var refusal = Replacement.PublishRefusal(Enabled, verification.Passed, active, inDvrFolder(),
                source, Source.Inspect(path), Path.Exists(final));
            if (refusal != null) throw new IOException(refusal);
            ct.ThrowIfCancellationRequested();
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
            foreach (var (user, data) in saved)
            {
                if (data == null) continue;
                // SaveUserData changes Key; don't mutate Jellyfin's cached old user data.
                var copy = new UserItemData
                {
                    Key = item.GetUserDataKeys().First(), Played = data.Played,
                    PlaybackPositionTicks = data.PlaybackPositionTicks, IsFavorite = data.IsFavorite,
                    PlayCount = data.PlayCount, LastPlayedDate = data.LastPlayedDate, Rating = data.Rating
                };
                userData.SaveUserData(user, item, copy, UserDataSaveReason.Import, ct);
            }
            jobs.Log(id, $"Imported user data for {saved.Count(x => x.data != null)} users: {oldId} → {newId}");

            // Re-read both files after indexing. Size and mtime alone cannot identify a
            // rewritten recording or prove that the visible MKV is still our verified file.
            var expected = stagedFile with { Path = final };
            if (!inDvrFolder() || Source.Inspect(final) != expected || Source.Inspect(path) != source)
                throw new IOException("File changed during library refresh");
            var finalHash = await Replacement.Fingerprint(final, ct);
            var currentHash = await Replacement.Fingerprint(path, ct);
            active = await busy(ct);
            if (library.FindByPath(final, false)?.Id != item.Id || library.FindByPath(path, false)?.Id != old.Id)
                throw new IOException("Library identity changed during replacement");
            refusal = Replacement.Refusal(Enabled, verification.Passed, active, inDvrFolder(), source,
                Source.Inspect(path), fingerprint, currentHash, Source.Inspect(final) != expected || outputHash != finalHash);
            if (refusal != null) throw new IOException(refusal);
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
        catch (Exception ex)
        {
            logger.LogError(ex, "Replacement error for {Source} ({Size} bytes) → {Output} ({Bytes} bytes); deleted={Deleted}",
                path, source.Size, final, bytes, deleted);
            if (!deleted) jobs.Move(id, "replace_failed", ex.Message, output: published ? final : staged);
        }
        finally
        {
            if (acquired) _gate.Release();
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
