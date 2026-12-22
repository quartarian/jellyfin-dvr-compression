using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Dto;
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
        var (id, source, _, staged, bytes, _, originalItemId) = job;
        var path = source.Path;
        var final = job.Final;
        bool replacing = false, published = false, deleted = false;
        try
        {
            Source stagedFile;
            Video old;
            Folder parent;
            do
            {
                stagedFile = await job.CheckWhenIdle(null, () => Enabled, inDvrFolder, busy, ct);
                old = IndependentVideo(path) ?? throw new IOException("Original is not indexed by Jellyfin");
                if (originalItemId != null && old.Id.ToString("N") != originalItemId)
                    throw new IOException("Original library identity changed since discovery");
                if (old.GetParent() is not Folder folder)
                    throw new IOException("Cannot identify original library folder");
                if (IndependentVideo(final) != null) throw new IOException("Destination is already indexed");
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
            var imported = new Dictionary<Guid, UserItemData>();
            while (true)
            {
                await job.CheckWhenIdle(expected, () => Enabled, inDvrFolder, busy, ct);
                // v12 GetUserData reads the supplied item's hydrated rows. Reload after every wait.
                old = RequireVideo(path, old.Id, parent.Id);
                item = RequireVideo(final, item.Id, parent.Id);
                var accounts = users.GetUsers().ToArray();
                var accountIds = accounts.Select(u => u.Id).ToHashSet();
                if (accounts.Length == 0 || old.UserData.Any(row => !accountIds.Contains(row.UserId)))
                    throw new IOException("Cannot account for all recording users");
                foreach (var user in accounts)
                {
                    var data = userData.GetUserData(user, old) ?? throw new IOException("Missing source user data");
                    // A rescan can reattach old keys, and a user may have played the
                    // MKV while publication waited. Don't overwrite conflicting history.
                    if (item.UserData.Any(row => row.UserId == user.Id))
                    {
                        var destination = userData.GetUserData(user, item);
                        if (!SameData(destination, data) && !SameData(destination, imported.GetValueOrDefault(user.Id)))
                            throw new IOException("Replacement already has conflicting user data");
                    }
                    // SaveUserData changes Key; don't mutate Jellyfin's cached old user data.
                    var copy = new UserItemData
                    {
                        Key = item.GetUserDataKeys().First(), Played = data.Played,
                        PlaybackPositionTicks = data.PlaybackPositionTicks, IsFavorite = data.IsFavorite,
                        PlayCount = data.PlayCount, LastPlayedDate = data.LastPlayedDate, Rating = data.Rating,
                        AudioStreamIndex = data.AudioStreamIndex, SubtitleStreamIndex = data.SubtitleStreamIndex
                    };
                    userData.SaveUserData(user, item, copy, UserDataSaveReason.Import, ct);
                    imported[user.Id] = copy;
                }
                if (await busy(ct)) continue;
                old = RequireVideo(path, old.Id, parent.Id);
                item = RequireVideo(final, item.Id, parent.Id);
                if (old.UserData.Any(row => !accountIds.Contains(row.UserId))) continue;
                foreach (var user in accounts)
                {
                    if (!item.UserData.Any(row => row.UserId == user.Id) ||
                        !SameData(userData.GetUserData(user, old), userData.GetUserData(user, item)))
                        throw new IOException("Could not confirm imported user data");
                }
                if (await busy(ct)) continue;
                jobs.Log(id, $"Verified user data for {accounts.Length} users: {oldId} → {newId}");
                break;
            }
            RequireVideo(path, old.Id, parent.Id);
            RequireVideo(final, item.Id, parent.Id);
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

    private static bool SameData(UserItemData? a, UserItemData? b) =>
        a != null && b != null && a.Played == b.Played && a.PlayCount == b.PlayCount &&
        a.PlaybackPositionTicks == b.PlaybackPositionTicks && a.LastPlayedDate == b.LastPlayedDate &&
        a.IsFavorite == b.IsFavorite && a.Rating == b.Rating && a.AudioStreamIndex == b.AudioStreamIndex &&
        a.SubtitleStreamIndex == b.SubtitleStreamIndex;

    // FindByPath hides owned/alternate rows and takes the newest match. A hidden
    // MKV may be pruned with the TS, even when the two rows have distinct IDs.
    private Video? IndependentVideo(string path)
    {
        var matches = library.GetItemList(new InternalItemsQuery
        {
            Path = path, IsFolder = false, Limit = 2, GroupByPresentationUniqueKey = false,
            IncludeAlternateVersions = true, IncludeOwnedItems = true, DtoOptions = new DtoOptions(true)
        });
        if (matches.Count == 0) return null;
        if (matches.Count != 1 || matches[0] is not Video video || video.Path != path ||
            video.Id == Guid.Empty || !video.IsFileProtocol || video.IsVirtualItem || video.IsShortcut ||
            video.IsPlaceHolder || video.OwnerId != Guid.Empty || video.PrimaryVersionId.HasValue ||
            video.LocalAlternateVersions.Length != 0 || video.LinkedAlternateVersions.Length != 0 ||
            video.GetAllVersions().Count != 1 || library.FindByPath(path, false)?.Id != video.Id)
            throw new IOException($"Ambiguous, owned or alternate library version: {path}; original retained");
        return video;
    }

    private Video RequireVideo(string path, Guid id, Guid parentId)
    {
        var video = IndependentVideo(path);
        if (video == null || video.Id != id || video.ParentId != parentId)
            throw new IOException($"Library identity or folder changed: {path}");
        return video;
    }

    private async Task<Video> Index(Folder parent, string path, CancellationToken ct)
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
                if (IndependentVideo(path) is { } item) return item;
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
