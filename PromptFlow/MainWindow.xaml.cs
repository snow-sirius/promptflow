using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows.Interop;
using Forms = System.Windows.Forms;
using PromptFlow.Controls;
using PromptFlow.Models;
using PromptFlow.Services;
using System.IO;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Text;
using WpfButton = System.Windows.Controls.Button;
using WpfListBox = System.Windows.Controls.ListBox;
using WpfDragEventArgs = System.Windows.DragEventArgs;
using WpfGiveFeedbackEventHandler = System.Windows.GiveFeedbackEventHandler;
using WpfMessageBox = System.Windows.MessageBox;
using WpfPoint = System.Windows.Point;

namespace PromptFlow;

public partial class MainWindow : Window
{
    public static readonly DependencyProperty ThumbnailsProperty = DependencyProperty.Register(
        nameof(Thumbnails), typeof(ThumbnailService), typeof(MainWindow));
    public ThumbnailService Thumbnails
    {
        get => (ThumbnailService)GetValue(ThumbnailsProperty);
        private set => SetValue(ThumbnailsProperty, value);
    }

    private readonly SettingsService _settings = new();
    private StorageRepository _repository;
    private ClipboardMonitor? _monitor;
    private NativeHotkeyService? _hotkey;
    private TrayService? _tray;
    private readonly ActionBarWindow _actionBar;
    private readonly ObservableCollection<ClipboardItem> _items = new();
    private readonly ObservableCollection<ClipboardItem> _favoriteItems = new();
    private readonly ObservableCollection<Folder> _folders = new();
    private bool _favoritesMode;
    private bool _directFolderMode;
    private bool _suppressFolderSelection;
    private bool _contextMenuOpen;
    private ContextMenu? _activeContextMenu;
    private long _selectedFolder;
    private WpfPoint _dragStart;
    private IntPtr _targetWindow;
    private IntPtr _targetFocusWindow;
    private long _draggedFolder;
    private bool _suppressNextItemClick;
    private bool _suppressNextFolderClick;
    private bool _pasteInProgress;
    private bool _loadingMoreItems;
    private int _pageGeneration;
    private bool _restoringPageAnchor;
    private bool _captureRefreshPending;
    private bool _closed;
    private string? _pageError;
    private sealed record ViewAnchor(long ItemId, double Top);
    private bool _itemPageLoaded;
    private bool _hasMoreItems;
    private DateTime? _historyBeforeTime;
    private long? _historyBeforeId;
    private int? _folderBeforeSortOrder;
    private long? _folderBeforeItemId;
    private const int ItemPageSize = 10;
    private Border? _dragHighlight;
    private System.Windows.Controls.Primitives.Popup? _dragPreviewPopup;
    private System.Windows.Controls.Primitives.Popup? _hoverPreviewPopup;
    private TranslationPreview? _hoverPreviewView;
    private DispatcherTimer? _hoverPreviewTimer;
    private ClipboardItem? _hoverPreviewItem;
    private IntPtr _outsideMouseHook;
    private LowLevelMouseProc? _outsideMouseProc;
    private long _outsideClickEnabledAt;

    public MainWindow()
    {
        InitializeComponent();
        _actionBar = new ActionBarWindow(this);
        _actionBar.SourceInitialized += (_, _) => ConfigureAsNonActivatingWindow(_actionBar);
        _repository = new StorageRepository(_settings.Current.DataDirectory);
        Thumbnails = new ThumbnailService(_repository, 128, 128);
        ItemList.ItemsSource = _items; FavoriteItemList.ItemsSource = _favoriteItems; FolderList.ItemsSource = _folders;
        SourceInitialized += (_, _) => InitializeNativeServices();
        PreviewMouseRightButtonDown += MainWindow_PreviewMouseRightButtonDown;
        ItemList.PreviewMouseLeftButtonDown += (_, e) => _dragStart = e.GetPosition(ItemList);
        ItemList.PreviewMouseMove += ItemList_PreviewMouseMove;
        FavoriteItemList.PreviewMouseLeftButtonDown += (_, e) => _dragStart = e.GetPosition(FavoriteItemList);
        FavoriteItemList.PreviewMouseMove += FavoriteItemList_PreviewMouseMove;
        FolderList.PreviewMouseLeftButtonDown += (_, e) => _dragStart = e.GetPosition(FolderList);
        FolderList.PreviewMouseMove += FolderList_PreviewMouseMove;
    }

    private void InitializeNativeServices()
    {
        ConfigureAsNonActivatingWindow(this);
        _outsideMouseProc = OutsideMouseCallback;
        _outsideMouseHook = SetWindowsHookEx(WhMouseLl, _outsideMouseProc, GetModuleHandle(null), 0);
        StartMonitor();
        _hotkey = new NativeHotkeyService(this); _hotkey.Triggered += (_, _) => Dispatcher.Invoke(TogglePopup); _hotkey.RegistrationFailed += (_, text) => StatusText.Text = text; _hotkey.Register(_settings.Current.Hotkey);
        _tray = new TrayService { MonitorEnabled = _settings.Current.MonitorEnabled }; _tray.OpenRequested += (_, _) => ShowPopup(); _tray.SettingsRequested += (_, _) => ShowSettings(); _tray.ToggleMonitorRequested += (_, _) => ToggleMonitor(); _tray.ExitRequested += (_, _) => System.Windows.Application.Current.Shutdown();
    }

    private void StartMonitor()
    {
        _monitor = new ClipboardMonitor(_repository, _settings);
        _monitor.ItemCaptured += (_, _) => Dispatcher.BeginInvoke(new Action(OnClipboardCaptured));
        _monitor.Notice += (_, text) => { AppLog.Warn(text); StatusText.Text = text; };
    }

    private void Window_Loaded(object sender, RoutedEventArgs e) { RefreshItems(); LoadSettingsFields(); if (Environment.GetCommandLineArgs().Contains("--background")) Hide(); else ShowPopup(); }
    private void TogglePopup() { if (IsVisible || _actionBar.IsVisible) HideMenus(); else ShowPopup(); }
    public void ShowPopup()
    {
        if (_captureRefreshPending && !IsVisible) RefreshItems();
        RememberTargetWindow();
        var cursor = Forms.Cursor.Position;
        var work = Forms.Screen.FromPoint(cursor).WorkingArea;
        var fromDevice = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice;
        var scaleX = fromDevice?.M11 ?? 1d;
        var scaleY = fromDevice?.M22 ?? 1d;
        var point = new WpfPoint(cursor.X * scaleX, cursor.Y * scaleY);
        var workLeft = work.Left * scaleX;
        var workTop = work.Top * scaleY;
        var workRight = work.Right * scaleX;
        var workBottom = work.Bottom * scaleY;
        var left = point.X + 16 * scaleX;
        if (left + Width > workRight - 8 * scaleX) left = point.X - Width - 16 * scaleX;
        left = Math.Min(Math.Max(left, workLeft + 8 * scaleX), workRight - Width - 8 * scaleX);

        var barHeight = _actionBar.Height;
        var barTop = point.Y - barHeight * 0.68;
        barTop = Math.Min(Math.Max(barTop, workTop + 8 * scaleY), workBottom - barHeight - 8 * scaleY);
        var menuTop = barTop - Height - 10 * scaleY;
        if (menuTop < workTop + 8 * scaleY)
            menuTop = Math.Min(barTop + barHeight + 10 * scaleY, workBottom - Height - 8 * scaleY);

        Left = left;
        Top = menuTop;
        _actionBar.Left = left;
        _actionBar.Top = barTop;
        Show();
        _actionBar.Show();
        KeepWindowNonActivating(this);
        KeepWindowNonActivating(_actionBar);
        // Starting from a taskbar/tray click can leave one mouse message in the
        // low-level hook queue. Do not mistake that initiating click for an
        // outside click and immediately dismiss the menus.
        _outsideClickEnabledAt = Environment.TickCount64 + 350;
    }
    // The popup windows deliberately use WS_EX_NOACTIVATE so the editor keeps
    // focus. Their Deactivated event therefore fires during normal display and
    // cannot be used as an outside-click signal; OutsideMouseCallback owns that
    // responsibility instead.
    internal void HandleMenuDeactivated() { }
    private void HideMenus()
    {
        _hoverPreviewItem = null;
        _hoverPreviewTimer?.Stop();
        CloseHoverPreview();
        _activeContextMenu?.SetCurrentValue(ContextMenu.IsOpenProperty, false);
        _activeContextMenu = null;
        _contextMenuOpen = false;
        Hide();
        _actionBar.Hide();
    }

    private void OpenContextMenu(ContextMenu menu)
    {
        _activeContextMenu?.SetCurrentValue(ContextMenu.IsOpenProperty, false);
        _activeContextMenu = menu;
        _contextMenuOpen = true;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeContextMenu, menu))
            {
                _activeContextMenu = null;
                _contextMenuOpen = false;
            }
        };
        menu.IsOpen = true;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => HideMenus();
    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) { if (e.LeftButton == MouseButtonState.Pressed) DragMove(); }

    private void RememberTargetWindow()
    {
        var foreground = GetForegroundWindow();
        var own = new WindowInteropHelper(this).Handle;
        var bar = new WindowInteropHelper(_actionBar).Handle;
        if (foreground != IntPtr.Zero && foreground != own && foreground != bar)
        {
            _targetWindow = foreground;
            _targetFocusWindow = GetFocusedControl(foreground);
            AppLog.Info($"Remembered paste target. {DescribeWindow(_targetWindow)}; Focus=0x{_targetFocusWindow.ToInt64():X}");
        }
    }

    /// <summary>
    /// Puts the entry on the clipboard and sends Ctrl+V to the remembered target.
    /// <paramref name="fileExtension"/> switches the payload from text to a file with that
    /// extension: chat inputs reject very long text but take the same content as an attachment.
    /// </summary>
    private async void PasteToTarget(ClipboardItem item, bool plainText, string? fileExtension = null)
    {
        if (_pasteInProgress) return;
        _pasteInProgress = true;
        var requestedTarget = _targetWindow;
        var requestedFocus = _targetFocusWindow;
        try
        {
            // List rows are lightweight summaries. Fetch the payload only when the
            // user actually asks to paste it.
            var payload = await LoadPayloadAsync(item);
            if (payload is null)
            {
                StatusText.Text = "该词条已不存在，请刷新后重试";
                return;
            }
            item = payload;

            // A recent-folder click is handled by the non-activating action bar.
            // Re-read the foreground target when the cached handle is stale so
            // that opening a folder from the shortcut bar still pastes into the
            // editor that was active before the popup appeared.
            var own = new WindowInteropHelper(this).Handle;
            var bar = new WindowInteropHelper(_actionBar).Handle;
            if (_targetWindow == IntPtr.Zero || !IsWindow(_targetWindow) || _targetWindow == own || _targetWindow == bar)
                RememberTargetWindow();

            string? exportPath = null;
            ClipboardWriteOutcome write;
            if (fileExtension is null)
            {
                write = await ClipboardWriter.WriteAsync(item, plainText, TimeSpan.FromMilliseconds(2000));
            }
            else
            {
                // The target reads the file, not the text, so the body has to reach disk first.
                var text = item.TextContent ?? item.DisplayText;
                var hint = string.IsNullOrWhiteSpace(item.DisplayText) ? text : item.DisplayText;
                exportPath = await Task.Run(() => ClipboardFileExport.Export(text, fileExtension, hint));
                write = await ClipboardWriter.WriteFileDropAsync([exportPath], TimeSpan.FromMilliseconds(2000));
                AppLog.Info($"Exported entry text as a paste file. ItemId={item.Id}; Path={exportPath}");
            }
            if (!write.Success)
            {
                AppLog.Warn($"Paste command stopped because clipboard write failed. ItemId={item.Id}; Attempts={write.Attempts}; Error={write.Error}; Holder={ClipboardWriter.DescribeClipboardHolder()}");
                StatusText.Text = "当前剪贴板被远控软件等占用，请右键复制词条后手动粘贴";
                return;
            }

            var target = requestedTarget != IntPtr.Zero && IsWindow(requestedTarget) ? requestedTarget : _targetWindow;
            var focus = target == requestedTarget ? requestedFocus : _targetFocusWindow;
            HideMenus();
            AppLog.Info($"Starting paste delivery. ItemId={item.Id}; {DescribeWindow(target)}; Focus=0x{_targetFocusWindow.ToInt64():X}");
            if (target == IntPtr.Zero || !await PasteAsync(target, focus))
            {
                AppLog.Warn($"Paste keystroke was not delivered. ItemId={item.Id}; Target=0x{target.ToInt64():X}");
                StatusText.Text = "粘贴未送达：请确认目标窗口未以管理员权限运行";
            }
            else if (exportPath is not null)
            {
                StatusText.Text = $"已作为文件粘贴：{Path.GetFileName(exportPath)}";
            }
        }
        catch (Exception ex)
        {
            AppLog.Error($"Paste command failed. ItemId={item.Id}", ex);
            StatusText.Text = $"粘贴失败：{ex.Message}";
        }
        finally { _pasteInProgress = false; }
    }

    private async Task<ClipboardItem?> LoadPayloadAsync(ClipboardItem item)
    {
        if (item.ImagePng is not null || item.HtmlContent is not null || item.RtfContent is not null || item.TextContent is not null)
            return item;
        var repository = _repository;
        var full = await Task.Run(() => repository.GetItem(item.Id));
        return full is null || !ReferenceEquals(repository, _repository) ? null : full;
    }

    /// <summary>
    /// Copies an item back to the system clipboard without injecting Ctrl+V, so the
    /// user can paste manually. The writer publishes every format in one clipboard
    /// session and retries transient contention (remote-control clipboard sync), so a
    /// right-click copy is a dependable fallback when automatic paste is blocked.
    /// </summary>
    private async void CopyItemToClipboard(ClipboardItem item)
    {
        if (_pasteInProgress) return;
        _pasteInProgress = true;
        try
        {
            var payload = await LoadPayloadAsync(item);
            if (payload is null)
            {
                StatusText.Text = "该词条已不存在，请刷新后重试";
                return;
            }

            StatusText.Text = "正在复制…";
            var write = await ClipboardWriter.WriteAsync(payload, plainText: false, TimeSpan.FromMilliseconds(4000));
            if (write.Success)
            {
                AppLog.Info($"Copied item to clipboard. ItemId={payload.Id}; Attempts={write.Attempts}");
                StatusText.Text = "已复制，切换到目标窗口后 Ctrl+V 粘贴";
                return;
            }

            AppLog.Warn($"Copy to clipboard gave up. ItemId={payload.Id}; Attempts={write.Attempts}; Error={write.Error}; Holder={ClipboardWriter.DescribeClipboardHolder()}");
            StatusText.Text = "复制失败：剪贴板被其他程序占用，请稍后重试";
        }
        catch (Exception ex)
        {
            AppLog.Error($"Copy command failed. ItemId={item.Id}", ex);
            StatusText.Text = $"复制失败：{ex.Message}";
        }
        finally { _pasteInProgress = false; }
    }

    private static async Task<bool> PasteAsync(IntPtr target, IntPtr targetFocus)
    {
        AppLog.Info($"Paste delivery waiting for target. {DescribeWindow(target)}");
        await Task.Delay(80);
        if (!FocusTargetWindow(target, targetFocus))
        {
            AppLog.Warn($"Paste delivery stopped because target could not be focused. {DescribeWindow(target)}");
            return false;
        }
        await Task.Delay(35);
        var sent = SendPasteKeystroke();
        AppLog.Info($"Paste delivery completed. Sent={sent}; Foreground={DescribeWindow(GetForegroundWindow())}");
        return sent;
    }

    private void OnClipboardCaptured()
    {
        if (_closed) return;
        var viewer = FindVisualChild<ScrollViewer>(ItemList);
        // Do not discard loaded pages (or move a folder/browser) for an unrelated capture.
        if (IsVisible && (_favoritesMode || _directFolderMode || _loadingMoreItems ||
            (viewer is not null && viewer.ScrollableHeight - viewer.VerticalOffset > 2)))
        {
            _captureRefreshPending = true;
            StatusText.Text = "有新记录 · 当前浏览位置已保留";
            return;
        }
        RefreshItems();
    }

    private async void RefreshItems()
    {
        if (_closed) return;
        var generation = ++_pageGeneration;
        var repository = _repository;
        _captureRefreshPending = false;
        _pageError = null;
        _restoringPageAnchor = false;
        _hoverPreviewItem = null;
        _hoverPreviewTimer?.Stop();
        CloseHoverPreview();
        _items.Clear();
        _favoriteItems.Clear();
        _historyBeforeTime = null;
        _historyBeforeId = null;
        _folderBeforeSortOrder = null;
        _folderBeforeItemId = null;
        _hasMoreItems = false;
        _itemPageLoaded = false;
        _loadingMoreItems = false;

        HistoryContent.Visibility = _favoritesMode ? Visibility.Collapsed : Visibility.Visible;
        FavoritesContent.Visibility = _favoritesMode ? Visibility.Visible : Visibility.Collapsed;
        _loadingMoreItems = true;
        UpdatePagingStrip();
        try
        {
            var folders = await Task.Run(repository.GetFolders);
            if (generation != _pageGeneration || _closed) return;
            _suppressFolderSelection = true;
            try
            {
                _folders.Clear();
                if (_favoritesMode) foreach (var folder in folders) _folders.Add(folder);
                if (_favoritesMode && !folders.Any(f => f.Id == _selectedFolder))
                    _selectedFolder = folders.FirstOrDefault()?.Id ?? 0;
                FolderList.SelectedItem = _folders.FirstOrDefault(f => f.Id == _selectedFolder);
            }
            finally { _suppressFolderSelection = false; }
            _actionBar.RefreshFolders(folders);
            _loadingMoreItems = false;
            if (!_favoritesMode || _selectedFolder > 0) await LoadNextItemPageAsync();
            else { _itemPageLoaded = true; UpdateItemStatus(); }
        }
        catch (Exception ex)
        {
            if (generation == _pageGeneration) SetPagingError(ex);
        }
        finally
        {
            if (generation == _pageGeneration)
            {
                _loadingMoreItems = false;
                UpdatePagingStrip();
            }
        }
    }

    private async Task LoadNextItemPageAsync()
    {
        if (_closed || _loadingMoreItems || _restoringPageAnchor || (_itemPageLoaded && !_hasMoreItems)) return;
        var generation = _pageGeneration;
        var repository = _repository;
        var folderMode = _directFolderMode || _favoritesMode;
        var folderId = _selectedFolder;
        var beforeTime = _historyBeforeTime;
        var beforeId = _historyBeforeId ?? 0;
        var beforeSort = _folderBeforeSortOrder;
        var beforeFolderId = _folderBeforeItemId ?? 0;
        var initial = !_itemPageLoaded;
        var list = _favoritesMode ? FavoriteItemList : ItemList;
        var target = _favoritesMode ? _favoriteItems : _items;
        _loadingMoreItems = true;
        _pageError = null;
        UpdatePagingStrip();
        try
        {
            var page = await Task.Run(() => folderMode
                ? repository.GetFolderPage(folderId, ItemPageSize, beforeSort, beforeFolderId)
                : repository.GetHistoryPage(ItemPageSize, beforeTime, beforeId));
            if (generation != _pageGeneration || _closed || !ReferenceEquals(repository, _repository)) return;
            // Capture NOW, not before I/O: the user may have scrolled during the query.
            var anchor = initial ? null : CaptureViewAnchor(list);
            _restoringPageAnchor = true;
            var ids = target.Select(item => item.Id).ToHashSet();
            var incoming = page.Items.Where(item => ids.Add(item.Id)).ToList();
            if (!folderMode && !initial)
            {
                for (var index = incoming.Count - 1; index >= 0; index--) target.Insert(0, incoming[index]);
            }
            else foreach (var item in incoming) target.Add(item);
            _itemPageLoaded = true;
            _hasMoreItems = page.HasMore;
            _historyBeforeTime = page.BeforeTime;
            _historyBeforeId = page.BeforeId;
            _folderBeforeSortOrder = page.BeforeSortOrder;
            _folderBeforeItemId = page.BeforeId;
            if (initial)
            {
                list.UpdateLayout();
                var viewer = FindVisualChild<ScrollViewer>(list);
                if (folderMode) viewer?.ScrollToTop();
                else viewer?.ScrollToEnd();
            }
            else if (anchor is not null) RestoreViewAnchor(list, anchor);
            // Flush queued layout/ScrollChanged while the reentrancy guard is held.
            await Dispatcher.InvokeAsync(() => list.UpdateLayout(), DispatcherPriority.Loaded);
            if (generation != _pageGeneration || _closed) return;
            if (anchor is not null) RestoreViewAnchor(list, anchor);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
            if (generation == _pageGeneration) UpdateItemStatus();
        }
        catch (Exception ex)
        {
            if (generation == _pageGeneration && !_closed) SetPagingError(ex);
        }
        finally
        {
            // An obsolete query must never unlock or hide a newer query's state.
            if (generation == _pageGeneration)
            {
                _restoringPageAnchor = false;
                _loadingMoreItems = false;
                UpdatePagingStrip();
            }
        }
    }

    private static ViewAnchor? CaptureViewAnchor(WpfListBox list)
    {
        var viewport = FindVisualChild<ScrollContentPresenter>(list);
        if (viewport is null) return null;
        ViewAnchor? first = null;
        // Inspect only realized containers, not the entire loaded history.
        var panel = FindVisualChild<VirtualizingStackPanel>(list);
        if (panel is null) return null;
        foreach (var row in panel.Children.OfType<ListBoxItem>())
        {
            if (row.DataContext is not ClipboardItem item || !row.IsVisible) continue;
            var top = row.TranslatePoint(new WpfPoint(0, 0), viewport).Y;
            if (top + row.ActualHeight <= 0 || top >= viewport.ActualHeight) continue;
            if (first is null || top < first.Top) first = new ViewAnchor(item.Id, top);
        }
        return first;
    }

    private static void RestoreViewAnchor(WpfListBox list, ViewAnchor anchor)
    {
        var item = list.Items.OfType<ClipboardItem>().FirstOrDefault(item => item.Id == anchor.ItemId);
        var viewer = FindVisualChild<ScrollViewer>(list);
        var viewport = FindVisualChild<ScrollContentPresenter>(list);
        if (item is null || viewer is null || viewport is null) return;
        list.UpdateLayout();
        if (list.ItemContainerGenerator.ContainerFromItem(item) is not ListBoxItem)
        {
            list.ScrollIntoView(item);
            list.UpdateLayout();
        }
        // Measured item position, never estimated extent delta. Repeat after layout
        // because the recycling panel may revise its virtualized extent estimate.
        for (var pass = 0; pass < 3; pass++)
        {
            if (list.ItemContainerGenerator.ContainerFromItem(item) is not ListBoxItem row) break;
            var delta = row.TranslatePoint(new WpfPoint(0, 0), viewport).Y - anchor.Top;
            if (Math.Abs(delta) < 0.25) break;
            viewer.ScrollToVerticalOffset(Math.Clamp(viewer.VerticalOffset + delta, 0, viewer.ScrollableHeight));
            list.UpdateLayout();
        }
    }

    private void SetPagingError(Exception ex)
    {
        AppLog.Error("Loading item page failed", ex);
        _pageError = "加载失败 · 点击重试";
        StatusText.Text = $"加载失败：{ex.Message}";
    }

    private void UpdatePagingStrip()
    {
        var visible = _loadingMoreItems || _pageError is not null;
        HistoryPagingStrip.Visibility = !_favoritesMode && visible ? Visibility.Visible : Visibility.Collapsed;
        HistoryPagingStrip.VerticalAlignment = _directFolderMode ? System.Windows.VerticalAlignment.Bottom : System.Windows.VerticalAlignment.Top;
        FavoritePagingStrip.Visibility = _favoritesMode && visible ? Visibility.Visible : Visibility.Collapsed;
        HistoryPagingButton.Content = FavoritePagingButton.Content = _pageError ?? "正在加载…";
        HistoryPagingButton.IsEnabled = FavoritePagingButton.IsEnabled = !_loadingMoreItems;
    }

    private async void PagingRetry_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingMoreItems) return;
        if (!_itemPageLoaded) RefreshItems();
        else await LoadNextItemPageAsync();
    }

    private void UpdateItemStatus()
    {
        var visibleCount = _favoritesMode ? _favoriteItems.Count : _items.Count;
        StatusText.Text = _captureRefreshPending ? "有新记录 · 当前浏览位置已保留" :
            _settings.Current.MonitorEnabled ? $"监听中 · {visibleCount} 条" : "已暂停监听";
    }
    private static void ScrollListToEnd(WpfListBox list, object? lastItem)
    {
        list.UpdateLayout();
        var viewer = FindVisualChild<ScrollViewer>(list);
        if (viewer is not null) viewer.ScrollToEnd();
        else if (lastItem is not null) list.ScrollIntoView(lastItem);
    }
    private void History_Click(object sender, RoutedEventArgs e) { _favoritesMode=false; _directFolderMode=false; _selectedFolder=0; RefreshItems(); }
    private void Favorites_Click(object sender, RoutedEventArgs e) { _favoritesMode=true; _directFolderMode=false; _selectedFolder=_repository.GetFolders().FirstOrDefault()?.Id ?? 0; RefreshItems(); }
    private void RecentFolder_Click(object sender, RoutedEventArgs e) { if ((sender as WpfButton)?.Tag is Folder folder) SelectRecentFromBar(folder); }
    private void FolderList_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (!_suppressFolderSelection && FolderList.SelectedItem is Folder folder) { _selectedFolder=folder.Id; _directFolderMode=false; _favoritesMode=true; _repository.MarkFolderUsed(folder.Id); RefreshItems(); } }
    private void Folder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_suppressNextFolderClick)
        {
            _suppressNextFolderClick = false;
            e.Handled = true;
            return;
        }
        if (sender is Border { DataContext: Folder folder })
        {
            SelectFolder(folder);
            e.Handled = true;
        }
    }

    private void SelectFolder(Folder folder)
    {
        _selectedFolder = folder.Id;
        _directFolderMode = false;
        _favoritesMode = true;
        _repository.MarkFolderUsed(folder.Id);
        _suppressFolderSelection = true;
        FolderList.SelectedItem = folder;
        _suppressFolderSelection = false;
        RefreshItems();
    }
    private void Favorite_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as WpfButton)?.Tag is not ClipboardItem item) return;
        var menu = new ContextMenu();
        foreach (var folder in _repository.GetFolders())
        {
            var entry = new MenuItem { Header = folder.Name, Tag = folder };
            entry.Click += (_, _) => { _repository.AddToFolder(item.Id, folder.Id); _selectedFolder = 0; RefreshItems(); };
            menu.Items.Add(entry);
        }
        if (item.IsFavorite)
        {
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            var remove = new MenuItem { Header = "取消收藏" };
            remove.Click += (_, _) => { _repository.RemoveFromAllFolders(item.Id); RefreshItems(); };
            menu.Items.Add(remove);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        var create = new MenuItem { Header = "新建收藏夹…" };
        create.Click += (_, _) =>
        {
            menu.IsOpen = false;
            var name = Prompt("新建收藏夹", string.Empty, this, false, "收藏夹名称");
            if (string.IsNullOrWhiteSpace(name)) return;
            try
            {
                var id = _repository.CreateFolder(name.Trim());
                _repository.AddToFolder(item.Id, id);
                RefreshItems();
            }
            catch (Exception ex) { ShowOperationError("创建收藏夹失败", ex); }
        };
        menu.Items.Add(create); OpenContextMenu(menu);
    }
    private void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        HideMenus();
        var name = Prompt("新建收藏夹", string.Empty, this, false, "收藏夹名称");
        if (string.IsNullOrWhiteSpace(name)) return;
        try { _repository.CreateFolder(name.Trim()); RefreshItems(); }
        catch (Exception ex) { ShowOperationError("创建收藏夹失败", ex); }
    }
    private void ClearHistory_Click(object sender, RoutedEventArgs e) { if (WpfMessageBox.Show("确定清空未收藏的历史记录？", "PromptFlow", MessageBoxButton.YesNo, MessageBoxImage.Question)==MessageBoxResult.Yes) { _repository.ClearHistory(); RefreshItems(); } }
    private void FolderList_Drop(object sender, System.Windows.DragEventArgs e)
    {
        var target = FindParent<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext as Folder;
        if (e.Data.GetData(typeof(ClipboardItem)) is ClipboardItem item && target is not null)
        {
            if (_draggedFolder > 0 && _draggedFolder != target.Id) _repository.RemoveFromFolder(item.Id, _draggedFolder);
            _repository.AddToFolder(item.Id, target.Id);
            RefreshItems();
            return;
        }
        if (e.Data.GetData(typeof(Folder)) is Folder source && target is not null && source.Id != target.Id)
        {
            var ordered = _folders.Select(f => f.Id).ToList();
            var targetIndex = ordered.IndexOf(target.Id);
            var sourceIndex = ordered.IndexOf(source.Id);
            ordered.Remove(source.Id);
            if (sourceIndex < targetIndex) targetIndex--;
            ordered.Insert(Math.Clamp(targetIndex, 0, ordered.Count), source.Id);
            _repository.ReorderFolders(ordered); RefreshItems();
        }
    }
    private void ItemList_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetData(typeof(ClipboardItem)) is not ClipboardItem item) return;
        if (_selectedFolder > 0 && FindParent<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is ClipboardItem target && target.Id != item.Id)
        {
            var ordered = _items.Select(x => x.Id).ToList();
            var targetIndex = ordered.IndexOf(target.Id);
            var sourceIndex = ordered.IndexOf(item.Id);
            ordered.Remove(item.Id);
            if (sourceIndex < targetIndex) targetIndex--;
            ordered.Insert(Math.Clamp(targetIndex, 0, ordered.Count), item.Id);
            _repository.ReorderFolderItems(_selectedFolder, ordered); RefreshItems(); return;
        }
    }
    private void FavoriteItemList_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetData(typeof(ClipboardItem)) is not ClipboardItem item || _selectedFolder <= 0) return;
        if (FindParent<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is ClipboardItem target && target.Id != item.Id)
        {
            var ordered = _favoriteItems.Select(x => x.Id).ToList();
            var targetIndex = ordered.IndexOf(target.Id);
            var sourceIndex = ordered.IndexOf(item.Id);
            ordered.Remove(item.Id);
            if (sourceIndex < targetIndex) targetIndex--;
            ordered.Insert(Math.Clamp(targetIndex, 0, ordered.Count), item.Id);
            _repository.ReorderFolderItems(_selectedFolder, ordered); RefreshItems();
        }
    }
    private void ItemList_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || (e.GetPosition(ItemList) - _dragStart).Length < 8) return;
        if (FindParent<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is ClipboardItem item)
        {
            _draggedFolder = _directFolderMode ? _selectedFolder : 0;
            RunItemDrag(ItemList, item);
            _suppressNextItemClick = true;
            _draggedFolder = 0;
        }
    }
    private void FavoriteItemList_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || (e.GetPosition(FavoriteItemList) - _dragStart).Length < 8) return;
        if (FindParent<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is ClipboardItem item)
        {
            _draggedFolder = _selectedFolder;
            RunItemDrag(FavoriteItemList, item);
            _suppressNextItemClick = true;
            _draggedFolder = 0;
        }
    }
    private void FolderList_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || (e.GetPosition(FolderList) - _dragStart).Length < 8) return;
        if (FindParent<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is Folder folder)
        {
            OpenDragPreview(folder.Name);
            WpfGiveFeedbackEventHandler feedback = (_, args) =>
            {
                UpdateDragPreview();
                args.UseDefaultCursors = false;
                Mouse.OverrideCursor = System.Windows.Input.Cursors.Arrow;
                Mouse.SetCursor(System.Windows.Input.Cursors.Arrow);
            };
            FolderList.GiveFeedback += feedback;
            Mouse.OverrideCursor = System.Windows.Input.Cursors.Arrow;
            try { DragDrop.DoDragDrop(FolderList, folder, System.Windows.DragDropEffects.Move); }
            finally
            {
                FolderList.GiveFeedback -= feedback;
                CloseDragPreview();
                ClearDragHighlight();
                Mouse.OverrideCursor = null;
            }
            _suppressNextFolderClick = true;
        }
    }

    private void RunItemDrag(WpfListBox source, ClipboardItem item)
    {
        OpenDragPreview(item.Preview);
        WpfGiveFeedbackEventHandler feedback = (_, args) =>
        {
            UpdateDragPreview();
            args.UseDefaultCursors = false;
            Mouse.OverrideCursor = System.Windows.Input.Cursors.Arrow;
            Mouse.SetCursor(System.Windows.Input.Cursors.Arrow);
        };
        source.GiveFeedback += feedback;
        Mouse.OverrideCursor = System.Windows.Input.Cursors.Arrow;
        try { DragDrop.DoDragDrop(source, item, System.Windows.DragDropEffects.Move); }
        finally
        {
            source.GiveFeedback -= feedback;
            CloseDragPreview();
            ClearDragHighlight();
            Mouse.OverrideCursor = null;
        }
    }

    private void OpenDragPreview(string text)
    {
        CloseDragPreview();
        var previewText = string.IsNullOrWhiteSpace(text) ? "剪贴板条目" : text.ReplaceLineEndings(" ");
        var content = new Border
        {
            Width = 250,
            Height = 54,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(232, 255, 255, 255)),
            BorderBrush = TryFindResource("AccentBrush") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.DeepSkyBlue,
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 0, 12, 0),
            Opacity = 0.86,
            Child = new TextBlock
            {
                Text = previewText,
                Foreground = TryFindResource("InkBrush") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Black,
                FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch,
                VerticalAlignment = System.Windows.VerticalAlignment.Center,
                TextAlignment = TextAlignment.Left
            }
        };
        _dragPreviewPopup = new System.Windows.Controls.Primitives.Popup
        {
            AllowsTransparency = true,
            // Keep the preview alive while the native drag loop moves across
            // different controls. It is explicitly closed in the drag finally
            // block, so it cannot leak after a cancelled drop.
            StaysOpen = true,
            IsHitTestVisible = false,
            Placement = System.Windows.Controls.Primitives.PlacementMode.AbsolutePoint,
            Child = content
        };
        _dragPreviewPopup.IsOpen = true;
        UpdateDragPreview();
    }

    private void UpdateDragPreview()
    {
        if (_dragPreviewPopup is null) return;
        var cursor = Forms.Cursor.Position;
        var fromDevice = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice;
        var scaleX = fromDevice?.M11 ?? 1d;
        var scaleY = fromDevice?.M22 ?? 1d;
        _dragPreviewPopup.HorizontalOffset = cursor.X * scaleX + 14;
        _dragPreviewPopup.VerticalOffset = cursor.Y * scaleY + 14;
    }

    private void CloseDragPreview()
    {
        if (_dragPreviewPopup is null) return;
        _dragPreviewPopup.IsOpen = false;
        _dragPreviewPopup.Child = null;
        _dragPreviewPopup = null;
    }

    private void List_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not WpfListBox list) return;
        var viewer = FindVisualChild<ScrollViewer>(list);
        if (viewer is null) return;
        viewer.ScrollToVerticalOffset(Math.Max(0, viewer.VerticalOffset - e.Delta / 3d));
        e.Handled = true;
        // A wheel at an already reached edge produces no ScrollChanged event.
        if (list == (_favoritesMode ? FavoriteItemList : ItemList))
            RequestPageAtEdge(viewer, e.Delta > 0 ? -1 : 1);
    }

    private void ItemList_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_loadingMoreItems || _restoringPageAnchor || !_itemPageLoaded || !_hasMoreItems || e.OriginalSource is not ScrollViewer viewer || e.VerticalChange == 0 || e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0) return;
        var historyViewer = FindVisualChild<ScrollViewer>(ItemList);
        var favoriteViewer = FindVisualChild<ScrollViewer>(FavoriteItemList);
        var isHistory = ReferenceEquals(historyViewer, viewer);
        var isFavorites = ReferenceEquals(favoriteViewer, viewer);
        if (!isHistory && !isFavorites) return;

        if (isFavorites != _favoritesMode) return;
        RequestPageAtEdge(viewer, e.VerticalChange);
    }

    private void RequestPageAtEdge(ScrollViewer viewer, double direction)
    {
        if (_loadingMoreItems || _restoringPageAnchor || !_itemPageLoaded || !_hasMoreItems || _pageError is not null) return;
        var prepend = !_favoritesMode && !_directFolderMode;
        if (prepend ? viewer.VerticalOffset > 1 || direction >= 0
                    : viewer.ScrollableHeight - viewer.VerticalOffset > 1 || direction <= 0) return;
        _ = LoadNextItemPageAsync();
    }

    private void ItemList_DragOver(object sender, WpfDragEventArgs e) => SetDragEffect(e, typeof(ClipboardItem));
    private void FavoriteItemList_DragOver(object sender, WpfDragEventArgs e) => SetDragEffect(e, typeof(ClipboardItem));
    private void FolderList_DragOver(object sender, WpfDragEventArgs e) => SetDragEffect(e, typeof(ClipboardItem), typeof(Folder));
    private void ItemCard_DragOver(object sender, WpfDragEventArgs e) { SetDragEffect(e, typeof(ClipboardItem)); HighlightCard(sender as Border); }
    private void FolderCard_DragOver(object sender, WpfDragEventArgs e) { SetDragEffect(e, typeof(ClipboardItem), typeof(Folder)); HighlightCard(sender as Border); }
    private void ItemCard_DragLeave(object sender, WpfDragEventArgs e) => ClearDragHighlight();
    private void FolderCard_DragLeave(object sender, WpfDragEventArgs e) => ClearDragHighlight();
    private void ItemCard_Drop(object sender, WpfDragEventArgs e)
    {
        try
        {
            if (e.Data.GetData(typeof(ClipboardItem)) is ClipboardItem source &&
                (sender as Border)?.DataContext is ClipboardItem target && source.Id != target.Id)
            {
                var folderId = _favoritesMode || _directFolderMode ? _selectedFolder : 0;
                if (folderId > 0)
                {
                    var ordered = (_favoritesMode ? _favoriteItems : _items).Select(x => x.Id).ToList();
                    var sourceIndex = ordered.IndexOf(source.Id);
                    var targetIndex = ordered.IndexOf(target.Id);
                    if (sourceIndex >= 0 && targetIndex >= 0)
                    {
                        ordered.RemoveAt(sourceIndex);
                        if (sourceIndex < targetIndex) targetIndex--;
                        ordered.Insert(Math.Clamp(targetIndex, 0, ordered.Count), source.Id);
                        _repository.ReorderFolderItems(folderId, ordered);
                        RefreshItems();
                    }
                }
            }
        }
        finally
        {
            ClearDragHighlight();
            e.Handled = true;
        }
    }
    private void FolderCard_Drop(object sender, WpfDragEventArgs e)
    {
        try
        {
            if ((sender as Border)?.DataContext is not Folder target) return;
            if (e.Data.GetData(typeof(ClipboardItem)) is ClipboardItem item)
            {
                MoveItemToFolder(item, target.Id);
            }
            else if (e.Data.GetData(typeof(Folder)) is Folder source && source.Id != target.Id)
            {
                var ordered = _folders.Select(f => f.Id).ToList();
                var targetIndex = ordered.IndexOf(target.Id);
                ordered.Remove(source.Id);
                if (ordered.Count > 0 && targetIndex >= ordered.Count) targetIndex = ordered.Count - 1;
                ordered.Insert(Math.Clamp(targetIndex, 0, ordered.Count), source.Id);
                _repository.ReorderFolders(ordered);
                RefreshItems();
            }
        }
        finally
        {
            ClearDragHighlight();
            e.Handled = true;
        }
    }

    private static void SetDragEffect(WpfDragEventArgs e, params Type[] types)
    {
        e.Effects = types.Any(e.Data.GetDataPresent) ? System.Windows.DragDropEffects.Move : System.Windows.DragDropEffects.None;
    }

    private void HighlightCard(Border? card)
    {
        if (card is null || ReferenceEquals(_dragHighlight, card)) return;
        ClearDragHighlight();
        _dragHighlight = card;
        card.BorderBrush = TryFindResource("AccentBrush") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.DeepSkyBlue;
        card.BorderThickness = new Thickness(2);
    }

    private void ClearDragHighlight()
    {
        if (_dragHighlight is null) return;
        _dragHighlight.BorderBrush = TryFindResource("OutlineBrush") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.LightGray;
        _dragHighlight.BorderThickness = new Thickness(1);
        _dragHighlight = null;
    }
    private void Item_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is not Border { DataContext: ClipboardItem item } card) return;
        _hoverPreviewItem = item;
        _hoverPreviewTimer?.Stop();
        _hoverPreviewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _hoverPreviewTimer.Tick += (_, _) =>
        {
            _hoverPreviewTimer.Stop();
            if (ReferenceEquals(_hoverPreviewItem, item)) ShowHoverPreview(item, card);
        };
        _hoverPreviewTimer.Start();
    }

    private void Item_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _hoverPreviewItem = null;
        _hoverPreviewTimer?.Stop();
        ScheduleHoverPreviewClose();
    }

    private async void ShowHoverPreview(ClipboardItem item, FrameworkElement target)
    {
        CloseHoverPreview();
        ClipboardItem? previewItem;
        System.Windows.Media.Imaging.BitmapSource? previewBitmap;
        var repository = _repository;
        try
        {
            var result = await Task.Run(() =>
            {
                var full = repository.GetItem(item.Id);
                var bitmap = full?.ImagePng is { Length: > 0 } bytes ? CreateBitmap(bytes) : null;
                return (full, bitmap);
            });
            previewItem = result.full;
            previewBitmap = result.bitmap;
        }
        catch (Exception ex)
        {
            AppLog.Error("Loading hover preview failed", ex);
            return;
        }
        if (previewItem is null || !ReferenceEquals(repository, _repository) ||
            !ReferenceEquals(_hoverPreviewItem, item) || !ReferenceEquals(target.DataContext, item) || !IsVisible) return;

        var body = new System.Windows.Controls.Border
        {
            Width = 300,
            MaxHeight = 190,
            Background = TryFindResource("InkBrush") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.DarkSlateGray,
            BorderBrush = TryFindResource("AccentBrush") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Teal,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10)
        };
        body.MouseEnter += (_, _) => _hoverPreviewTimer?.Stop();
        body.MouseLeave += (_, _) => ScheduleHoverPreviewClose();
        if (previewItem.ImagePng is { Length: > 0 } imageBytes)
        {
            var bitmap = previewBitmap;
            body.Child = bitmap is not null ? new System.Windows.Controls.Image
            {
                Source = bitmap, Width = 278, Height = 165,
                Stretch = System.Windows.Media.Stretch.Uniform
            } : new TextBlock
            {
                Text = "图片解码失败",
                Foreground = System.Windows.Media.Brushes.IndianRed,
                VerticalAlignment = System.Windows.VerticalAlignment.Center,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center
            };
        }
        else
        {
            // Text entries get the line-by-line preview: a small translate button in
            // the bottom-right corner of the scroll area, and translations inserted
            // under their source line once requested.
            body.MaxHeight = 330;
            var preview = new TranslationPreview(previewItem.TextContent ?? previewItem.DisplayText,
                _settings.Current.TranslationTarget, TranslationService.ParseProvider(_settings.Current.TranslationProvider));
            preview.TranslationRequested += async (_, request) => await TranslatePreviewAsync(preview, request);
            preview.CopyRequested += (_, request) => CopyPreviewText(preview, request);
            _hoverPreviewView = preview;
            body.Child = preview;
        }
        _hoverPreviewPopup = new System.Windows.Controls.Primitives.Popup
        {
            AllowsTransparency = true, StaysOpen = true, IsHitTestVisible = true,
            PlacementTarget = target,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Right,
            HorizontalOffset = 8, Child = body
        };
        _hoverPreviewPopup.IsOpen = true;
    }

    private static System.Windows.Media.Imaging.BitmapSource? CreateBitmap(byte[] bytes)
    {
        try
        {
            var image = PngImageCodec.DecodeThumbnail(bytes, 600, 360, out var repairedTransparentAlpha);
            AppLog.Info($"Hover preview PNG decoded. Bytes={bytes.Length}; Width={image.PixelWidth}; Height={image.PixelHeight}; PixelFormat={image.Format}; AlphaRepaired={repairedTransparentAlpha}");
            return image;
        }
        catch (Exception ex)
        {
            AppLog.Error($"Hover preview PNG decode failed. Bytes={bytes.Length}", ex);
            return null;
        }
    }

    private void CloseHoverPreview()
    {
        _hoverPreviewView = null;
        if (_hoverPreviewPopup is null) return;
        _hoverPreviewPopup.IsOpen = false;
        _hoverPreviewPopup.Child = null;
        _hoverPreviewPopup = null;
    }

    private void ScheduleHoverPreviewClose()
    {
        // A drag selection or an open copy menu must survive the pointer leaving the
        // popup, otherwise the panel vanishes mid-interaction.
        if (_hoverPreviewView?.IsInteracting == true) return;
        _hoverPreviewTimer?.Stop();
        _hoverPreviewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _hoverPreviewTimer.Tick += (_, _) =>
        {
            _hoverPreviewTimer.Stop();
            if (_hoverPreviewView?.IsInteracting == true) return;
            CloseHoverPreview();
        };
        _hoverPreviewTimer.Start();
    }

    private async Task TranslatePreviewAsync(TranslationPreview preview, TranslationRequestedEventArgs request)
    {
        try
        {
            var translated = await TranslationService.Shared.TranslateLinesAsync(request.Lines, request.TargetLanguage, request.Provider);
            if (!ReferenceEquals(_hoverPreviewView, preview) || !preview.IsLoaded) return;
            preview.ShowTranslations(translated);
            AppLog.Info($"Hover preview translated. Lines={request.Lines.Count}; Target={request.TargetLanguage}; Provider={request.Provider}");
        }
        catch (TranslationException ex)
        {
            AppLog.Warn($"Hover preview translation failed. Target={request.TargetLanguage}; {ex.Message}");
            if (ReferenceEquals(_hoverPreviewView, preview)) preview.ShowError(ex.Message);
        }
        catch (Exception ex)
        {
            AppLog.Error("Hover preview translation failed", ex);
            if (ReferenceEquals(_hoverPreviewView, preview)) preview.ShowError("翻译失败，请检查网络后重试");
        }
    }

    private async void CopyPreviewText(TranslationPreview preview, CopyRequestedEventArgs request)
    {
        try
        {
            // Writing through ClipboardWriter marks the clipboard sequence as our own
            // write, so copying a translation does not create a new history entry.
            var item = new ClipboardItem { TextContent = request.Text, DisplayText = request.Text };
            var write = await ClipboardWriter.WriteAsync(item, plainText: true, TimeSpan.FromMilliseconds(1500));
            if (!ReferenceEquals(_hoverPreviewView, preview)) return;
            if (write.Success) preview.NotifyCopied(request.LineCount);
            else preview.ShowError("复制失败：剪贴板被其他程序占用");
        }
        catch (Exception ex)
        {
            AppLog.Error("Copying the translated preview failed", ex);
            if (ReferenceEquals(_hoverPreviewView, preview)) preview.ShowError("复制失败，请稍后重试");
        }
    }
    private void Item_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_suppressNextItemClick) { _suppressNextItemClick = false; e.Handled = true; return; }
        if (FindParent<WpfButton>(e.OriginalSource as DependencyObject) is not null) return;
        if (FindParent<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is ClipboardItem item)
        {
            PasteToTarget(item, false);
            e.Handled = true;
        }
    }

    private void MainWindow_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindParent<ListBoxItem>(source) is ListBoxItem row && row.DataContext is ClipboardItem item)
        {
            var menu = new ContextMenu();
            var copy = new MenuItem { Header = "复制" };
            copy.Click += (_, _) => CopyItemToClipboard(item);
            var paste = new MenuItem { Header = "粘贴原格式" };
            paste.Click += (_, _) => PasteToTarget(item, false);
            var plain = new MenuItem { Header = "粘贴为纯文本" };
            plain.Click += (_, _) => PasteToTarget(item, true);
            menu.Items.Add(copy);
            menu.Items.Add(new Separator());
            menu.Items.Add(paste);
            menu.Items.Add(plain);
            if (!item.HasImage)
            {
                // Very long text is rejected by chat inputs; the same content pasted as a
                // file goes through their attachment path instead.
                var textFile = new MenuItem { Header = "粘贴为 .txt 文件" };
                textFile.Click += (_, _) => PasteToTarget(item, plainText: true, fileExtension: ClipboardFileExport.TextExtension);
                var markdownFile = new MenuItem { Header = "粘贴为 .md 文件" };
                markdownFile.Click += (_, _) => PasteToTarget(item, plainText: true, fileExtension: ClipboardFileExport.MarkdownExtension);
                menu.Items.Add(textFile);
                menu.Items.Add(markdownFile);
            }
            menu.Items.Add(new Separator());
            // 展示标题在上、具体内容在下，名称分别点明"标题"和"内容"，避免两者混淆。
            var display = new MenuItem { Header = "编辑展示标题" };
            display.Click += (_, _) =>
            {
                var text = Prompt("编辑展示标题", item.DisplayText, this, false);
                if (text is null) return;
                _repository.UpdateDisplayText(item.Id, text);
                RefreshItems();
            };
            menu.Items.Add(display);
            if (!item.HasImage)
            {
                var edit = new MenuItem { Header = "编辑词条具体内容" };
                edit.Click += (_, _) => EditItem(item);
                menu.Items.Add(edit);
            }
            var delete = new MenuItem { Header = "删除词条" };
            delete.Click += (_, _) => { _repository.DeleteItem(item.Id); RefreshItems(); };
            menu.Items.Add(new Separator());
            menu.Items.Add(delete);
            OpenContextMenu(menu);
            e.Handled = true;
        }
        else if (e.OriginalSource is DependencyObject folderSource && FindParent<ListBoxItem>(folderSource) is ListBoxItem folderRow && folderRow.DataContext is Folder folder)
        { var menu = new ContextMenu(); var lockItem=new MenuItem{Header=folder.IsLocked?"解锁收藏夹":"锁定收藏夹"}; lockItem.Click+=(_,_)=>{_repository.SetFolderLock(folder.Id,!folder.IsLocked);RefreshItems();}; var delete = new MenuItem { Header = "删除收藏夹" }; delete.Click += (_, _) => { _repository.DeleteFolder(folder.Id); if (_selectedFolder == folder.Id) _selectedFolder = 0; RefreshItems(); }; menu.Items.Add(lockItem); menu.Items.Add(new Separator()); menu.Items.Add(delete); OpenContextMenu(menu); e.Handled=true; }
        else if (e.OriginalSource is DependencyObject listSource && FindParent<WpfListBox>(listSource) == FolderList)
        {
            var menu = new ContextMenu();
            var create = new MenuItem { Header = "新建收藏夹" };
            create.Click += (_, _) => NewFolder_Click(this, new RoutedEventArgs());
            menu.Items.Add(create);
            OpenContextMenu(menu);
            e.Handled = true;
        }
    }
    private static T? FindParent<T>(DependencyObject? child) where T:DependencyObject { while(child is not null){if(child is T match)return match;child=System.Windows.Media.VisualTreeHelper.GetParent(child);} return null; }
    private static T? FindVisualChild<T>(DependencyObject? parent) where T : DependencyObject
    {
        if (parent is null) return null;
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is T match) return match;
            var nested = FindVisualChild<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private async void EditItem(ClipboardItem item)
    {
        try
        {
            var repository = _repository;
            var full = await Task.Run(() => repository.GetItem(item.Id));
            if (full is null || !ReferenceEquals(repository, _repository)) return;
            var text = Prompt("编辑词条具体内容", full.TextContent ?? full.DisplayText, this, true);
            if (text is null) return;
            full.TextContent = text;
            full.DisplayText = text.ReplaceLineEndings(" ").Trim();
            repository.UpdateItem(full);
            RefreshItems();
        }
        catch (Exception ex) { ShowOperationError("编辑词条失败", ex); }
    }
    private static string? Prompt(string title, string value, Window? owner = null, bool multiline = false, string? placeholder = null)
    {
        var dialog = new InputDialog(title, value, multiline, placeholder)
        {
            Owner = owner is { IsVisible: true } ? owner : null,
            Topmost = true,
            ShowActivated = true,
            WindowStartupLocation = owner is { IsVisible: true }
                ? WindowStartupLocation.CenterOwner
                : WindowStartupLocation.CenterScreen
        };
        return dialog.ShowDialog() == true ? dialog.Value : null;
    }

    private void ShowOperationError(string title, Exception exception)
    {
        StatusText.Text = $"{title}：{exception.Message}";
        WpfMessageBox.Show(this, $"{title}\n{exception.Message}", "PromptFlow", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private void Settings_Click(object sender, RoutedEventArgs e) => ShowSettings();
    private void ShowSettings()
    {
        var dialog = new SettingsWindow(_settings.Current, _repository.GetExclusions(), ClearHistoryFromSettings)
        {
            Owner = IsVisible ? this : null,
            Topmost = true,
            ShowActivated = true,
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        dialog.SaveRequested += (_, args) => ApplySettings(args.Settings, args.Exclusions);
        HideMenus();
        dialog.ShowDialog();
    }
    private void ApplySettings(AppSettings next, IEnumerable<string> exclusions)
    {
        var previous = _settings.Current;
        if (string.IsNullOrWhiteSpace(next.DataDirectory)) next = next with { DataDirectory = SettingsService.GetDefaultDataDirectory() };
        if (_hotkey is not null && !string.Equals(next.Hotkey, previous.Hotkey, StringComparison.OrdinalIgnoreCase) && !_hotkey.Register(next.Hotkey))
        {
            next = next with { Hotkey = previous.Hotkey };
            _hotkey.Register(previous.Hotkey);
        }
        var pathChanged = !string.Equals(next.DataDirectory, _settings.Current.DataDirectory, StringComparison.OrdinalIgnoreCase);
        Directory.CreateDirectory(next.DataDirectory);
        if (pathChanged) { var oldDb=Path.Combine(_settings.Current.DataDirectory,"promptflow.db"); var newDb=Path.Combine(next.DataDirectory,"promptflow.db"); if (File.Exists(oldDb)&&!File.Exists(newDb)) _repository.BackupTo(newDb); }
        _settings.Save(next);
        if (pathChanged) { ++_pageGeneration; _monitor?.Dispose(); Thumbnails.Dispose(); _repository.Dispose(); _repository=new StorageRepository(next.DataDirectory); Thumbnails = new ThumbnailService(_repository, 128, 128); StartMonitor(); }
        _repository.SetExclusions(exclusions); _monitor?.RefreshSettings(); if (_tray is not null) _tray.MonitorEnabled=next.MonitorEnabled; RefreshItems();
    }
    private void LoadSettingsFields() { }
    private void ToggleMonitor() => ApplySettings(_settings.Current with { MonitorEnabled = !_settings.Current.MonitorEnabled }, _repository.GetExclusions());
    public int ClearHistoryFromSettings()
    {
        var deletedCount = _repository.ClearHistory();
        AppLog.Info($"Cleared non-favorite history from settings. DeletedCount={deletedCount}");
        RefreshItems();
        return deletedCount;
    }
    protected override void OnClosed(EventArgs e){_closed = true; ++_pageGeneration; Thumbnails.Dispose(); CloseHoverPreview();if(_outsideMouseHook!=IntPtr.Zero)UnhookWindowsHookEx(_outsideMouseHook);_actionBar.Close();_monitor?.Dispose();_hotkey?.Dispose();_tray?.Dispose();_repository.Dispose();base.OnClosed(e);}

    internal void SelectHistoryFromBar() => History_Click(this, new RoutedEventArgs());
    internal void SelectFavoritesFromBar() => Favorites_Click(this, new RoutedEventArgs());
    internal void RefreshPasteTarget() => RememberTargetWindow();
    internal IReadOnlyList<Folder?> GetShortcutFolders(IEnumerable<Folder> folders)
    {
        var allFolders = folders.ToList();
        var byId = allFolders.ToDictionary(folder => folder.Id);
        var configured = GetShortcutSlotIds();
        var disabled = GetShortcutSlotDisabled();

        var result = new List<Folder?>(3);
        var assignedIds = new HashSet<long>();
        for (var index = 0; index < 3; index++)
        {
            var configuredId = configured[index];
            if (configuredId.HasValue && byId.TryGetValue(configuredId.Value, out var configuredFolder))
            {
                result.Add(configuredFolder);
                assignedIds.Add(configuredFolder.Id);
            }
            else result.Add(null);
        }

        var recent = allFolders.Where(folder => folder.LastUsedAt.HasValue && !assignedIds.Contains(folder.Id))
            .OrderByDescending(folder => folder.LastUsedAt).GetEnumerator();
        for (var index = 0; index < result.Count; index++)
        {
            if (result[index] is not null || disabled[index] || !recent.MoveNext()) continue;
            result[index] = recent.Current;
            assignedIds.Add(recent.Current.Id);
        }
        return result;
    }

    private List<long?> GetShortcutSlotIds()
    {
        var slots = _settings.Current.ShortcutFolderSlots ?? [null, null, null];
        while (slots.Count < 3) slots.Add(null);
        if (slots.Count > 3) slots.RemoveRange(3, slots.Count - 3);
        return slots;
    }

    private List<bool> GetShortcutSlotLocks()
    {
        var locks = _settings.Current.ShortcutFolderSlotLocks ?? [false, false, false];
        while (locks.Count < 3) locks.Add(false);
        if (locks.Count > 3) locks.RemoveRange(3, locks.Count - 3);
        return locks;
    }

    private List<bool> GetShortcutSlotDisabled()
    {
        var disabled = _settings.Current.ShortcutFolderSlotDisabled ?? [false, false, false];
        while (disabled.Count < 3) disabled.Add(false);
        if (disabled.Count > 3) disabled.RemoveRange(3, disabled.Count - 3);
        return disabled;
    }

    private void SaveShortcutSlotState(List<long?> slots, List<bool> locks, List<bool> disabled)
    {
        _settings.Current.ShortcutFolderSlots = slots;
        _settings.Current.ShortcutFolderSlotLocks = locks;
        _settings.Current.ShortcutFolderSlotDisabled = disabled;
        _settings.Save(_settings.Current);
    }

    internal void HandleShortcutFolderDrop(int targetSlot, Folder draggedFolder)
    {
        if (targetSlot is < 0 or > 2) return;
        var resolved = GetShortcutFolders(_repository.GetFolders());
        var sourceSlot = resolved.ToList().FindIndex(folder => folder?.Id == draggedFolder.Id);
        var slots = GetShortcutSlotIds();
        var locks = GetShortcutSlotLocks();
        var disabled = GetShortcutSlotDisabled();

        // Materialize automatically selected recent folders before a drag so
        // subsequent swaps and removals operate on stable assignments.
        for (var index = 0; index < 3; index++)
        {
            if (!slots[index].HasValue && resolved[index] is not null && !disabled[index])
                slots[index] = resolved[index]!.Id;
        }

        if (sourceSlot >= 0)
        {
            if (sourceSlot == targetSlot) return;
            (slots[sourceSlot], slots[targetSlot]) = (slots[targetSlot], slots[sourceSlot]);
            (locks[sourceSlot], locks[targetSlot]) = (locks[targetSlot], locks[sourceSlot]);
            (disabled[sourceSlot], disabled[targetSlot]) = (disabled[targetSlot], disabled[sourceSlot]);
            SaveShortcutSlotState(slots, locks, disabled);
            RefreshItems();
            return;
        }

        if (locks[targetSlot])
        {
            StatusText.Text = "该快捷收藏夹已锁定，无法替换";
            return;
        }

        slots[targetSlot] = draggedFolder.Id;
        locks[targetSlot] = false;
        disabled[targetSlot] = false;
        SaveShortcutSlotState(slots, locks, disabled);
        RefreshItems();
    }

    internal void ShowShortcutSlotMenu(int slotIndex, Folder folder, FrameworkElement placementTarget)
    {
        if (slotIndex is < 0 or > 2) return;
        var locks = GetShortcutSlotLocks();
        var menu = new ContextMenu
        {
            PlacementTarget = placementTarget,
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint
        };
        var remove = new MenuItem { Header = "移除该快捷收藏夹", IsEnabled = !locks[slotIndex] };
        remove.Click += (_, _) => RemoveShortcutSlot(slotIndex);
        var lockItem = new MenuItem { Header = locks[slotIndex] ? "解锁快捷收藏夹" : "锁定快捷收藏夹" };
        lockItem.Click += (_, _) => SetShortcutSlotLock(slotIndex, !locks[slotIndex], folder);
        menu.Items.Add(remove);
        menu.Items.Add(new Separator());
        menu.Items.Add(lockItem);
        OpenContextMenu(menu);
    }

    private void RemoveShortcutSlot(int slotIndex)
    {
        var slots = GetShortcutSlotIds();
        var locks = GetShortcutSlotLocks();
        var disabled = GetShortcutSlotDisabled();
        if (locks[slotIndex]) return;
        slots[slotIndex] = null;
        locks[slotIndex] = false;
        disabled[slotIndex] = true;
        SaveShortcutSlotState(slots, locks, disabled);
        RefreshItems();
    }

    private void SetShortcutSlotLock(int slotIndex, bool locked, Folder folder)
    {
        var slots = GetShortcutSlotIds();
        var locks = GetShortcutSlotLocks();
        var disabled = GetShortcutSlotDisabled();
        if (!slots[slotIndex].HasValue && !disabled[slotIndex]) slots[slotIndex] = folder.Id;
        locks[slotIndex] = locked;
        disabled[slotIndex] = false;
        SaveShortcutSlotState(slots, locks, disabled);
        RefreshItems();
    }
    internal void SelectRecentFromBar(Folder folder) { _selectedFolder = folder.Id; _repository.MarkFolderUsed(folder.Id); _favoritesMode = false; _directFolderMode = true; RefreshItems(); }
    internal void MoveItemToFolder(ClipboardItem item, long folderId)
    {
        try
        {
            if (_draggedFolder > 0 && _draggedFolder != folderId) _repository.RemoveFromFolder(item.Id, _draggedFolder);
            _repository.AddToFolder(item.Id, folderId);
            RefreshItems();
        }
        catch (Exception ex) { ShowOperationError("移动词条失败", ex); }
    }
    internal void CreateFolderFromBar() => NewFolder_Click(this, new RoutedEventArgs());
    internal void ShowSettingsFromBar() => ShowSettings();
    internal void CloseFromBar() => HideMenus();

    private void ConfigureAsNonActivatingWindow(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        var source = HwndSource.FromHwnd(handle);
        source?.AddHook(WindowMessageHook);
        var styles = GetWindowLongPtr(handle, GwlExStyle).ToInt64();
        SetWindowLongPtr(handle, GwlExStyle, new IntPtr(styles | WsExNoActivate));
    }

    private static void KeepWindowNonActivating(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        SetWindowPos(handle, HwndTopmost, 0, 0, 0, 0, SwpNoActivate | SwpNoMove | SwpNoSize | SwpShowWindow);
    }

    private static IntPtr WindowMessageHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmMouseActivate)
        {
            handled = true;
            return new IntPtr(MaNoActivate);
        }
        return IntPtr.Zero;
    }

    private IntPtr OutsideMouseCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && Environment.TickCount64 >= _outsideClickEnabledAt &&
            IsMouseButtonDown(wParam) && (IsVisible || _actionBar.IsVisible))
        {
            // The hook reports physical pixels, but this process is system-DPI
            // aware. On a monitor whose DPI differs from the system DPI (a 100%
            // secondary display next to a 125% primary, for example) the hook point
            // and WindowFromPoint live in spaces 25% apart, so hit-testing the raw
            // hook point reported clicks on our own popups as clicks on another
            // monitor and dismissed every menu. Test the cursor position in this
            // process's own space too and treat either interpretation as "inside".
            var hookPoint = Marshal.PtrToStructure<MouseHookStruct>(lParam).Point;
            var hookHitOwnWindow = IsOwnWindowAtPoint(hookPoint);
            var cursorHitOwnWindow = GetCursorPos(out var cursorPoint) && IsOwnWindowAtPoint(cursorPoint);
            if (hookHitOwnWindow || cursorHitOwnWindow)
            {
                if (!hookHitOwnWindow)
                    AppLog.Info($"Mouse hook point and cursor position disagree; kept the menus open. HookPoint=({hookPoint.X},{hookPoint.Y}); CursorPoint=({cursorPoint.X},{cursorPoint.Y})");
                return CallNextHookEx(_outsideMouseHook, code, wParam, lParam);
            }

            // Context menus are separate popup windows. The first click outside
            // the popup only dismisses the popup; a later click can dismiss the
            // floating windows themselves.
            if (_contextMenuOpen)
            {
                // Dismissal is queued, so remember which menu the click belonged
                // to: a menu opened by this very click (right-clicking a second
                // row, for instance) must survive it.
                var menu = _activeContextMenu;
                Dispatcher.BeginInvoke(() =>
                {
                    if (!ReferenceEquals(_activeContextMenu, menu)) return;
                    menu?.SetCurrentValue(ContextMenu.IsOpenProperty, false);
                    _activeContextMenu = null;
                    _contextMenuOpen = false;
                }, DispatcherPriority.Input);
            }
            else
            {
                Dispatcher.BeginInvoke(HideMenus, DispatcherPriority.Input);
            }
        }
        return CallNextHookEx(_outsideMouseHook, code, wParam, lParam);
    }

    private static bool IsOwnWindowAtPoint(Point point)
    {
        var window = GetAncestor(WindowFromPoint(point), GaRoot);
        if (window == IntPtr.Zero) return false;
        _ = GetWindowThreadProcessId(window, out var processId);
        return processId == (uint)Environment.ProcessId;
    }

    private static bool IsMouseButtonDown(IntPtr message)
    {
        var value = message.ToInt32();
        return value == WmLButtonDown || value == WmRButtonDown || value == WmMButtonDown || value == WmXButtonDown;
    }

    private static bool FocusTargetWindow(IntPtr target, IntPtr targetFocus)
    {
        if (!IsWindow(target))
        {
            AppLog.Warn($"Target window no longer exists. Handle=0x{target.ToInt64():X}");
            return false;
        }
        var currentThread = GetCurrentThreadId();
        var targetThread = GetWindowThreadProcessId(target, out var targetProcess);
        var attached = targetThread != 0 && targetThread != currentThread && AttachThreadInput(currentThread, targetThread, true);
        AppLog.Info($"Focusing paste target. Handle=0x{target.ToInt64():X}; ProcessId={targetProcess}; CurrentThread={currentThread}; TargetThread={targetThread}; AttachThreadInput={attached}; FocusHandle=0x{targetFocus.ToInt64():X}");
        try
        {
            // Restoring an already visible/maximized target changes its user's window
            // layout. Only restore when the target is actually minimized.
            var minimized = IsIconic(target);
            var restored = !minimized || ShowWindow(target, SwRestore);
            var broughtToTop = BringWindowToTop(target);
            var foregroundRequested = SetForegroundWindow(target);
            var focusRequested = targetFocus != IntPtr.Zero && IsWindow(targetFocus);
            if (focusRequested) SetFocus(targetFocus);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (GetForegroundWindow() == target)
                {
                    AppLog.Info($"Paste target focused. Attempt={attempt}; Restored={restored}; BringToTop={broughtToTop}; SetForeground={foregroundRequested}; SetFocus={focusRequested}");
                    return true;
                }
                SetForegroundWindow(target);
                Thread.Sleep(20);
            }
            var finalForeground = GetForegroundWindow();
            var focused = finalForeground == target;
            AppLog.Warn($"Paste target focus result. Success={focused}; Restored={restored}; BringToTop={broughtToTop}; SetForeground={foregroundRequested}; SetFocus={focusRequested}; Foreground=0x{finalForeground.ToInt64():X}");
            return focused;
        }
        finally
        {
            if (attached) AttachThreadInput(currentThread, targetThread, false);
        }
    }

    private static IntPtr GetFocusedControl(IntPtr window)
    {
        var thread = GetWindowThreadProcessId(window, out _);
        var info = new GuiThreadInfo { CbSize = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        return thread != 0 && GetGUIThreadInfo(thread, ref info) ? info.HwndFocus : IntPtr.Zero;
    }

    private static bool SendPasteKeystroke()
    {
        var inputs = new[]
        {
            new Input { Type = InputKeyboard, Union = new InputUnion { Keyboard = new KeyboardInput { VirtualKey = VkControl } } },
            new Input { Type = InputKeyboard, Union = new InputUnion { Keyboard = new KeyboardInput { VirtualKey = VkV } } },
            new Input { Type = InputKeyboard, Union = new InputUnion { Keyboard = new KeyboardInput { VirtualKey = VkV, Flags = KeyEventKeyUp } } },
            new Input { Type = InputKeyboard, Union = new InputUnion { Keyboard = new KeyboardInput { VirtualKey = VkControl, Flags = KeyEventKeyUp } } }
        };
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
        var success = sent == inputs.Length;
        var error = success ? 0 : Marshal.GetLastWin32Error();
        AppLog.Info($"SendInput Ctrl+V. Sent={sent}; Expected={inputs.Length}; Success={success}; Win32Error={error}");
        return success;
    }

    private static string DescribeWindow(IntPtr window)
    {
        if (window == IntPtr.Zero) return "Handle=0x0";
        if (!IsWindow(window)) return $"Handle=0x{window.ToInt64():X}; Exists=False";
        var thread = GetWindowThreadProcessId(window, out var processId);
        var processName = "<unknown>";
        try { processName = Process.GetProcessById((int)processId).ProcessName; }
        catch { }
        var className = new StringBuilder(256);
        _ = GetClassName(window, className, className.Capacity);
        return $"Handle=0x{window.ToInt64():X}; Process={processName}; ProcessId={processId}; Thread={thread}; Class={className}";
    }

    private const ushort VkControl = 0x11, VkV = 0x56;
    private const uint KeyEventKeyUp = 0x0002;
    private const int WmMouseActivate = 0x0021, MaNoActivate = 3, GwlExStyle = -20;
    private const long WsExNoActivate = 0x08000000;
    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002, SwpNoActivate = 0x0010, SwpShowWindow = 0x0040, SwRestore = 9, InputKeyboard = 1;

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, uint command);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint idThread, ref GuiThreadInfo info);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc proc, IntPtr module, uint threadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("kernel32.dll")] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, [MarshalAs(UnmanagedType.LPArray), In] Input[] inputs, int size);

    [StructLayout(LayoutKind.Explicit, Size = 40)] private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public InputUnion Union;
    }
    // INPUT is 40 bytes on x64: the union is sized for the largest MOUSEINPUT
    // member even when we only send KEYBDINPUT records.
    [StructLayout(LayoutKind.Explicit, Size = 32)] private struct InputUnion { [FieldOffset(0)] public KeyboardInput Keyboard; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput { public ushort VirtualKey; public ushort ScanCode; public uint Flags; public uint Time; public UIntPtr ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct GuiThreadInfo
    {
        public uint CbSize, Flags;
        public IntPtr HwndActive, HwndFocus, HwndCapture, HwndMenuOwner, HwndMoveSize, HwndCaret;
        public Rect RcCaret;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseHookStruct { public Point Point; public uint MouseData, Flags, Time; public IntPtr ExtraInfo; }
    private delegate IntPtr LowLevelMouseProc(int code, IntPtr wParam, IntPtr lParam);
    private const int WhMouseLl = 14, WmLButtonDown = 0x0201, WmRButtonDown = 0x0204, WmMButtonDown = 0x0207, WmXButtonDown = 0x020B;
    private const uint GaRoot = 2;
}

public sealed class InputDialog : Window
{
    private readonly System.Windows.Controls.TextBox _box;
    private readonly string? _placeholder;
    public string Value => _box.Text;
    public InputDialog(string title, string value, bool multiline = false, string? placeholder = null)
    {
        Title = title;
        Width = 440;
        Height = multiline ? 326 : 212;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        ShowInTaskbar = false;
        _placeholder = placeholder;
        var dialogSurface = new Border
        {
            Background = System.Windows.Media.Brushes.White,
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(221, 227, 236)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(20),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = System.Windows.Media.Color.FromArgb(70, 32, 41, 56),
                BlurRadius = 22,
                ShadowDepth = 7,
                Opacity = 0.35
            }
        };
        var panel = new Grid();
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(14) });
        panel.RowDefinitions.Add(new RowDefinition());
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.MouseLeftButtonDown += (_, e) => { if (e.LeftButton == MouseButtonState.Pressed) DragMove(); };
        header.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(32, 41, 56)),
            VerticalAlignment = System.Windows.VerticalAlignment.Center
        });
        var close = new WpfButton
        {
            Content = "×",
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            FontSize = 20,
            FontWeight = FontWeights.Light,
            ToolTip = "关闭",
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(114, 128, 150)),
            Background = System.Windows.Media.Brushes.Transparent
        };
        close.Click += (_, _) => { DialogResult = false; Close(); };
        Grid.SetColumn(close, 1);
        header.Children.Add(close);
        panel.Children.Add(header);

        var inputShell = new Border
        {
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(248, 250, 252)),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(200, 210, 224)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(1)
        };
        _box = new System.Windows.Controls.TextBox
        {
            Text = value,
            FontSize = 14.5,
            Padding = new Thickness(12, 9, 12, 9),
            MinHeight = multiline ? 164 : 44,
            AcceptsReturn = multiline,
            TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden,
            VerticalContentAlignment = multiline ? VerticalAlignment.Top : VerticalAlignment.Center,
            BorderThickness = new Thickness(0),
            Background = System.Windows.Media.Brushes.Transparent,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(32, 41, 56))
        };
        _box.GotKeyboardFocus += (_, _) => inputShell.BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(14, 116, 144));
        _box.LostKeyboardFocus += (_, _) => inputShell.BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(200, 210, 224));
        if (!string.IsNullOrEmpty(placeholder) && string.IsNullOrEmpty(value))
        {
            _box.Text = placeholder;
            _box.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(114, 128, 150));
            _box.GotFocus += (_, _) => { if (_box.Text == _placeholder) { _box.Clear(); _box.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(32, 41, 56)); } };
            _box.LostFocus += (_, _) => { if (string.IsNullOrWhiteSpace(_box.Text)) { _box.Text = _placeholder; _box.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(114, 128, 150)); } };
        }
        inputShell.Child = _box;
        Grid.SetRow(inputShell, 2);
        panel.Children.Add(inputShell);
        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var ok = new WpfButton
        {
            Content = "确定",
            IsDefault = true,
            Width = 82,
            Height = 36,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(14, 116, 144)),
            Foreground = System.Windows.Media.Brushes.White
        };
        ok.Click += (_, _) => { if (_box.Text == _placeholder) _box.Clear(); DialogResult = true; Close(); };
        var cancel = new WpfButton
        {
            Content = "取消",
            IsCancel = true,
            Width = 82,
            Height = 36,
            Background = System.Windows.Media.Brushes.Transparent,
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(200, 210, 224)),
            BorderThickness = new Thickness(1)
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        Grid.SetRow(buttons, 3);
        panel.Children.Add(buttons);
        dialogSurface.Child = panel;
        Content = dialogSurface;
        ContentRendered += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            _box.Focus();
            Keyboard.Focus(_box);
            if (!string.IsNullOrEmpty(value) && value != _placeholder) _box.SelectAll();
        }, DispatcherPriority.Input);
    }
}
