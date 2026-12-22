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
    private enum Layout { Both, Original, Replacement }
    private sealed record Catalog(Folder Parent, string Directory, Guid OriginalId, Type OriginalType,
        Source Published, DateTime PublishedAt, IReadOnlyDictionary<Guid, WatchState> Initial);

    public async Task Publish(Publication job, Func<bool> inDvrFolder,
        Func<CancellationToken, Task<bool>> busy, CancellationToken ct)
    {
        var (id, source, _, staged, bytes, _, originalItemId) = job;
        var path = source.Path;
        var final = job.Final;
        bool replacing = false, published = false, deleted = false;
        Catalog? catalog = null;
        Dictionary<Guid, WatchState> history = new();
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
            var directory = Path.GetDirectoryName(path)!;
            if (parent.Path != directory && parent.Path != Path.GetDirectoryName(directory))
                throw new IOException("Original is outside its physical library parent");
            history = Snapshot(old);
            catalog = new(parent, directory, old.Id, old.GetType(), stagedFile with { Path = final }, DateTime.UtcNow, history);
            ct.ThrowIfCancellationRequested();
            if (!Enabled) throw new IOException("Replacement disabled before publication");
            if (!inDvrFolder() || Source.Inspect(path) != source || Source.Inspect(staged) != stagedFile)
                throw new IOException("File changed before publication");
            jobs.Move(id, "replacing");
            replacing = true;
            // Same filesystem, no overwrite. The Health removal listener must see this path
            // before the original goes away. Validation can detach the original's rows.
            File.Move(staged, final);
            published = true;
            jobs.Log(id, $"Published {final}; indexing before deletion");
            logger.LogInformation("Published {Output} ({Bytes} bytes), retaining {Source} ({Size} bytes) during import",
                final, bytes, path, source.Size);

            var item = await Index(job, catalog, Layout.Both, ct);
            while (true)
            {
                await job.CheckWhenIdle(catalog.Published, () => Enabled, inDvrFolder, busy, ct);
                (old, item) = RequirePair(job, catalog, item.Id);
                history = Synchronize(catalog, history, old, item, ct);
                if (await busy(ct)) continue;
                (old, item) = RequirePair(job, catalog, item.Id);
                Verify(old, history);
                Verify(item, history);
                if (await busy(ct)) continue;
                jobs.Log(id, $"Verified user data for {history.Count} users: {oldId} → {item.Id:N}");
                break;
            }
            if (!inDvrFolder() || Source.Inspect(final) != catalog.Published || Source.Inspect(path) != source)
                throw new IOException("File changed before deletion");
            ct.ThrowIfCancellationRequested();
            if (!Enabled) throw new InvalidOperationException("Replacement disabled before deletion");
            // DeleteItem may remove shared sidecars. Remove exactly the TS.
            File.Delete(path);
            deleted = true;
            logger.LogInformation("Deleted {Source} ({Size} bytes); verified {Output} ({Bytes} bytes)",
                path, source.Size, final, bytes);
            // The directory can collapse back into a Movie. Finish the bounded
            // reconciliation even if the administrator now disables compression.
            var survivor = await Index(job, catalog, Layout.Replacement, CancellationToken.None);
            if (survivor.Id != item.Id) jobs.Log(id, $"Replacement reindexed: {item.Id:N} → {survivor.Id:N}");
            history = Synchronize(catalog, history, null, survivor, CancellationToken.None);
            VerifySurvivor(job, catalog, Layout.Replacement, survivor.Id, history);
            var newId = survivor.Id.ToString("N");
            TransferHealth(id, oldId, path, newId, final, bytes);
            jobs.Move(id, "replaced", output: final, newItemId: newId);
            try { monitor.ReportFileSystemChanged(path); }
            catch (Exception ex) { logger.LogWarning(ex, "Could not notify library about {Path}", path); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !replacing)
        {
            // Still staged; the persistent intent survives shutdown.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Replacement error for {Source} ({Size} bytes) → {Output} ({Bytes} bytes); deleted={Deleted}",
                path, source.Size, final, bytes, deleted);
            var reason = ex.Message;
            if (deleted) reason = $"TS already deleted; inspect MKV and Recording Health: {reason}";
            else if (published && catalog != null)
            {
                try
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                    await job.Restage(catalog.Published, inDvrFolder, busy, cleanup.Token, () =>
                    {
                        // Capture playback before the reverse transition detaches rows again.
                        Video? Read(string file)
                        {
                            var rows = AtPath(file, false);
                            if (rows.Count == 0) return null;
                            if (rows.Count != 1 || rows[0] is not Video video || video.Path != file)
                                throw new IOException("Cannot safely snapshot ambiguous user data");
                            return video;
                        }
                        var ts = Read(path);
                        if (ts != null && (ts.Id != catalog.OriginalId || ts.GetType() != catalog.OriginalType))
                            throw new IOException("Original identity changed during rollback");
                        history = ResolveHistory(catalog, history, ts == null ? null : Snapshot(ts),
                            Read(final) is { } mkv ? Snapshot(mkv) : null);
                    });
                    published = false;
                    var restored = await Index(job, catalog, Layout.Original, CancellationToken.None);
                    history = Synchronize(catalog, history, restored, null, CancellationToken.None);
                    VerifySurvivor(job, catalog, Layout.Original, restored.Id, history);
                    reason += "; MKV returned to staging, original and user data verified";
                }
                catch (Exception rollback)
                {
                    reason += published ? "; left both paths for inspection: " : "; MKV staged, check original and user data: ";
                    reason += rollback.Message;
                    logger.LogError(rollback, "Could not complete rollback for {Path}", path);
                }
            }
            jobs.Move(id, "replace_failed", reason, output: published ? final : staged);
        }
    }

    private Dictionary<Guid, WatchState> Snapshot(Video item, bool requireRows = false)
    {
        var result = new Dictionary<Guid, WatchState>();
        foreach (var user in users.GetUsers())
        {
            if (requireRows && !item.UserData.Any(row => row.UserId == user.Id))
                throw new IOException("Missing imported user data");
            var data = userData.GetUserData(user, item) ?? throw new IOException("Cannot read recording user data");
            result.Add(user.Id, new(data.Played, data.PlayCount, data.PlaybackPositionTicks, data.LastPlayedDate,
                data.IsFavorite, data.Rating, data.AudioStreamIndex, data.SubtitleStreamIndex));
        }
        if (result.Count == 0 || item.UserData.Any(row => !result.ContainsKey(row.UserId)))
            throw new IOException("Cannot account for all recording users");
        return result;
    }

    private static Dictionary<Guid, WatchState> ResolveHistory(Catalog catalog, Dictionary<Guid, WatchState> history,
        Dictionary<Guid, WatchState>? source, Dictionary<Guid, WatchState>? destination)
    {
        if ((source != null && !history.Keys.ToHashSet().SetEquals(source.Keys)) ||
            (destination != null && !history.Keys.ToHashSet().SetEquals(destination.Keys)))
            throw new IOException("User accounts changed during replacement");
        // Collapse can reattach exactly the pre-publication row, even after
        // playback was reconciled to a newer state on both independent items.
        WatchState? Fresh(Guid user, WatchState? state) => state == catalog.Initial[user] ? null : state;
        return history.ToDictionary(pair => pair.Key, pair => pair.Value.Resolve(
            Fresh(pair.Key, source?[pair.Key]), Fresh(pair.Key, destination?[pair.Key]), catalog.PublishedAt));
    }

    private Dictionary<Guid, WatchState> Synchronize(Catalog catalog, Dictionary<Guid, WatchState> history,
        Video? original, Video? output, CancellationToken ct)
    {
        var source = original == null ? null : Snapshot(original);
        var destination = output == null ? null : Snapshot(output);
        var accounts = users.GetUsers().ToArray();
        if (!accounts.Select(u => u.Id).ToHashSet().SetEquals(history.Keys))
            throw new IOException("User accounts changed during replacement");
        // Resolve all conflicts before touching either item. A scan may have
        // reattached the original's keys to the MKV instead of the recreated TS.
        var resolved = ResolveHistory(catalog, history, source, destination);
        foreach (var user in accounts)
        {
            var state = resolved[user.Id];
            void Write(Video item, WatchState current)
            {
                if (current == state && item.UserData.Any(row => row.UserId == user.Id)) return;
                var copy = new UserItemData
                {
                    Key = item.GetUserDataKeys().First(), Played = state.Played, PlayCount = state.Count,
                    PlaybackPositionTicks = state.Position, LastPlayedDate = state.LastPlayed,
                    IsFavorite = state.Favorite, Rating = state.Rating,
                    AudioStreamIndex = state.Audio, SubtitleStreamIndex = state.Subtitle
                };
                userData.SaveUserData(user, item, copy, UserDataSaveReason.Import, ct);
            }
            if (original != null) Write(original, source![user.Id]);
            if (output != null) Write(output, destination![user.Id]);
        }
        return resolved;
    }

    private void Verify(Video item, Dictionary<Guid, WatchState> history)
    {
        var actual = Snapshot(item, requireRows: true);
        if (actual.Count != history.Count || history.Any(p => actual.GetValueOrDefault(p.Key) != p.Value))
            throw new IOException($"Could not confirm user data for {item.Path}");
    }

    // FindByPath hides owned/alternate rows and takes the newest match. A hidden
    // MKV may be pruned with the TS, even when the two rows have distinct IDs.
    private IReadOnlyList<BaseItem> AtPath(string path, bool folder) =>
        library.GetItemList(new InternalItemsQuery
        {
            Path = path, IsFolder = folder, Limit = 2, GroupByPresentationUniqueKey = false,
            IncludeAlternateVersions = true, IncludeOwnedItems = true, DtoOptions = new DtoOptions(true)
        });

    private Video? IndependentVideo(string path)
    {
        var matches = AtPath(path, false);
        if (matches.Count == 0) return null;
        if (matches.Count != 1 || matches[0] is not Video video || video.Path != path ||
            video.Id == Guid.Empty || !video.IsFileProtocol || video.IsVirtualItem || video.IsShortcut ||
            video.IsPlaceHolder || video.OwnerId != Guid.Empty || video.PrimaryVersionId.HasValue ||
            video.LocalAlternateVersions.Length != 0 || video.LinkedAlternateVersions.Length != 0 ||
            video.GetAllVersions().Count != 1 || library.FindByPath(path, false)?.Id != video.Id)
            throw new IOException($"Ambiguous, owned or alternate library version: {path}");
        return video;
    }

    private Folder? DirectoryFolder(Catalog catalog)
    {
        if (catalog.Parent.Path == catalog.Directory) return catalog.Parent;
        var matches = AtPath(catalog.Directory, true);
        if (matches.Count == 0) return null; // Collapsed single Movie.
        if (matches.Count != 1 || matches[0] is not Folder folder || folder.Path != catalog.Directory ||
            folder.ParentId != catalog.Parent.Id || folder.IsVirtualItem || !folder.IsFileProtocol)
            throw new IOException($"Ambiguous recording directory: {catalog.Directory}");
        return folder;
    }

    private static void CheckIdentity(Video video, Catalog catalog, Folder parent, bool original)
    {
        if (video.ContainingFolderPath != catalog.Directory || video.ParentId != parent.Id ||
            (original ? video.Id != catalog.OriginalId || video.GetType() != catalog.OriginalType
                      : video.Id == catalog.OriginalId))
            throw new IOException($"Library identity, type or directory changed: {video.Path}");
    }

    private (Video Original, Video Output) RequirePair(Publication job, Catalog catalog, Guid outputId)
    {
        var folder = DirectoryFolder(catalog) ?? throw new IOException("Recording directory no longer indexed");
        var old = IndependentVideo(job.Original.Path) ?? throw new IOException("Original is no longer indexed");
        var item = IndependentVideo(job.Final) ?? throw new IOException("Replacement is no longer indexed");
        CheckIdentity(old, catalog, folder, true);
        CheckIdentity(item, catalog, folder, false);
        if (item.Id != outputId) throw new IOException("Replacement identity changed before deletion");
        return (old, item);
    }

    private void VerifySurvivor(Publication job, Catalog catalog, Layout layout, Guid id,
        Dictionary<Guid, WatchState> history)
    {
        var original = layout == Layout.Original;
        var expected = original ? job.Original : catalog.Published;
        var removed = original ? job.Final : job.Original.Path;
        var item = IndependentVideo(expected.Path);
        if (Source.Inspect(expected.Path) != expected || Path.Exists(removed) || AtPath(removed, false).Count != 0 ||
            item == null || item.Id != id)
            throw new IOException("Could not confirm final file and library identity");
        CheckIdentity(item, catalog, DirectoryFolder(catalog) ?? catalog.Parent, original);
        Verify(item, history);
    }

    private async Task<Video> Index(Publication job, Catalog catalog, Layout layout, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        Task Validate(Folder folder) => folder.ValidateChildren(new Progress<double>(),
            new MetadataRefreshOptions(new DirectoryService(fileSystem)), recursive: false,
            cancellationToken: timeout.Token).WaitAsync(timeout.Token);
        try
        {
            while (true)
            {
                // v12 MovieResolver may exchange a Movie for a Folder or vice
                // versa. Non-recursive validation doesn't scan a new folder.
                await Validate(catalog.Parent);
                var folder = DirectoryFolder(catalog);
                if (folder != null && folder.Id != catalog.Parent.Id) await Validate(folder);
                var old = IndependentVideo(job.Original.Path);
                var item = IndependentVideo(job.Final);
                var parent = folder ?? catalog.Parent;
                if (layout == Layout.Both && folder != null && old != null && item != null)
                {
                    CheckIdentity(old, catalog, folder, true);
                    CheckIdentity(item, catalog, folder, false);
                    return item;
                }
                if (layout == Layout.Replacement && old == null && item != null)
                {
                    CheckIdentity(item, catalog, parent, false);
                    return item;
                }
                if (layout == Layout.Original && old != null && item == null)
                {
                    CheckIdentity(old, catalog, parent, true);
                    return old;
                }
                await Task.Delay(TimeSpan.FromSeconds(3), timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Jellyfin did not reconcile {layout} in {catalog.Directory} within two minutes");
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
