using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml;
using MusicPlayerAvaloniaPort.Helpers;
using MusicPlayerAvaloniaPort.Persistence.Configuration;
using MusicPlayerAvaloniaPort.Services.Song;
using MusicPlayerAvaloniaPort.ViewModels;
using MusicPlayerAvaloniaPort.Services.Infrastructure;
using MusicPlayerSyncInterface;
using MusicPlayerSyncInterface.DTOs;

namespace MusicPlayerAvaloniaPort.Views.Statistics;

public partial class StatisticsView : UserControl
{
    readonly SongPlaybackService songPlaybackService = ServiceContainer.GetService<SongPlaybackService>();
    readonly DbWrapperService dbWrapper = ServiceContainer.GetService<DbWrapperService>();

    Window? window => TopLevel.GetTopLevel(this) as Window;
    StatisticsViewModel? viewModel => DataContext as StatisticsViewModel;

    DataGrid? dataGrid => this.GetLogicalDescendants().OfType<DataGrid>().FirstOrDefault(x => x.Name == "DataGrid");

    // In-memory snapshot of the songs loaded from the DB. Search/reload reorder this list instead of
    // hitting the database again and again (a per-keystroke DB reload is what made the grid feel dead).
    readonly List<StatisticsSongViewModel> allSongs = [];
    // The search text that is currently applied (null = no search active -> default score order).
    // Searching only reorders the list (like the DxMGP port), it doesn't filter rows out.
    string? appliedSearchText;
    // Substring filter applied through the "Filter for..." context menu entry (null = all rows shown).
    // Like in the DxMGP port a reload (Refresh / after rename etc.) clears the filter again.
    string? appliedFilter;

    StatisticsSongViewModel? SelectedSong => dataGrid?.SelectedItem as StatisticsSongViewModel;
    MessageBox GetMessageBox() => new((ex) => Console.WriteLine(ex), window, this);

    // All songs whose rows are currently selected in the grid. The bulk operations work on these; a
    // single selected row makes a bulk operation behave like the corresponding single operation.
    List<StatisticsSongViewModel> GetSelectedSongs() =>
        dataGrid?.SelectedItems?.OfType<StatisticsSongViewModel>()
            .GroupBy(song => song.SongId)
            .Select(group => group.First())
            .ToList()
        ?? [];

    // Loads the database entry of a selected song row (a detached snapshot; the per-entry operations
    // resolve the row again in their own context).
    UpvotedSong? LoadUpvotedSong(Guid songId)
    {
        using var dbContext = dbWrapper.GetContext();
        return dbContext.DumpUpvotedSongs().FirstOrDefault(x => x.SongId == songId);
    }

    public StatisticsView()
    {
        // Avalonia Init
        AvaloniaXamlLoader.Load(this);

        // Events
        this.Loaded += StatisticsView_Loaded;
    }

    bool searchFocusHandlerSubscribed;

    private async void StatisticsView_Loaded(object? sender, RoutedEventArgs e)
    {
        Debug.WriteLine("StatisticsView loaded!");

        // Focus the search box whenever the statistics window opens. The window instance is reused
        // between opens (see AvaloniaWindowManager), so Opened (fires on every show) is subscribed here
        // instead of only focusing once during Loaded.
        if (!searchFocusHandlerSubscribed && window is { } statisticsWindow)
        {
            statisticsWindow.Opened += StatisticsWindow_Opened;
            searchFocusHandlerSubscribed = true;
        }

        await ReloadSongsAsync();

        FocusSearchTextBox();
    }

    private void StatisticsWindow_Opened(object? sender, EventArgs e) => FocusSearchTextBox();

    private void FocusSearchTextBox()
    {
        this.GetLogicalDescendants().OfType<TextBox>().FirstOrDefault(x => x.Name == "searchTextBox")?.Focus();
    }

    // ---------- Loading / ordering ----------

    async Task ReloadSongsAsync()
    {
        var songs = await GetSongsAsync();
        allSongs.Clear();
        allSongs.AddRange(songs);

        // Like the Refresh button of the DxMGP port: a reload brings ALL rows back (the "Filter for..."
        // view is temporary). An applied search/column sort is kept.
        appliedFilter = null;

        RepopulateSongList();
    }

    void RepopulateSongList()
    {
        IEnumerable<StatisticsSongViewModel> orderedSongs = allSongs;

        // "Filter for..." restricts the shown rows to those whose name contains the filter text.
        if (!string.IsNullOrEmpty(appliedFilter))
            orderedSongs = orderedSongs.Where(song => song.Name.Contains(appliedFilter, StringComparison.OrdinalIgnoreCase));

        orderedSongs = !string.IsNullOrEmpty(appliedSearchText)
            ? orderedSongs.OrderBy(song => HelperFuncs.LevenshteinDistanceWrapper(appliedSearchText, song.Name))
            : orderedSongs.OrderByDescending(song => song.Score);

        viewModel?.StatisticsSongVMs.Clear();
        foreach (var song in orderedSongs)
            viewModel?.StatisticsSongVMs.Add(song);

        // If a column sort is active the DataGrid keeps its SortDescriptions across reloads and re-applies
        // them to the fresh rows here. Without an active sort this simply shows the order filled in above.
        dataGrid?.CollectionView.Refresh();
    }

    public async Task<List<StatisticsSongViewModel>> GetSongsAsync() =>
        await Task.Run(() =>
            (dbWrapper?
                .GetContext()
                .DumpUpvotedSongs()
                .Select(song => new StatisticsSongViewModel(song))
            ?? []).ToList());

    // ---------- Toolbar ----------

    // Reloads the data from the database. Any active ordering (search or column sort) is kept,
    // like the Refresh button in the DxMGP port re-applied the last sort.
    private async void RefreshButton_Click(object? sender, RoutedEventArgs e)
    {
        await ReloadSongsAsync();
    }

    // Selects and scrolls to the row of the song that is currently playing.
    private void ToPlayingButton_Click(object? sender, RoutedEventArgs e)
    {
        var grid = dataGrid;
        var currentlyPlaying = songPlaybackService.CurrentlyPlaying;
        var currentlyPlayingVM = viewModel?.StatisticsSongVMs.FirstOrDefault(x => x.SongId == currentlyPlaying?.UpvotedSongId);
        if (grid == null || currentlyPlayingVM == null)
            return;

        grid.ScrollIntoView(currentlyPlayingVM, null);
        grid.SelectedItem = currentlyPlayingVM;
    }

    private async void SearchButton_Click(object? sender, RoutedEventArgs e)
    {
        var searchTextBox = this.GetLogicalDescendants().OfType<TextBox>().FirstOrDefault(x => x.Name == "searchTextBox");
        var searchString = searchTextBox?.Text;
        if (searchString == null)
            return;

        await ApplySearchAsync(searchString);
    }

    private void searchTextBox_KeyDown(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        e.Handled = true;
        SearchButton_Click(sender, new RoutedEventArgs());
    }

    // Called when a column header is clicked: the DataGrid applies its own sort (ascending/descending).
    // That sort replaces an applied search ordering - the text stays in the box, so hitting Search
    // again simply re-applies the search.
    private void DataGrid_Sorting(object? sender, DataGridColumnEventArgs e)
    {
        appliedSearchText = null;
    }

    async Task ApplySearchAsync(string searchString)
    {
        searchString = searchString.Trim();
        appliedSearchText = searchString.Length == 0 ? null : searchString;

        // A search (or an empty search = reset to default order) shows the raw collection order, so any
        // column sort the DataGrid is currently holding has to be dropped first.
        var grid = dataGrid;
        if (grid?.CollectionView.SortDescriptions is { Count: > 0 })
        {
            using (grid.CollectionView.DeferRefresh())
                grid.CollectionView.SortDescriptions.Clear();
        }

        RepopulateSongList();
    }

    // ---------- Context menu ----------

    private void Play_Click(object? sender, RoutedEventArgs e)
    {
        if (dataGrid?.SelectedItem is not StatisticsSongViewModel song)
            return;

        var availableSong = songPlaybackService.FindAvailableSong(song.SongId);

        if (availableSong == null)
            return;

        songPlaybackService.PlaySpecificSong(availableSong);
    }

    // Queues the selected song at the end of the runtime playback history (like the "Queue" entry of
    // the DxMGP statistics context menu appended to its playlist).
    private void Queue_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedSong is not { } song)
            return;

        var availableSong = songPlaybackService.FindAvailableSong(song.SongId);
        if (availableSong == null)
            return;

        songPlaybackService.QueueSong(availableSong);
    }

    // Shows/hides context menu entries that only make sense for the row that is currently playing
    // ("Open in Browser with timestamp" jumps to the current playback position of that very song), and
    // keeps the bulk entries in sync with the current row selection.
    private void StatisticsContextMenu_Opening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (sender is not ContextMenu menu)
            return;

        var timestampMenuItem = menu.Items.OfType<MenuItem>().FirstOrDefault(item => item.Name == "OpenInBrowserWithTimestampMenuItem");
        if (timestampMenuItem != null)
        {
            var selectedSong = SelectedSong;
            timestampMenuItem.IsVisible =
                selectedSong != null && selectedSong.SongId == songPlaybackService.CurrentlyPlaying?.UpvotedSongId;
        }

        // The bulk operations work on all selected rows; show how many are selected and disable them for
        // an empty selection.
        int selectedCount = GetSelectedSongs().Count;
        string songsLabel = selectedCount == 1 ? "1 Song" : $"{selectedCount} Songs";
        var bulkRenameMenuItem = menu.Items.OfType<MenuItem>().FirstOrDefault(item => item.Name == "BulkRenameMenuItem");
        if (bulkRenameMenuItem != null)
        {
            bulkRenameMenuItem.Header = $"Bulk Rename {songsLabel}";
            bulkRenameMenuItem.IsEnabled = selectedCount > 0;
        }
        var bulkDeleteMenuItem = menu.Items.OfType<MenuItem>().FirstOrDefault(item => item.Name == "BulkDeleteMenuItem");
        if (bulkDeleteMenuItem != null)
        {
            bulkDeleteMenuItem.Header = $"Bulk Delete {songsLabel}";
            bulkDeleteMenuItem.IsEnabled = selectedCount > 0;
        }
    }

    private async void CopyTitle_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedSong is not { } song)
            return;

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null)
            return;

        await clipboard.SetTextAsync(song.Name);
    }

    private async void CopyUrl_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedSong is not { } song)
            return;

        string? url = await ResolveYoutubeUrlAsync(song);
        if (url == null)
        {
            GetMessageBox().Show("Copy URL failed", "Could not resolve the YouTube video of this song (yt-dlp search failed).");
            return;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null)
            return;

        await clipboard.SetTextAsync(url);
    }

    private async void OpenInBrowser_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedSong is not { } song)
            return;

        string? url = await ResolveYoutubeUrlAsync(song);
        if (url == null)
        {
            GetMessageBox().Show("Open in Browser failed", "Could not resolve the YouTube video of this song (yt-dlp search failed).");
            return;
        }

        PlatformShell.OpenWithDefaultApplication(url);
    }

    // Only offered for the currently playing song (see StatisticsContextMenu_Opening): opens its YouTube
    // video at the current playback position and pauses playback, like the DxMGP context menu did.
    private async void OpenInBrowserWithTimestamp_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedSong is not { } song)
            return;

        string? url = await ResolveYoutubeUrlAsync(song);
        if (url == null)
        {
            GetMessageBox().Show("Open in Browser failed", "Could not resolve the YouTube video of this song (yt-dlp search failed).");
            return;
        }

        if (songPlaybackService.CurrentlyPlaying?.UpvotedSongId == song.SongId)
        {
            var audioLibWrapper = ServiceContainer.GetService<AudioLibWrapperService>();
            int seconds = audioLibWrapper.PlayProgress != null && audioLibWrapper.SongDurationSeconds != null
                ? (int)(audioLibWrapper.PlayProgress.Value * audioLibWrapper.SongDurationSeconds.Value)
                : 0;
            if (seconds > 0)
                url += $"&t={seconds}s";

            audioLibWrapper.TogglePlayPause();
        }

        PlatformShell.OpenWithDefaultApplication(url);
    }

    private void OpenInExplorer_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedSong is not { } song)
            return;

        var availableSong = songPlaybackService.FindAvailableSong(song.SongId);
        if (availableSong == null || !File.Exists(availableSong.FilePath))
        {
            GetMessageBox().Show("Open in Explorer failed", "This entry isnt linked to a song file in the music library!");
            return;
        }

        // Windows: Explorer with the file selected. Linux: Dolphin/Nautilus reveal (see PlatformShell).
        if (!PlatformShell.RevealFileInFileManager(availableSong.FilePath))
            GetMessageBox().Show("Open in Explorer failed", "Could not open the file manager.");
    }

    private async void ResetVolumeMultiplier_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedSong is not { } song)
            return;

        ServiceContainer.GetService<SongVolumeService>().ResetVolumeMultiplier(song.SongId);

        // Reload so the Volume column shows the reset value immediately (like the DxMGP refresh did).
        await ReloadSongsAsync();
    }

    private void ShowCoverPicture_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedSong is not { } song)
            return;

        var availableSong = songPlaybackService.FindAvailableSong(song.SongId);
        if (availableSong == null || !File.Exists(availableSong.FilePath))
        {
            GetMessageBox().Show("Show Cover Picture failed", "This entry isnt linked to a song file in the music library!");
            return;
        }

        try
        {
            using var tagFile = TagLib.File.Create(availableSong.FilePath);
            if (tagFile.Tag.Pictures.Length == 0)
            {
                GetMessageBox().Show("Show Cover Picture failed", "This song file has no embedded cover picture!");
                return;
            }

            byte[] pictureData = tagFile.Tag.Pictures[0].Data.Data;
            if (pictureData.Length <= 4096)
            {
                GetMessageBox().Show("Show Cover Picture failed", "The embedded cover picture is smaller than 4096 bytes, so it is ignored.");
                return;
            }

            string coverPath = Path.Combine(Path.GetTempPath(), "MusicPlayerCoverPicture.png");
            File.WriteAllBytes(coverPath, pictureData);

            if (!PlatformShell.OpenWithDefaultApplication(coverPath))
                GetMessageBox().Show("Show Cover Picture failed", $"Could not open \"{coverPath}\".");
        }
        catch (Exception ex)
        {
            GetMessageBox().Show("Show Cover Picture failed", ex.Message);
        }
    }

    private async void FilterFor_Click(object? sender, RoutedEventArgs e)
    {
        // Like the DxMGP port: a substring filter over the song names, applied until the next reload.
        string filter = await GetMessageBox().GetTextAsync("What do you want to filter for?");
        if (string.IsNullOrEmpty(filter))
            return;

        appliedFilter = filter;
        RepopulateSongList();
    }

    private async void DeleteEntry_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedSong is not { } song)
            return;

        if (songPlaybackService.CurrentlyPlaying?.UpvotedSongId == song.SongId)
        {
            GetMessageBox().Show("Cant delete song", "You cant play a file and delete it at the same time!");
            return;
        }

        var upvotedSong = LoadUpvotedSong(song.SongId);
        if (upvotedSong == null)
        {
            GetMessageBox().Show("Cant delete song", "The database entry for this song was not found anymore!");
            return;
        }

        if (!await GetMessageBox().AskYesNoAsync("Delete Entry", $"Do you really want to delete \"{upvotedSong.Name}\"?\n\n" +
            "This deletes the song entry AND the song file from the database and from all synchronized song libraries!"))
            return;

        var (error, skippedFiles) = await DeleteSongEntryAsync(upvotedSong);
        if (error != null)
        {
            GetMessageBox().Show("Cant delete song", error);
            return;
        }

        // If the library turned out to be registered for a different account, warn about it
        var syncService = ServiceContainer.GetService<SongSyncService>();
        var ownerWarning = syncService.TakeSongLibraryOwnerWarning();
        if (ownerWarning != null)
            GetMessageBox().Show("Song library account warning", ownerWarning);

        // Refresh the statistics list (the row is gone)
        await ReloadSongsAsync();

        GetMessageBox().Show("Delete successful", $"Successfully deleted \"{upvotedSong.Name}\" from the database and the song libraries!" + (skippedFiles > 0
            ? $"\n\nNote: {skippedFiles} file(s) with the old name were left alone, since their album/artist metadata did not match this song entry."
            : ""));
    }

    // Resolves the YouTube watch URL of a song title through a yt-dlp search (see YoutubeHelper).
    static async Task<string?> ResolveYoutubeUrlAsync(StatisticsSongViewModel song)
    {
        string? videoId = await YoutubeHelper.GetYoutubeVideoIdAsync(song.Name);
        return videoId == null ? null : YoutubeHelper.BuildWatchUrl(videoId);
    }

    private async void Rename_Click(object? sender, RoutedEventArgs e)
    {
        if (dataGrid?.SelectedItem is not StatisticsSongViewModel song)
            return;

        var availableSong = songPlaybackService.FindAvailableSong(song.SongId);
        if (availableSong == null)
        {
            GetMessageBox().Show("Cant rename song", "This entry isnt linked to a song file in the music library!");
            return;
        }

        if (songPlaybackService.CurrentlyPlaying?.UpvotedSongId == song.SongId)
        {
            GetMessageBox().Show("Cant rename song", "You cant play a file and rename it at the same time!");
            return;
        }

        var upvotedSong = LoadUpvotedSong(song.SongId);
        if (upvotedSong == null)
        {
            GetMessageBox().Show("Cant rename song", "The database entry for this song was not found anymore!");
            return;
        }

        string oldName = upvotedSong.Name;
        string oldExtension = Path.GetExtension(oldName);

        var newTitle = await GetMessageBox().GetTextAsync($"What name should \"{Path.GetFileNameWithoutExtension(oldName)}\" get?");
        if (string.IsNullOrWhiteSpace(newTitle))
            return;
        newTitle = newTitle.Trim();

        if (newTitle == Path.GetFileNameWithoutExtension(oldName))
        {
            GetMessageBox().Show("Cant rename song", "You didn't change the name...");
            return;
        }
        if (newTitle.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || newTitle.Contains('/') || newTitle.Contains('\\'))
        {
            GetMessageBox().Show("Cant rename song", $"\"{newTitle}\" contains invalid characters!");
            return;
        }

        string newName = Path.HasExtension(newTitle) ? newTitle : newTitle + oldExtension;
        if (newName == oldName)
        {
            GetMessageBox().Show("Cant rename song", "You didn't change the name...");
            return;
        }

        var (error, skippedCopies) = await RenameSongEntryAsync(upvotedSong, newName);
        if (error != null)
        {
            GetMessageBox().Show("Cant rename song", error);
            return;
        }

        // If the library turned out to be registered for a different account, warn about it
        var syncService = ServiceContainer.GetService<SongSyncService>();
        var ownerWarning = syncService.TakeSongLibraryOwnerWarning();
        if (ownerWarning != null)
            GetMessageBox().Show("Song library account warning", ownerWarning);

        // Refresh the statistics list (row name etc.), keeping the active search/column sort
        await ReloadSongsAsync();

        GetMessageBox().Show("Rename successful", $"Successfully renamed \"{oldName}\" to \"{newName}\"!" + (skippedCopies > 0
            ? $"\n\nNote: {skippedCopies} file(s) with the old name were left alone, since their album/artist metadata did not match this song entry."
            : ""));
    }

    // ---------- Bulk operations ----------

    // Bulk rename of the selected rows: two pattern inputs (find/replace with a "*" wildcard, see
    // BulkRenamePattern), a preview confirmation, then every matching song is renamed through the same
    // per-entry flow as the single rename (server commit point per entry, files, database, state file).
    // Entries that do not match the pattern or cannot be renamed are reported and skipped.
    private async void BulkRename_Click(object? sender, RoutedEventArgs e)
    {
        var songs = GetSelectedSongs();
        if (songs.Count == 0)
            return;

        var syncService = ServiceContainer.GetService<SongSyncService>();

        // Wildcard patterns are the simple option; regular expressions are offered for the cases where
        // the varying part cannot be described with a single "*" (alternations, repetition, ...).
        // Cancel (or closing the prompt) aborts the whole bulk rename.
        bool? regexChoice = await GetMessageBox().AskYesNoCancelAsync("Bulk rename",
            "Treat the patterns as regular expressions?\n\n" +
            "No  = simple wildcard (\"*\" matches any text), e.g. \"Artist - * - Album\"\n" +
            "Yes = .NET regular expressions (replacement may use $1, ${name}, ...), e.g. \"^Artist - (.*) - Album$\"");
        if (regexChoice == null)
            return;
        bool useRegex = regexChoice.Value;
        List<string> selectedTitles = songs.Select(song => song.Name).ToList();

        // Pre-fill the search pattern with the common prefix/suffix of the selected titles, so a quick
        // common rename ("Artist - * - Album") usually only needs the replacement pattern typed.
        string suggestedFind = useRegex
            ? BulkRenamePattern.SuggestRegexPattern(selectedTitles)
            : BulkRenamePattern.SuggestFindPattern(selectedTitles);
        string? findPattern = await GetMessageBox().GetTextOrCancelAsync(
            useRegex
                ? "Bulk rename: search pattern (regular expression)\n\nThe pattern is matched against the song title; capture groups are available to the replacement"
                : "Bulk rename: search pattern\n\nUse \"*\" as wildcard for the part that changes, e.g. \"Artist - * - Album\"",
            initialText: suggestedFind);
        if (findPattern == null)
            return; // cancelled
        if (string.IsNullOrEmpty(findPattern))
        {
            GetMessageBox().Show("Cant bulk rename", "The search pattern must not be empty.");
            return;
        }
        string? replacePatternInput = await GetMessageBox().GetTextOrCancelAsync(
            useRegex
                ? "Bulk rename: replacement (regular expression)\n\nUse $1, $2, ${name}, ... to insert captured groups"
                : "Bulk rename: replacement\n\nUse \"*\" to keep the wildcard part, e.g. \"Album - *\"");
        if (replacePatternInput == null)
            return; // cancelled
        string replacePattern = replacePatternInput;
        string? patternError = useRegex
            ? BulkRenamePattern.ValidateRegex(findPattern, replacePattern)
            : BulkRenamePattern.Validate(findPattern, replacePattern);
        if (patternError != null)
        {
            GetMessageBox().Show("Cant bulk rename", patternError);
            return;
        }

        Func<string, string?> applyPattern = useRegex
            ? title => BulkRenamePattern.ApplyRegex(title, findPattern, replacePattern)
            : title => BulkRenamePattern.Apply(title, findPattern, replacePattern);

        // Resolve the selected entries and compute their new file names up front, so entries that do not
        // match the pattern or would produce invalid names are reported before anything changes.
        var plans = new List<(UpvotedSong Row, string NewName)>();
        var skipped = new List<string>();
        using (var dbContext = dbWrapper.GetContext())
        {
            var allRows = dbContext.DumpUpvotedSongs();
            foreach (var song in songs)
            {
                var row = allRows.FirstOrDefault(x => x.SongId == song.SongId);
                if (row == null)
                {
                    skipped.Add($"\"{song.Name}\": database entry not found");
                    continue;
                }

                if (applyPattern(Path.GetFileNameWithoutExtension(row.Name)) is not { } rawTitle)
                {
                    skipped.Add($"\"{song.Name}\": does not match the pattern");
                    continue;
                }

                string? invalidReason = ValidateBulkRenameResult(row, rawTitle, out string newName);
                if (invalidReason != null)
                {
                    skipped.Add($"\"{song.Name}\": {invalidReason}");
                    continue;
                }
                plans.Add((row, newName));
            }
        }

        if (plans.Count == 0)
        {
            GetMessageBox().Show("Cant bulk rename", "No selected song can be renamed with this pattern." +
                (skipped.Count > 0 ? "\n\nSkipped:\n" + FormatList(skipped) : ""));
            return;
        }

        var previewLines = plans.Take(15).Select(plan =>
            $"\"{Path.GetFileNameWithoutExtension(plan.Row.Name)}\" -> \"{Path.GetFileNameWithoutExtension(plan.NewName)}\"");
        string preview = string.Join("\n", previewLines);
        if (plans.Count > 15)
            preview += $"\n... and {plans.Count - 15} more";

        string skipText = skipped.Count > 0 ? "\n\nSkipped:\n" + FormatList(skipped) : "";
        if (!await GetMessageBox().AskYesNoAsync("Bulk rename", $"Rename {plans.Count} selected song(s)?\n\n{preview}{skipText}"))
            return;

        // Apply entry by entry - each rename goes through the same per-entry migration flow as a single
        // rename. A failed entry is reported and skipped; already processed entries keep their new names
        // (their migration state was bumped), the remaining ones can be retried in a later bulk run.
        int renamed = 0;
        var failures = new List<string>();
        foreach (var plan in plans)
        {
            if (songPlaybackService.CurrentlyPlaying?.UpvotedSongId == plan.Row.SongId)
            {
                failures.Add($"\"{Path.GetFileNameWithoutExtension(plan.Row.Name)}\": is currently playing");
                continue;
            }

            var (error, _) = await RenameSongEntryAsync(plan.Row, plan.NewName);
            if (error != null)
                failures.Add($"\"{Path.GetFileNameWithoutExtension(plan.Row.Name)}\": {error}");
            else
                renamed++;
        }

        // If the library turned out to be registered for a different account, warn about it
        var ownerWarning = syncService.TakeSongLibraryOwnerWarning();
        if (ownerWarning != null)
            GetMessageBox().Show("Song library account warning", ownerWarning);

        await ReloadSongsAsync();

        GetMessageBox().Show("Bulk rename", BuildBulkResult("renamed", renamed, plans.Count, failures));
    }

    // Bulk delete of the selected rows: one confirmation, then every song is deleted through the same
    // per-entry flow as the single delete. Entries that cannot be deleted are reported and skipped.
    private async void BulkDelete_Click(object? sender, RoutedEventArgs e)
    {
        var songs = GetSelectedSongs();
        if (songs.Count == 0)
            return;

        var rows = new List<UpvotedSong>();
        using (var dbContext = dbWrapper.GetContext())
        {
            var allRows = dbContext.DumpUpvotedSongs();
            foreach (var song in songs)
            {
                var row = allRows.FirstOrDefault(x => x.SongId == song.SongId);
                if (row != null)
                    rows.Add(row);
            }
        }
        if (rows.Count == 0)
        {
            GetMessageBox().Show("Cant bulk delete", "The database entries of the selected songs were not found anymore!");
            return;
        }

        if (!await GetMessageBox().AskYesNoAsync("Bulk delete", $"Do you really want to delete {rows.Count} selected songs?\n\n" +
            "This deletes the song entries AND the song files from the database and from all synchronized song libraries!"))
            return;

        var syncService = ServiceContainer.GetService<SongSyncService>();
        int deleted = 0;
        var failures = new List<string>();
        foreach (var row in rows)
        {
            if (songPlaybackService.CurrentlyPlaying?.UpvotedSongId == row.SongId)
            {
                failures.Add($"\"{Path.GetFileNameWithoutExtension(row.Name)}\": is currently playing");
                continue;
            }

            var (error, _) = await DeleteSongEntryAsync(row);
            if (error != null)
                failures.Add($"\"{Path.GetFileNameWithoutExtension(row.Name)}\": {error}");
            else
                deleted++;
        }

        // If the library turned out to be registered for a different account, warn about it
        var ownerWarning = syncService.TakeSongLibraryOwnerWarning();
        if (ownerWarning != null)
            GetMessageBox().Show("Song library account warning", ownerWarning);

        await ReloadSongsAsync();

        GetMessageBox().Show("Bulk delete", BuildBulkResult("deleted", deleted, rows.Count, failures));
    }

    // Validates the title produced by a bulk rename pattern and computes the resulting file name.
    static string? ValidateBulkRenameResult(UpvotedSong row, string rawTitle, out string newName)
    {
        newName = "";
        string newTitle = rawTitle.Trim();
        if (newTitle.Length == 0)
            return "the result is empty";

        // Report which characters are actually the problem (a Windows file name cannot contain
        // < > : " / \ | ? *; everything else, including accented letters and the full-width look-alike
        // characters commonly used in music library names, is fine).
        var invalidCharacters = new List<string>();
        foreach (char c in newTitle)
        {
            if (Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 || c == '/' || c == '\\')
            {
                string display = c < 32 ? "\\u" + ((int)c).ToString("X4") : "'" + c + "'";
                if (!invalidCharacters.Contains(display))
                    invalidCharacters.Add(display);
            }
        }
        if (invalidCharacters.Count > 0)
            return "the result contains invalid filename characters: " + string.Join(" ", invalidCharacters) +
                " (Windows forbids < > : \" / \\ | ? * - use a look-alike like \u2236 or \u29F8 if one is really needed)";

        string extension = Path.GetExtension(row.Name);
        newName = Path.HasExtension(newTitle) ? newTitle : newTitle + extension;
        if (newName == row.Name)
            return "the name does not change";
        return null;
    }

    // Shortens a list of messages for a dialog, showing at most maxItems entries.
    static string FormatList(IReadOnlyCollection<string> items, int maxItems = 10)
    {
        string text = string.Join("\n", items.Take(maxItems).Select(item => "- " + item));
        return items.Count > maxItems ? text + $"\n- ... and {items.Count - maxItems} more" : text;
    }

    static string BuildBulkResult(string verb, int succeeded, int total, IReadOnlyCollection<string> failures)
    {
        string result = $"{succeeded} of {total} selected songs {verb}.";
        if (failures.Count > 0)
            result += $"\n\n{failures.Count} could not be processed:\n" + FormatList(failures);
        return result;
    }

    static void RollbackFileRenames(List<(string OldPath, string NewPath)> renamedFiles)
    {
        for (int i = renamedFiles.Count - 1; i >= 0; i--)
        {
            try
            {
                if (File.Exists(renamedFiles[i].NewPath) && !File.Exists(renamedFiles[i].OldPath))
                    File.Move(renamedFiles[i].NewPath, renamedFiles[i].OldPath);
            }
            catch { }
        }
    }

    /// <summary>
    /// Renames one song entry (the per-entry flow behind the single rename and the bulk rename menu
    /// entries): preflights the library files, posts the migration (the commit point on the server),
    /// renames all matching file copies, updates the local database row and the in-memory song lists,
    /// and bumps the library migration state. Returns null on success, otherwise an error message.
    /// skippedCopies counts same-named files that were left alone because their album/artist metadata
    /// does not match the entry.
    /// </summary>
    async Task<(string? Error, int SkippedCopies)> RenameSongEntryAsync(UpvotedSong row, string newName)
    {
        var syncService = ServiceContainer.GetService<SongSyncService>();
        string oldName = row.Name;

        // Only rename files whose tags match this entry (a file with the same file name but different
        // album/artist tags is a different song). Entries without album/artist metadata (legacy entries)
        // can only be identified by their file name.
        var filesToRename = new List<string>();
        int skippedCopies = 0;
        var candidates = Config.Data.SongLibraryPath != null
            ? SongSyncService.FindSongFilesByName(Config.Data.SongLibraryPath, oldName)
            : new List<string>();
        if (string.IsNullOrWhiteSpace(row.Artist) && string.IsNullOrWhiteSpace(row.Album))
        {
            filesToRename.AddRange(candidates);
        }
        else
        {
            foreach (string candidate in candidates)
            {
                if (SongSyncService.SongFileMatchesEntry(candidate, row))
                    filesToRename.Add(candidate);
                else
                    skippedCopies++;
            }
        }
        if (filesToRename.Count == 0)
            return ("No file of this song could be found in the song library.\n\n" +
                (skippedCopies > 0
                    ? "Files with this name exist, but their album/artist metadata does not match this song entry, so they were not renamed."
                    : "Files with this name exist, but they could not be read or matched to this song entry."), skippedCopies);

        foreach (string oldFilePath in filesToRename)
        {
            string collidingTargetPath = Path.Combine(Path.GetDirectoryName(oldFilePath) ?? "", newName);
            if (File.Exists(collidingTargetPath) && File.Exists(oldFilePath))
                return ($"A file called \"{newName}\" already exists in the song library!", skippedCopies);
        }

        // Commit point: the migration POST on the server. The server assigns the migration number and
        // renames the entry with the given SongId. If this fails, abort without changing anything locally,
        // since migrations should only be done with a working server connection.
        var createdMigration = await Task.Run(() =>
            syncService.PostSongLibraryMigration(new SongLibraryMigration(oldName, newName, SongLibraryMigrationType.Rename)
            {
                SongId = row.SongId
            }));

        if (createdMigration == null)
            return ("The sync server did not accept the rename.\n\n" + syncService.State +
                "\n\n(Songs can only be renamed while the connection to the sync server is up and their entry was synced)", skippedCopies);

        // Rename every copy of the file in the song library (there can be copies in multiple subfolders).
        // If a copy is already gone and its target already exists, another client (e.g. sharing the library
        // via NAS) already renamed it - that counts as done. Only if all renames went through is the
        // migration state bumped, so a failed rename is going to be retried automatically on the next sync.
        var renamedFiles = new List<(string OldPath, string NewPath)>();
        try
        {
            foreach (string oldFilePath in filesToRename)
            {
                string newFilePath = Path.Combine(Path.GetDirectoryName(oldFilePath) ?? "", newName);
                if (File.Exists(newFilePath))
                {
                    if (File.Exists(oldFilePath))
                    {
                        // A different file with the target name is in the way (appeared since the pre-check).
                        RollbackFileRenames(renamedFiles);
                        return ($"A file called \"{newName}\" already exists in the song library!", skippedCopies);
                    }
                    renamedFiles.Add((oldFilePath, newFilePath)); // Another client already renamed this copy
                    continue;
                }
                File.Move(oldFilePath, newFilePath);
                renamedFiles.Add((oldFilePath, newFilePath));
            }
        }
        catch (Exception ex)
        {
            // The migration is already on the server, but the library migration state was not bumped, so the
            // remaining renames are going to be retried automatically on the next sync.
            return ("The server registered the rename, but some files could not be renamed locally:\n" + ex.Message, skippedCopies);
        }

        // Update the local database entry (the server already renamed its copy of the row), plus any queued
        // "/sync/new-song" uploads of the affected song, so a retried upload creates the row under the new
        // name instead of resurrecting the old one.
        try
        {
            using var dbContext = dbWrapper.GetContext();
            var songIdsToRename = new[] { row.SongId };
            var rowsToRename = dbContext.DumpUpvotedSongs().Where(x => x.SongId == row.SongId).ToArray();
            foreach (var rowToRename in rowsToRename)
            {
                if (dbContext.DumpUpvotedSongs().Any(x => x.SongId != rowToRename.SongId && x.Name == newName && x.Artist == rowToRename.Artist && x.Album == rowToRename.Album))
                {
                    // Target name already taken by a different entry, roll the file renames back.
                    RollbackFileRenames(renamedFiles);
                    return ("A song with that name already exists!", skippedCopies);
                }
                rowToRename.Name = newName;
            }
            dbContext.RenameQueuedSongUploads(songIdsToRename, newName);
            dbContext.SaveChanges();
        }
        catch (Exception ex)
        {
            RollbackFileRenames(renamedFiles);
            return ("Could not update the local database:\n" + ex.Message, skippedCopies);
        }

        // Update the in-memory available songs, play history and choosing list (the files moved)
        songPlaybackService.RenameSongFiles(renamedFiles);

        // Remember the migration state so it is not applied again on the next sync. The migration response
        // carries the account user id, which is recorded in the library config file as the library owner.
        if (Config.Data.SongLibraryPath != null)
            syncService.WriteSongLibraryMigrationState(Config.Data.SongLibraryPath, createdMigration.UserId, createdMigration.MigrationNumber);

        return (null, skippedCopies);
    }

    /// <summary>
    /// Deletes one song entry (the per-entry flow behind the single delete and the bulk delete menu
    /// entries): posts the delete migration (the commit point on the server), deletes the matching file
    /// copies, removes the entry (with history and queued requests) from the local database and the
    /// in-memory song lists, and bumps the library migration state. Returns null on success, otherwise an
    /// error message. skippedFiles counts same-named files that were left alone because their
    /// album/artist metadata does not match the entry.
    /// </summary>
    async Task<(string? Error, int SkippedFiles)> DeleteSongEntryAsync(UpvotedSong row)
    {
        var syncService = ServiceContainer.GetService<SongSyncService>();
        string songName = row.Name;

        // Only delete files whose tags match this entry (a file with the same name but different
        // album/artist tags is a different song). Entries without album/artist metadata (legacy entries)
        // can only be identified by their file name.
        var filesToDelete = new List<string>();
        int skippedFiles = 0;
        var candidates = Config.Data.SongLibraryPath != null
            ? SongSyncService.FindSongFilesByName(Config.Data.SongLibraryPath, songName)
            : new List<string>();
        if (string.IsNullOrWhiteSpace(row.Artist) && string.IsNullOrWhiteSpace(row.Album))
        {
            filesToDelete.AddRange(candidates);
        }
        else
        {
            foreach (string candidate in candidates)
            {
                if (SongSyncService.SongFileMatchesEntry(candidate, row))
                    filesToDelete.Add(candidate);
                else
                    skippedFiles++;
            }
        }

        // Commit point: the migration POST on the server. The server assigns the migration number and
        // deletes the entry with the given SongId. If this fails, abort without changing anything locally,
        // since migrations should only be done with a working server connection.
        var createdMigration = await Task.Run(() =>
            syncService.PostSongLibraryMigration(new SongLibraryMigration(songName, "", SongLibraryMigrationType.Delete)
            {
                SongId = row.SongId
            }));

        if (createdMigration == null)
            return ("The sync server did not accept the deletion.\n\n" + syncService.State +
                "\n\n(Songs can only be deleted while the connection to the sync server is up and their entry was synced)", skippedFiles);

        // Delete every copy of the file in the song library (there can be copies in multiple subfolders).
        // If a copy is already gone (e.g. another client sharing the library deleted it), that counts as
        // done. Only if all deletions went through is the migration state bumped, so a failed deletion
        // is going to be retried automatically on the next sync.
        foreach (string songFilePath in filesToDelete)
        {
            try
            {
                File.Delete(songFilePath);
            }
            catch (Exception ex)
            {
                if (!File.Exists(songFilePath))
                    continue; // Another client already deleted this copy

                // The migration is already on the server, but the library migration state was not
                // bumped, so this deletion is going to be retried automatically on the next sync.
                return ("The server registered the deletion, but the file could not be deleted locally:\n" + ex.Message, skippedFiles);
            }
        }

        // Remove the local database entry (the server already deleted its copy of the row), plus its
        // history entries and queued unsynced requests that can never succeed meaningfully anymore.
        try
        {
            using var dbContext = dbWrapper.GetContext();
            dbContext.RemoveUpvotedSongEntry(row.SongId);
        }
        catch (Exception ex)
        {
            return ("The files were deleted, but the local database could not be updated:\n" + ex.Message, skippedFiles);
        }

        // Update the in-memory available songs, play history and choosing list (the files are gone)
        songPlaybackService.RemoveSongsByIds([row.SongId]);

        // Remember the migration state so it is not applied again on the next sync. The migration response
        // carries the account user id, which is recorded in the library config file as the library owner.
        if (Config.Data.SongLibraryPath != null)
            syncService.WriteSongLibraryMigrationState(Config.Data.SongLibraryPath, createdMigration.UserId, createdMigration.MigrationNumber);

        return (null, skippedFiles);
    }
}
