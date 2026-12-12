using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PAPERLEAP.Domain;
using PAPERLEAP.Library;
using PAPERLEAP.Online;

namespace PAPERLEAP;

public partial class MainWindow
{
    private LibraryItemViewModel[] _allFolderItems = [];
    private LibraryItemViewModel? _folderResumeItem;
    private bool _suppressLibraryFilter;

    private sealed record BreadcrumbSegment(string Name, string? FullPath, bool IsFirst, bool IsCurrent);

    private void LibraryCard_Preview(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement card) return;
        var cover = card.DataContext switch
        {
            LibraryItemViewModel local => local.Cover1,
            RecentReadingItem recent => recent.Cover,
            OnlineShelfItem shelf => shelf.Cover,
            _ => null
        };
        _ = Backdrop.PreviewAsync(card, cover);
    }

    private void UpdateNavigationChrome()
    {
        var activeStyle = TryFindResource("NavTabActiveButton") as Style;
        var normalStyle = TryFindResource("ToolbarButton") as Style;

        var inOnline = OnlineSurface.Visibility == Visibility.Visible;
        var inLibrary = LibrarySurface.Visibility == Visibility.Visible;
        var inReader = ReaderSurface.Visibility == Visibility.Visible;

        LibraryButton.Style = inLibrary ? activeStyle : normalStyle;
        OnlineNavButton.Style = inOnline ? activeStyle : normalStyle;
        ResumeReadingButton.Visibility = !inReader && _viewModel.HasDocument
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateBreadcrumbs(string? folderPath)
    {
        if (folderPath is null)
        {
            LibraryBreadcrumbs.ItemsSource = null;
            LibraryBreadcrumbs.Visibility = Visibility.Collapsed;
            LibraryPath.Visibility = Visibility.Visible;
            return;
        }

        var full = Path.GetFullPath(folderPath);
        var root = _libraryRoots
            .Where(candidate => IsInsideOrEqual(full, candidate))
            .OrderByDescending(candidate => candidate.Length)
            .FirstOrDefault();

        var segments = new List<BreadcrumbSegment>
        {
            new("书库首页", null, IsFirst: true, IsCurrent: false)
        };

        if (root is not null)
        {
            var fullRoot = Path.GetFullPath(root);
            var rootName = new DirectoryInfo(fullRoot).Name;
            var relative = Path.GetRelativePath(fullRoot, full);
            if (relative == ".")
            {
                segments.Add(new(rootName, fullRoot, IsFirst: false, IsCurrent: true));
            }
            else
            {
                segments.Add(new(rootName, fullRoot, IsFirst: false, IsCurrent: false));
                var parts = relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                    StringSplitOptions.RemoveEmptyEntries);
                var running = fullRoot;
                for (var i = 0; i < parts.Length; i++)
                {
                    running = Path.Combine(running, parts[i]);
                    segments.Add(new(parts[i], running, IsFirst: false, IsCurrent: i == parts.Length - 1));
                }
            }
        }
        else
        {
            segments.Add(new(new DirectoryInfo(full).Name, full, IsFirst: false, IsCurrent: true));
        }

        LibraryBreadcrumbs.ItemsSource = segments;
        LibraryBreadcrumbs.Visibility = Visibility.Visible;
        LibraryPath.Visibility = Visibility.Collapsed;
    }

    private async void Breadcrumb_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: BreadcrumbSegment segment } || segment.IsCurrent) return;
        if (segment.FullPath is null)
        {
            await ShowLibraryRootAsync();
        }
        else
        {
            await ShowFolderAsync(segment.FullPath);
        }
    }

    private void ResetFolderToolbarForRoot()
    {
        _allFolderItems = [];
        _folderResumeItem = null;
        LibraryToolsBar.Visibility = Visibility.Collapsed;
        FolderResumeBanner.Visibility = Visibility.Collapsed;
        FolderFilterEmptyState.Visibility = Visibility.Collapsed;
        _suppressLibraryFilter = true;
        try
        {
            LibraryFilterBox.Clear();
            LibraryFilterClearButton.Visibility = Visibility.Collapsed;
            LibrarySortCombo.SelectedIndex = 0;
        }
        finally
        {
            _suppressLibraryFilter = false;
        }
    }

    private void ConfigureFolderToolbar(LibraryItemViewModel[] items, LibraryItemViewModel? resumeItem)
    {
        _allFolderItems = items;
        _folderResumeItem = resumeItem;
        LibraryToolsBar.Visibility = items.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        FolderFilterEmptyState.Visibility = Visibility.Collapsed;

        _suppressLibraryFilter = true;
        try
        {
            LibraryFilterBox.Clear();
            LibraryFilterClearButton.Visibility = Visibility.Collapsed;
            LibrarySortCombo.SelectedIndex = 0;
        }
        finally
        {
            _suppressLibraryFilter = false;
        }

        UpdateFolderResumeBanner();
    }

    private void UpdateFolderResumeBanner()
    {
        if (_currentLibraryPath is not null && _folderResumeItem is { Progress: not null } resume)
        {
            FolderResumeText.Text = $"上次读到：《{resume.Name}》 · {resume.ProgressLabel}";
            FolderResumeBanner.Visibility = Visibility.Visible;
        }
        else
        {
            FolderResumeBanner.Visibility = Visibility.Collapsed;
        }
    }

    private async void FolderResumeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_folderResumeItem is null) return;
        IReadOnlyList<string>? queue = _allFolderItems.Length > 0
            ? _allFolderItems.Where(entry => entry.IsBook).Select(entry => entry.FullPath).ToArray()
            : null;
        await OpenFileAsync(_folderResumeItem.FullPath, queue);
    }

    private void LibraryFilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressLibraryFilter || _currentLibraryPath is null) return;
        LibraryFilterClearButton.Visibility = string.IsNullOrEmpty(LibraryFilterBox.Text)
            ? Visibility.Collapsed
            : Visibility.Visible;
        ApplyLibraryFilterAndSort();
    }

    private void LibraryFilterBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (!string.IsNullOrEmpty(LibraryFilterBox.Text))
            {
                LibraryFilterBox.Clear();
            }
            else
            {
                Keyboard.ClearFocus();
            }
        }
    }

    private void LibrarySortCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressLibraryFilter || _currentLibraryPath is null) return;
        ApplyLibraryFilterAndSort();
    }

    private void LibraryFilterClear_Click(object sender, RoutedEventArgs e)
    {
        _suppressLibraryFilter = true;
        try
        {
            LibraryFilterBox.Clear();
            LibraryFilterClearButton.Visibility = Visibility.Collapsed;
            LibrarySortCombo.SelectedIndex = 0;
        }
        finally
        {
            _suppressLibraryFilter = false;
        }
        ApplyLibraryFilterAndSort();
    }

    internal LibraryItemViewModel[] FilterAndSortLibraryItems(
        LibraryItemViewModel[] source,
        string query,
        int sortIndex)
    {
        IEnumerable<LibraryItemViewModel> items = source;
        var trimmed = query.Trim();
        if (trimmed.Length > 0)
        {
            items = items.Where(item =>
                item.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                item.TypeLabel.Contains(trimmed, StringComparison.OrdinalIgnoreCase));
        }

        if (sortIndex == 3)
        {
            // Unread books only (keep folders hidden when explicitly filtering unread books)
            items = items.Where(item => item.IsBook && item.Progress is null);
        }

        items = sortIndex switch
        {
            1 => items
                .OrderByDescending(item => item.Progress?.UpdatedAt ?? DateTimeOffset.MinValue)
                .ThenBy(item => item.IsFolder ? 0 : 1)
                .ThenBy(item => item.Name, NaturalStringComparer.Instance),
            2 => items
                .OrderBy(item => item.IsFolder ? 0 : 1)
                .ThenByDescending(item => item.Name, NaturalStringComparer.Instance),
            _ => items
        };

        return items.ToArray();
    }

    private void ApplyLibraryFilterAndSort()
    {
        if (_currentLibraryPath is null) return;
        var filtered = FilterAndSortLibraryItems(_allFolderItems, LibraryFilterBox.Text, LibrarySortCombo.SelectedIndex);
        _currentLibraryItems = filtered;
        FolderLibraryList.ItemsSource = filtered;
        FolderFilterEmptyState.Visibility = _allFolderItems.Length > 0 && filtered.Length == 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        var folderCount = filtered.Count(item => item.IsFolder);
        var bookCount = filtered.Length - folderCount;
        var summary = string.Join(" · ", new string?[]
        {
            folderCount > 0 ? $"{folderCount} 个文件夹" : null,
            bookCount > 0 ? $"{bookCount} 本书" : null
        }.Where(part => part is not null));
        LibraryMeta.Text = filtered.Length == _allFolderItems.Length
            ? summary
            : $"已筛选 {filtered.Length} / {_allFolderItems.Length}";
        LibraryMetaBorder.Visibility = _allFolderItems.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        GetActiveLibraryScrollViewer().ScrollToTop();
    }

    private void UpdateShelfMessageBanner()
    {
        ShelfMessageBanner.Visibility =
            !string.IsNullOrWhiteSpace(ShelfMessage.Text) || ShelfUndoButton.Visibility == Visibility.Visible
                ? Visibility.Visible
                : Visibility.Collapsed;
    }

    // ================= 右键上下文菜单 =================

    private void LibraryItem_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not Button { DataContext: LibraryItemViewModel item, ContextMenu: { } menu }) return;
        menu.Items.Clear();

        if (item.IsFolder)
        {
            menu.Items.Add(CreateMenuItem("打开文件夹", async () => await ShowFolderAsync(item.FullPath)));
            menu.Items.Add(CreateMenuItem("在文件资源管理器中打开", () => RevealInExplorer(item.FullPath, isDirectory: true)));
            if (item.IsRoot)
            {
                menu.Items.Add(new Separator());
                menu.Items.Add(CreateMenuItem("从书库列表移除", async () => await RemoveLibraryRootAsync(item.FullPath)));
            }
            return;
        }

        IReadOnlyList<string>? queue = _allFolderItems.Length > 0
            ? _allFolderItems.Where(entry => entry.IsBook).Select(entry => entry.FullPath).ToArray()
            : null;

        menu.Items.Add(CreateMenuItem(item.HasProgress ? "继续阅读" : "打开阅读",
            async () => await OpenFileAsync(item.FullPath, queue)));
        if (item.HasProgress)
        {
            menu.Items.Add(CreateMenuItem("从第 1 页重新阅读",
                async () => await OpenFileAsync(item.FullPath, queue, initialPage: 0)));
            menu.Items.Add(CreateMenuItem("清除阅读进度", async () =>
            {
                if (_readingHistory.Remove(item.FullPath))
                {
                    await SaveLocalHistoryAsync();
                    item.Progress = null;
                    item.IsLastRead = false;
                    if (ReferenceEquals(_folderResumeItem, item))
                    {
                        _folderResumeItem = _allFolderItems
                            .Where(entry => entry.IsBook && entry.Progress is not null)
                            .OrderByDescending(entry => entry.Progress!.UpdatedAt)
                            .FirstOrDefault();
                        if (_folderResumeItem is not null) _folderResumeItem.IsLastRead = true;
                        UpdateFolderResumeBanner();
                    }
                    ShowToast($"已清除《{item.Name}》的阅读进度", 1400);
                }
            }));
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(CreateMenuItem("在文件资源管理器中显示",
            () => RevealInExplorer(item.FullPath, isDirectory: Directory.Exists(item.FullPath))));
    }

    private void RecentItem_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not Button { DataContext: RecentReadingItem item, ContextMenu: { } menu }) return;
        menu.Items.Clear();

        menu.Items.Add(CreateMenuItem("继续阅读", async () =>
        {
            if (item.OnlineEntry is { } entry) await ReadShelfItemAsync(new OnlineShelfItem(entry));
            else if (item.LocalProgress is { } local) await OpenFileAsync(local.Path, initialPage: local.PageIndex);
        }));

        if (item.LocalProgress is { } localProgress)
        {
            menu.Items.Add(CreateMenuItem("从第 1 页重新阅读",
                async () => await OpenFileAsync(localProgress.Path, initialPage: 0)));
            menu.Items.Add(CreateMenuItem("在文件资源管理器中显示",
                () => RevealInExplorer(localProgress.Path, isDirectory: Directory.Exists(localProgress.Path))));
            menu.Items.Add(new Separator());
            menu.Items.Add(CreateMenuItem("从继续阅读中移除", async () =>
            {
                if (_readingHistory.Remove(localProgress.Path))
                {
                    await SaveLocalHistoryAsync();
                    await RefreshShelfAsync();
                    ShowToast($"已从继续阅读移除《{item.Title}》", 1400);
                }
            }));
        }
        else if (item.OnlineEntry is { } onlineEntry)
        {
            menu.Items.Add(CreateMenuItem("选择章节", () =>
            {
                var shelfItem = new OnlineShelfItem(onlineEntry);
                ShelfChapters_Click(new Button { DataContext = shelfItem }, new RoutedEventArgs());
            }));
        }
    }

    private void ShelfItem_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: OnlineShelfItem item, ContextMenu: { } menu }) return;
        menu.Items.Clear();

        menu.Items.Add(CreateMenuItem(item.ReadLabel, async () => await ReadShelfItemAsync(item)));
        menu.Items.Add(CreateMenuItem("选择章节", () =>
            ShelfChapters_Click(new Button { DataContext = item }, new RoutedEventArgs())));
        if (item.Entry.IsOnShelf)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(CreateMenuItem("移出在线书架", () =>
                ShelfRemove_Click(new Button { DataContext = item }, new RoutedEventArgs())));
        }
    }

    private async Task RemoveLibraryRootAsync(string rootPath)
    {
        var full = Path.GetFullPath(rootPath);
        var root = _libraryRoots.FirstOrDefault(path =>
            string.Equals(Path.GetFullPath(path), full, StringComparison.OrdinalIgnoreCase));
        if (root is null) return;
        var answer = MessageBox.Show(this,
            $"从书库列表移除“{new DirectoryInfo(root).Name}”？\n不会删除磁盘上的任何文件。",
            "移除书库", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        _libraryRoots.RemoveAll(path => string.Equals(path, root, StringComparison.OrdinalIgnoreCase));
        _libraryService.SaveRoots(_libraryRoots);
        ShowToast($"已移除书库“{new DirectoryInfo(root).Name}”", 1500);
        await ShowLibraryRootAsync();
    }

    private static MenuItem CreateMenuItem(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    private static MenuItem CreateMenuItem(string header, Func<Task> action)
    {
        var item = new MenuItem { Header = header };
        item.Click += async (_, _) => await action();
        return item;
    }

    private static void RevealInExplorer(string path, bool isDirectory)
    {
        try
        {
            if (isDirectory && Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            }
            else if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
        }
        catch (Exception) { }
    }
}
