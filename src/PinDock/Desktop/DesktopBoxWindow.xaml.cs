using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace PinDock.Desktop;

public partial class DesktopBoxWindow : Window
{
    private const double CollapsedPixelHeight = 46;
    private const double TargetGridCellWidth = 86;

    private static readonly Geometry FolderIconGeometry = Geometry.Parse("M3,5 C3,3.895 3.895,3 5,3 L9.5,3 L11.5,5 L19,5 C20.105,5 21,5.895 21,7 L21,18 C21,19.105 20.105,20 19,20 L5,20 C3.895,20 3,19.105 3,18 Z");
    private static readonly Geometry CategoryIconGeometry = Geometry.Parse("M3,3 L10.5,3 L10.5,10.5 L3,10.5 Z M13.5,3 L21,3 L21,10.5 L13.5,10.5 Z M3,13.5 L10.5,13.5 L10.5,21 L3,21 Z M13.5,13.5 L21,13.5 L21,21 L13.5,21 Z");
    private static readonly Geometry CollectionIconGeometry = Geometry.Parse("M12,2.5 L14.9,8.4 L21.4,9.3 L16.7,13.9 L17.8,20.4 L12,17.3 L6.2,20.4 L7.3,13.9 L2.6,9.3 L9.1,8.4 Z");

    private readonly DesktopBoxManager manager;
    private readonly AppController controller;
    private readonly ShellIconService icons;
    private readonly DispatcherTimer folderRefreshTimer = new() { Interval = TimeSpan.FromMilliseconds(220) };

    private IDisposable? desktopHook;
    private bool isClosed;
    private FileSystemWatcher? folderWatcher;
    private UniformGrid? activeGridContainer;
    private string? activeSubDirectory;

    private bool isDraggingHeader;
    private (int X, int Y) dragStartCursor;
    private ScreenRect dragStartBounds;
    private DesktopDisplayEntry? draggingItemEntry;
    private Border? draggingItemElement;
    private (int X, int Y) itemDragStartCursor;
    private bool itemDragStarted;
    private int renderGeneration;

    public DesktopBoxConfig Config { get; }

    public DesktopBoxWindow(DesktopBoxConfig config, DesktopBoxManager manager, AppController controller, ShellIconService icons)
    {
        Config = config;
        this.manager = manager;
        this.controller = controller;
        this.icons = icons;

        InitializeComponent();

        folderRefreshTimer.Tick += (_, _) =>
        {
            folderRefreshTimer.Stop();
            if (IsLoaded && Config.Kind == DesktopBoxKind.FolderPortal)
            {
                DirectoryBrowserService.InvalidateCache(GetEffectiveFolderPath());
                RefreshContent();
            }
        };

        SourceInitialized += OnSourceInitialized;
        Closed += OnWindowClosed;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        NativeWindow.EnableHardwareRoundedCorners(this);
        desktopHook = DesktopHostService.AttachToDesktopLayer(this, () =>
        {
            Dispatcher.BeginInvoke(() => manager.HandleExplorerRestarted());
        });
        ApplyBoundsFromConfig();
        ApplyVisualChrome();
        RefreshContent();
        SetupFolderWatcher();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        isClosed = true;
        folderRefreshTimer.Stop();
        DisposeFolderWatcher();
        desktopHook?.Dispose();
        desktopHook = null;
    }

    public void ApplyVisualChrome()
    {
        BackgroundLayer.Opacity = Math.Clamp(Config.Opacity, DesktopBoxConfig.MinOpacity, DesktopBoxConfig.MaxOpacity);
        KindIconPath.Data = Config.Kind switch
        {
            DesktopBoxKind.FolderPortal => FolderIconGeometry,
            DesktopBoxKind.DesktopCategory => CategoryIconGeometry,
            _ => CollectionIconGeometry
        };

        string title = string.IsNullOrWhiteSpace(Config.Title)
            ? GetDefaultTitle()
            : Config.Title;

        if (Config.Kind == DesktopBoxKind.FolderPortal && !string.IsNullOrWhiteSpace(activeSubDirectory))
        {
            string leaf = Path.GetFileName(activeSubDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            TxtTitle.Text = string.IsNullOrWhiteSpace(leaf) ? title : $"{title} / {leaf}";
            BtnNavBack.Visibility = Visibility.Visible;
        }
        else
        {
            TxtTitle.Text = title;
            BtnNavBack.Visibility = Visibility.Collapsed;
        }

        TxtViewIcon.Text = Config.ViewMode == DesktopBoxViewMode.Grid ? "☰" : "⊞";
        BtnToggleView.ToolTip = T(
            Config.ViewMode == DesktopBoxViewMode.Grid ? "切换为列表视图" : "切换为网格视图",
            Config.ViewMode == DesktopBoxViewMode.Grid ? "Switch to List view" : "Switch to Grid view");

        TxtCollapseIcon.Text = Config.Collapsed ? "▸" : "▾";
        BtnCollapse.ToolTip = T(Config.Collapsed ? "展开盒子" : "卷起盒子", Config.Collapsed ? "Expand box" : "Roll up box");
        BtnMore.ToolTip = T("盒子选项", "Box options");
        BtnNavBack.ToolTip = T("返回上一级目录", "Back to parent folder");

        BodyContainer.Visibility = Config.Collapsed ? Visibility.Collapsed : Visibility.Visible;
        HeaderBar.BorderThickness = Config.Collapsed ? new Thickness(0) : new Thickness(0, 0, 0, 1);
        HeaderBar.Cursor = Config.Locked ? Cursors.Arrow : Cursors.SizeAll;
        TxtLockBadge.Visibility = Config.Locked ? Visibility.Visible : Visibility.Collapsed;

        bool canResize = !Config.Locked && !Config.Collapsed;
        ResizeRight.Visibility = canResize ? Visibility.Visible : Visibility.Collapsed;
        ResizeBottom.Visibility = canResize ? Visibility.Visible : Visibility.Collapsed;
        ResizeCorner.Visibility = canResize ? Visibility.Visible : Visibility.Collapsed;
    }

    public void ApplyBoundsFromConfig()
    {
        var monitors = MonitorQuery.All();
        var clamped = DesktopOrganizerService.ClampBoxBounds(
            Config.X, Config.Y, Config.Width, Config.Height, monitors, Config.MonitorDeviceName);

        Config.X = clamped.X;
        Config.Y = clamped.Y;
        Config.Width = clamped.Width;
        Config.Height = clamped.Height;

        double targetHeight = Config.Collapsed ? GetCollapsedPixelHeight() : clamped.Height;
        NativeWindow.SetBounds(this, new ScreenRect(clamped.X, clamped.Y, clamped.Width, targetHeight));
        DesktopHostService.ReattachOwnerAndBottom(this);
    }

    public void RefreshContent()
    {
        if (isClosed) return;
        ApplyVisualChrome();

        var items = ResolveDisplayEntries();
        TxtCount.Text = items.Count.ToString();

        var host = ItemsHostPanel;
        host.Children.Clear();
        activeGridContainer = null;

        if (items.Count == 0)
        {
            TxtEmptyHint.Text = Config.Kind switch
            {
                DesktopBoxKind.FolderPortal when !Directory.Exists(GetEffectiveFolderPath()) =>
                    T("目标文件夹不存在或已被移除", "Target folder does not exist"),
                DesktopBoxKind.FolderPortal =>
                    T("此文件夹为空，可拖入文件", "Folder is empty — drop files here"),
                DesktopBoxKind.DesktopCategory =>
                    T("当前分类暂无桌面项目", "No desktop items in this category"),
                _ =>
                    T("暂无收藏项，可拖入文件、文件夹或应用", "Empty box — drop files, folders, or apps here")
            };
            TxtEmptyHint.Visibility = Visibility.Visible;
            return;
        }

        TxtEmptyHint.Visibility = Visibility.Collapsed;
        int gen = ++renderGeneration;

        Panel container;
        if (Config.ViewMode == DesktopBoxViewMode.Grid)
        {
            var grid = new UniformGrid
            {
                Columns = ComputeGridColumns(),
                VerticalAlignment = VerticalAlignment.Top,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            activeGridContainer = grid;
            container = grid;
        }
        else
        {
            container = new StackPanel
            {
                Orientation = Orientation.Vertical,
                VerticalAlignment = VerticalAlignment.Top
            };
        }

        host.Children.Add(container);

        var pendingIcons = new List<(Image Img, string Path, bool IsDir)>(items.Count);
        foreach (var entry in items)
        {
            var (element, image) = Config.ViewMode == DesktopBoxViewMode.Grid
                ? BuildGridItemElement(entry)
                : BuildListItemElement(entry);

            container.Children.Add(element);
            pendingIcons.Add((image, entry.FullPath, entry.IsDirectory));
        }

        _ = LoadIconsAsync(pendingIcons, gen);
    }

    private List<DesktopDisplayEntry> ResolveDisplayEntries() =>
        manager.ResolveBoxEntries(Config, activeSubDirectory);

    private (FrameworkElement Element, Image IconImage) BuildGridItemElement(DesktopDisplayEntry entry)
    {
        var image = new Image
        {
            Width = 34,
            Height = 34,
            Margin = new Thickness(0, 2, 0, 5),
            Stretch = Stretch.Uniform
        };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);

        var cached = entry.IsDirectory
            ? icons.TryGetCached(entry.FullPath)
            : icons.TryGetCachedFileIcon(entry.FullPath);
        if (cached is not null)
            image.Source = cached;

        var label = new TextBlock
        {
            Text = GetDisplayLabel(entry),
            FontSize = 11,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = 31,
            LineHeight = 15,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Foreground = (Brush)FindResource("InkBrush")
        };

        var stack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Top
        };
        stack.Children.Add(image);
        stack.Children.Add(label);

        var card = new Border
        {
            Height = 84,
            Margin = new Thickness(2, 3, 2, 3),
            Padding = new Thickness(4, 6, 4, 4),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(8),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Child = stack,
            ToolTip = BuildItemTooltip(entry)
        };
        ToolTipService.SetInitialShowDelay(card, 380);
        AttachItemInteractions(card, entry);
        return (card, image);
    }

    private int ComputeGridColumns()
    {
        double dpiScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        double availableDip = ContentScroller.ActualWidth > 40
            ? ContentScroller.ActualWidth - ContentScroller.Padding.Left - ContentScroller.Padding.Right
            : (Config.Width / Math.Max(0.5, dpiScale)) - 26;
        return Math.Max(1, (int)Math.Floor(availableDip / TargetGridCellWidth));
    }

    private void ContentScroller_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (activeGridContainer is null) return;
        int cols = ComputeGridColumns();
        if (activeGridContainer.Columns != cols)
            activeGridContainer.Columns = cols;
    }

    private (FrameworkElement Element, Image IconImage) BuildListItemElement(DesktopDisplayEntry entry)
    {
        var image = new Image
        {
            Width = 20,
            Height = 20,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Stretch = Stretch.Uniform
        };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);

        var cached = entry.IsDirectory
            ? icons.TryGetCached(entry.FullPath)
            : icons.TryGetCachedFileIcon(entry.FullPath);
        if (cached is not null)
            image.Source = cached;

        var row = new DockPanel { LastChildFill = true };
        row.Children.Add(image);

        if (!entry.IsDirectory && entry.FileSize > 0)
        {
            var meta = new TextBlock
            {
                Text = DirectoryBrowserService.FormatFileSize(entry.FileSize),
                FontSize = 10.5,
                Foreground = (Brush)FindResource("MutedBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            DockPanel.SetDock(meta, Dock.Right);
            row.Children.Add(meta);
        }

        var title = new TextBlock
        {
            Text = GetDisplayLabel(entry),
            FontSize = 12,
            Foreground = (Brush)FindResource("InkBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        row.Children.Add(title);

        var itemBorder = new Border
        {
            Padding = new Thickness(7, 5, 8, 5),
            Margin = new Thickness(0, 1, 0, 1),
            CornerRadius = new CornerRadius(7),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Child = row,
            ToolTip = BuildItemTooltip(entry)
        };
        ToolTipService.SetInitialShowDelay(itemBorder, 380);
        AttachItemInteractions(itemBorder, entry);
        return (itemBorder, image);
    }

    private void AttachItemInteractions(Border element, DesktopDisplayEntry entry)
    {
        element.MouseEnter += (_, _) => element.SetResourceReference(Border.BackgroundProperty, "SoftBrush");
        element.MouseLeave += (_, _) => element.Background = Brushes.Transparent;

        element.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2)
            {
                CancelItemDrag();
                e.Handled = true;
                OpenEntry(entry);
                return;
            }

            if (Config.Kind == DesktopBoxKind.DesktopCategory && AutoHideController.TryGetCursorPoint(out var pt))
            {
                draggingItemEntry = entry;
                draggingItemElement = element;
                itemDragStartCursor = pt;
                itemDragStarted = false;
                element.CaptureMouse();
                e.Handled = true;
            }
        };

        element.MouseMove += (_, e) =>
        {
            if (!ReferenceEquals(draggingItemElement, element) || draggingItemEntry is null) return;
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                CancelItemDrag();
                return;
            }

            if (AutoHideController.TryGetCursorPoint(out var pt))
            {
                int dx = pt.X - itemDragStartCursor.X;
                int dy = pt.Y - itemDragStartCursor.Y;
                if (!itemDragStarted && Math.Abs(dx) < 10 && Math.Abs(dy) < 10)
                    return;

                itemDragStarted = true;
                element.Opacity = 0.55;
                var boxBounds = NativeWindow.GetPixelBounds(this);
                if (!boxBounds.Contains(pt.X, pt.Y))
                    manager.UpdateFolderDropHover(pt, Config.Id);
                else
                    manager.ClearFolderDropHover();
            }
        };

        element.MouseLeftButtonUp += (_, e) =>
        {
            if (!ReferenceEquals(draggingItemElement, element) || draggingItemEntry is null) return;
            var droppedEntry = draggingItemEntry;
            bool wasDragging = itemDragStarted;
            CancelItemDrag();
            e.Handled = true;

            if (wasDragging && AutoHideController.TryGetCursorPoint(out var pt))
            {
                var bounds = NativeWindow.GetPixelBounds(this);
                if (!bounds.Contains(pt.X, pt.Y))
                {
                    if (!manager.TryDropEntryOnCategoryTarget(droppedEntry.FullPath, pt, Config.Id))
                        manager.DetachItemToDesktop(droppedEntry.FullPath, GetDisplayLabel(droppedEntry), pt.X - 42, pt.Y - 47);
                    RefreshContent();
                }
            }
        };

        element.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            ShowItemContextMenu(entry);
        };
    }

    private void CancelItemDrag()
    {
        manager.ClearFolderDropHover();
        if (draggingItemElement is not null)
        {
            draggingItemElement.Opacity = 1.0;
            if (draggingItemElement.IsMouseCaptured)
                draggingItemElement.ReleaseMouseCapture();
        }
        draggingItemElement = null;
        draggingItemEntry = null;
        itemDragStarted = false;
    }

    private async Task LoadIconsAsync(List<(Image Img, string Path, bool IsDir)> targets, int generation)
    {
        foreach (var (img, path, isDir) in targets)
        {
            if (generation != renderGeneration || isClosed) return;
            if (img.Source is not null) continue;

            try
            {
                var source = isDir
                    ? await icons.GetAsync(path)
                    : await icons.GetFileIconAsync(path);
                if (generation != renderGeneration || isClosed) return;
                img.Source = source;
            }
            catch (Win32Exception)
            {
            }
        }
    }

    private void OpenEntry(DesktopDisplayEntry entry)
    {
        // FolderPortal 内双击子目录直接在盒内下钻浏览
        if (Config.Kind == DesktopBoxKind.FolderPortal && entry.IsDirectory && Directory.Exists(entry.FullPath))
        {
            activeSubDirectory = entry.FullPath;
            SetupFolderWatcher();
            RefreshContent();
            return;
        }

        if (entry.LinkedBookmark is not null)
        {
            _ = controller.LaunchAsync(entry.LinkedBookmark);
            return;
        }

        try
        {
            BookmarkLauncher.Open(new Bookmark { Name = entry.Name, Path = entry.FullPath });
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            MessageBox.Show(
                T($"无法打开“{entry.Name}”：{ex.Message}", $"Could not open \"{entry.Name}\": {ex.Message}"),
                "PinDock",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void ShowItemContextMenu(DesktopDisplayEntry entry)
    {
        var menu = new ContextMenu();

        var miOpen = new MenuItem { Header = T("打开", "Open") };
        miOpen.Click += (_, _) => OpenEntry(entry);
        menu.Items.Add(miOpen);

        if (entry.IsDirectory && Config.Kind == DesktopBoxKind.FolderPortal)
        {
            var miOpenInExplorer = new MenuItem { Header = T("在资源管理器中打开", "Open in Explorer") };
            miOpenInExplorer.Click += (_, _) => OpenPathInExplorer(entry.FullPath, selectItem: false);
            menu.Items.Add(miOpenInExplorer);
        }
        else if (!PackagedApps.IsPackagedPath(entry.FullPath))
        {
            var miReveal = new MenuItem { Header = T("打开文件所在位置", "Reveal in Explorer") };
            miReveal.Click += (_, _) => OpenPathInExplorer(entry.FullPath, selectItem: true);
            menu.Items.Add(miReveal);
        }

        menu.Items.Add(new Separator());

        var miPin = new MenuItem { Header = T("固定到 PinDock 悬浮栏", "Pin to PinDock") };
        miPin.Click += (_, _) => controller.AddPaths([entry.FullPath]);
        menu.Items.Add(miPin);

        var miCopyPath = new MenuItem { Header = T("复制路径", "Copy Path") };
        miCopyPath.Click += (_, _) => TrySetClipboardText(entry.FullPath);
        menu.Items.Add(miCopyPath);

        if (Config.Kind == DesktopBoxKind.Collection && string.IsNullOrWhiteSpace(Config.LinkedGroupName))
        {
            menu.Items.Add(new Separator());
            var miRemove = new MenuItem { Header = T("从盒子中移除（不删除原文件）", "Remove from box (keeps file)") };
            miRemove.Click += (_, _) =>
            {
                Config.Items.RemoveAll(i => string.Equals(i.Path, entry.FullPath, StringComparison.OrdinalIgnoreCase));
                manager.Save();
                RefreshContent();
            };
            menu.Items.Add(miRemove);
        }
        else if ((Config.Kind is DesktopBoxKind.FolderPortal or DesktopBoxKind.DesktopCategory) &&
                 (File.Exists(entry.FullPath) || Directory.Exists(entry.FullPath)))
        {
            menu.Items.Add(new Separator());
            if (Config.Kind == DesktopBoxKind.DesktopCategory)
            {
                var miDetach = new MenuItem { Header = T("移出到桌面独立显示（放弃整理）", "Release to desktop (stop organizing)") };
                miDetach.Click += (_, _) =>
                {
                    var b = NativeWindow.GetPixelBounds(this);
                    manager.DetachItemToDesktop(entry.FullPath, GetDisplayLabel(entry), b.X + b.Width + 16, b.Y);
                    RefreshContent();
                };
                menu.Items.Add(miDetach);
            }

            var miRecycle = new MenuItem { Header = T("移至回收站", "Move to Recycle Bin") };
            miRecycle.Click += (_, _) => RecycleEntryWithConfirm(entry);
            menu.Items.Add(miRecycle);
        }

        menu.PlacementTarget = this;
        menu.IsOpen = true;
    }

    private async void RecycleEntryWithConfirm(DesktopDisplayEntry entry)
    {
        string prompt = T(
            $"确定将“{entry.Name}”移至回收站吗？",
            $"Move \"{entry.Name}\" to the Recycle Bin?");
        if (MessageBox.Show(prompt, "PinDock", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        try
        {
            await DesktopSystemIconsService.SendToRecycleBinAsync(entry.FullPath);
            DirectoryBrowserService.InvalidateCache(Path.GetDirectoryName(entry.FullPath));
            if (IsLoaded)
                RefreshContent();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            MessageBox.Show(
                T($"移至回收站失败：{ex.Message}", $"Failed to move to Recycle Bin: {ex.Message}"),
                "PinDock",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void ShowBoxOptionsMenu()
    {
        var menu = new ContextMenu();

        if (Config.Kind == DesktopBoxKind.FolderPortal)
        {
            var miOpenDir = new MenuItem { Header = T("在资源管理器中打开目录", "Open folder in Explorer") };
            miOpenDir.Click += (_, _) => OpenPathInExplorer(GetEffectiveFolderPath(), selectItem: false);
            menu.Items.Add(miOpenDir);
        }
        else if (Config.Kind == DesktopBoxKind.Collection && string.IsNullOrWhiteSpace(Config.LinkedGroupName))
        {
            var miAddFiles = new MenuItem { Header = T("添加文件 / 应用…", "Add files / apps…") };
            miAddFiles.Click += (_, _) => AddFilesToCollectionInteractive();
            menu.Items.Add(miAddFiles);

            var miAddFolder = new MenuItem { Header = T("添加文件夹…", "Add folder…") };
            miAddFolder.Click += (_, _) => AddFolderToCollectionInteractive();
            menu.Items.Add(miAddFolder);
        }

        var miToFolderIcon = new MenuItem { Header = T("收起为微缩文件夹", "Collapse to mini folder") };
        miToFolderIcon.Click += (_, _) => manager.SetBoxDisplayStyle(Config.Id, DesktopBoxDisplayStyle.FolderIcon);
        menu.Items.Add(miToFolderIcon);

        menu.Items.Add(new Separator());

        var miRename = new MenuItem { Header = T("重命名盒子…", "Rename box…") };
        miRename.Click += (_, _) => RenameBoxInteractive();
        menu.Items.Add(miRename);

        if (Config.Kind is DesktopBoxKind.FolderPortal or DesktopBoxKind.DesktopCategory)
        {
            var miSort = new MenuItem { Header = T("排序方式", "Sort by") };
            AddSortChoice(miSort, DirectorySortMode.NameAsc, T("名称 A → Z", "Name A → Z"));
            AddSortChoice(miSort, DirectorySortMode.NameDesc, T("名称 Z → A", "Name Z → A"));
            AddSortChoice(miSort, DirectorySortMode.ModifiedDesc, T("修改时间（最新）", "Modified (Newest)"));
            AddSortChoice(miSort, DirectorySortMode.CreatedDesc, T("创建时间（最新）", "Created (Newest)"));
            menu.Items.Add(miSort);
        }

        var miOpacity = new MenuItem { Header = T("背景透明度", "Opacity") };
        foreach (double pct in new[] { 0.50, 0.70, 0.85, 0.94, 1.00 })
        {
            var item = new MenuItem
            {
                Header = $"{(int)Math.Round(pct * 100)}%",
                IsChecked = Math.Abs(Config.Opacity - pct) < 0.04
            };
            double target = pct;
            item.Click += (_, _) =>
            {
                Config.Opacity = target;
                ApplyVisualChrome();
                manager.Save();
            };
            miOpacity.Items.Add(item);
        }
        menu.Items.Add(miOpacity);

        var miLock = new MenuItem
        {
            Header = T("锁定位置与大小", "Lock position & size"),
            IsChecked = Config.Locked
        };
        miLock.Click += (_, _) =>
        {
            Config.Locked = !Config.Locked;
            ApplyVisualChrome();
            manager.Save();
        };
        menu.Items.Add(miLock);

        var miRefresh = new MenuItem { Header = T("立即刷新", "Refresh now") };
        miRefresh.Click += (_, _) =>
        {
            DirectoryBrowserService.InvalidateCache();
            RefreshContent();
        };
        menu.Items.Add(miRefresh);

        menu.Items.Add(new Separator());

        var miHide = new MenuItem { Header = T("隐藏此盒子", "Hide box") };
        miHide.Click += (_, _) => manager.SetBoxVisible(Config.Id, false);
        menu.Items.Add(miHide);

        var miDelete = new MenuItem { Header = T("删除此盒子（不删除原文件）", "Delete box (keeps files)") };
        miDelete.Click += (_, _) =>
        {
            string confirm = T(
                $"确定移除桌面盒子“{TxtTitle.Text}”吗？不会删除磁盘上的任何原文件。",
                $"Remove desktop box \"{TxtTitle.Text}\"? Your actual files will not be deleted.");
            if (MessageBox.Show(confirm, "PinDock", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                manager.RemoveBox(Config.Id);
        };
        menu.Items.Add(miDelete);

        menu.PlacementTarget = BtnMore;
        menu.IsOpen = true;
    }

    private void AddSortChoice(MenuItem parent, DirectorySortMode mode, string label)
    {
        var item = new MenuItem
        {
            Header = label,
            IsChecked = Config.SortMode == mode
        };
        item.Click += (_, _) =>
        {
            Config.SortMode = mode;
            manager.Save();
            RefreshContent();
        };
        parent.Items.Add(item);
    }

    private void RenameBoxInteractive()
    {
        var prompt = new PromptDialog(
            T("重命名桌面盒子", "Rename Desktop Box"),
            T("请输入新的盒子名称：", "Enter a new box title:"),
            Config.Title);
        if (prompt.ShowDialog() == true && !string.IsNullOrWhiteSpace(prompt.Result))
        {
            Config.Title = prompt.Result.Trim();
            ApplyVisualChrome();
            manager.Save();
            manager.NotifyStateChanged();
        }
    }

    private void AddFilesToCollectionInteractive()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = T("选择要加入盒子的文件或应用", "Select files or apps to add"),
            Multiselect = true,
            DereferenceLinks = false
        };
        if (dialog.ShowDialog() == true)
            AddItemsToCollection(dialog.FileNames);
    }

    private void AddFolderToCollectionInteractive()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = T("选择要加入盒子的文件夹", "Select folders to add"),
            Multiselect = true
        };
        if (dialog.ShowDialog() == true)
            AddItemsToCollection(dialog.FolderNames);
    }

    private void AddItemsToCollection(IEnumerable<string> paths)
    {
        bool changed = false;
        foreach (string raw in paths)
        {
            string p = raw.Trim();
            if (p.Length == 0) continue;
            if (Config.Items.Any(i => string.Equals(i.Path, p, StringComparison.OrdinalIgnoreCase)))
                continue;
            Config.Items.Add(new DesktopBoxItem
            {
                Name = BookmarkEditor.SuggestDisplayName(p),
                Path = p
            });
            changed = true;
        }

        if (changed)
        {
            manager.Save();
            RefreshContent();
            manager.NotifyStateChanged();
        }
    }

    private void HeaderBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource as DependencyObject, HeaderBar))
            return;

        if (e.ClickCount == 2)
        {
            e.Handled = true;
            ToggleCollapsed();
            return;
        }

        if (Config.Locked)
            return;

        if (AutoHideController.TryGetCursorPoint(out var cursor))
        {
            isDraggingHeader = true;
            dragStartCursor = cursor;
            dragStartBounds = NativeWindow.GetPixelBounds(this);
            HeaderBar.CaptureMouse();
            e.Handled = true;
        }
    }

    private void HeaderBar_MouseMove(object sender, MouseEventArgs e)
    {
        if (!isDraggingHeader) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndHeaderDrag();
            return;
        }

        if (AutoHideController.TryGetCursorPoint(out var cursor))
        {
            double nextX = dragStartBounds.X + (cursor.X - dragStartCursor.X);
            double nextY = dragStartBounds.Y + (cursor.Y - dragStartCursor.Y);
            NativeWindow.MoveTo(this, nextX, nextY);
        }
    }

    private void HeaderBar_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (isDraggingHeader)
        {
            EndHeaderDrag();
            e.Handled = true;
        }
    }

    private void EndHeaderDrag()
    {
        isDraggingHeader = false;
        HeaderBar.ReleaseMouseCapture();

        var bounds = NativeWindow.GetPixelBounds(this);
        var monitors = MonitorQuery.All();
        var hitMon = monitors.FirstOrDefault(m => m.Bounds.Contains(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2))
                     ?? monitors.FirstOrDefault(m => m.IsPrimary);

        Config.X = Math.Round(bounds.X);
        Config.Y = Math.Round(bounds.Y);
        Config.MonitorDeviceName = hitMon?.DeviceName;
        ApplyBoundsFromConfig();
        manager.Save();
    }

    private void HeaderBar_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        ShowBoxOptionsMenu();
    }

    private void BtnToggleView_Click(object sender, RoutedEventArgs e)
    {
        Config.ViewMode = Config.ViewMode == DesktopBoxViewMode.Grid
            ? DesktopBoxViewMode.List
            : DesktopBoxViewMode.Grid;
        manager.Save();
        RefreshContent();
    }

    private void BtnCollapse_Click(object sender, RoutedEventArgs e) => ToggleCollapsed();

    private void BtnMore_Click(object sender, RoutedEventArgs e) => ShowBoxOptionsMenu();

    private void BtnNavBack_Click(object sender, RoutedEventArgs e)
    {
        if (Config.Kind != DesktopBoxKind.FolderPortal || string.IsNullOrWhiteSpace(activeSubDirectory))
            return;

        string root = NormalizeDir(Config.FolderPath);
        string current = NormalizeDir(activeSubDirectory);
        string? parent = Directory.GetParent(current)?.FullName;

        if (string.IsNullOrWhiteSpace(parent) ||
            string.Equals(NormalizeDir(parent), root, StringComparison.OrdinalIgnoreCase) ||
            !NormalizeDir(parent).StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            activeSubDirectory = null;
        }
        else
        {
            activeSubDirectory = parent;
        }

        SetupFolderWatcher();
        RefreshContent();
    }

    private void ToggleCollapsed()
    {
        Config.Collapsed = !Config.Collapsed;
        ApplyVisualChrome();
        ApplyBoundsFromConfig();
        manager.Save();
    }

    private void ResizeRight_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (Config.Locked || Config.Collapsed) return;
        double scaleX = VisualTreeHelper.GetDpi(this).DpiScaleX;
        ResizeWindowByPixels(e.HorizontalChange * scaleX, 0);
    }

    private void ResizeBottom_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (Config.Locked || Config.Collapsed) return;
        double scaleY = VisualTreeHelper.GetDpi(this).DpiScaleY;
        ResizeWindowByPixels(0, e.VerticalChange * scaleY);
    }

    private void ResizeCorner_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (Config.Locked || Config.Collapsed) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        ResizeWindowByPixels(e.HorizontalChange * dpi.DpiScaleX, e.VerticalChange * dpi.DpiScaleY);
    }

    private void ResizeWindowByPixels(double deltaX, double deltaY)
    {
        var current = NativeWindow.GetPixelBounds(this);
        double nextW = Math.Max(DesktopBoxConfig.MinWidth, current.Width + deltaX);
        double nextH = Math.Max(DesktopBoxConfig.MinHeight, current.Height + deltaY);
        NativeWindow.SetBounds(this, new ScreenRect(current.X, current.Y, nextW, nextH));
    }

    private void Resize_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        var current = NativeWindow.GetPixelBounds(this);
        Config.Width = Math.Round(Math.Max(DesktopBoxConfig.MinWidth, current.Width));
        Config.Height = Math.Round(Math.Max(DesktopBoxConfig.MinHeight, current.Height));
        ApplyBoundsFromConfig();
        manager.Save();
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        e.Effects = Config.Kind switch
        {
            DesktopBoxKind.Collection => DragDropEffects.Link,
            DesktopBoxKind.DesktopCategory when manager.Workspace.NativeHybridMode &&
                e.Data.GetData(DataFormats.FileDrop) is string[] desktopPaths &&
                DesktopBoxManager.ContainsDesktopPaths(desktopPaths) => DragDropEffects.Link,
            DesktopBoxKind.FolderPortal when Directory.Exists(GetEffectiveFolderPath()) =>
                (e.KeyStates & DragDropKeyStates.ControlKey) != 0 ? DragDropEffects.Copy : DragDropEffects.Move,
            _ => DragDropEffects.None
        };
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetData(DataFormats.FileDrop) is not string[] droppedPaths || droppedPaths.Length == 0)
            return;

        e.Handled = true;

        if (Config.Kind == DesktopBoxKind.DesktopCategory && manager.Workspace.NativeHybridMode)
        {
            manager.ManageDroppedDesktopPaths(droppedPaths, Config.Id);
            return;
        }

        if (Config.Kind == DesktopBoxKind.Collection)
        {
            if (!string.IsNullOrWhiteSpace(Config.LinkedGroupName))
            {
                controller.AddPathsToGroup(droppedPaths, Config.LinkedGroupName);
                RefreshContent();
            }
            else
            {
                AddItemsToCollection(droppedPaths);
            }
            return;
        }

        if (Config.Kind == DesktopBoxKind.FolderPortal)
        {
            string targetDir = GetEffectiveFolderPath();
            if (!Directory.Exists(targetDir)) return;
            bool forceCopy = (e.KeyStates & DragDropKeyStates.ControlKey) != 0;
            TransferPathsIntoDirectory(droppedPaths, targetDir, forceCopy);
        }
    }

    private void TransferPathsIntoDirectory(string[] sourcePaths, string targetDir, bool forceCopy)
    {
        string normalizedTarget = NormalizeDir(targetDir);
        bool anyChanged = false;

        foreach (string src in sourcePaths)
        {
            if (string.IsNullOrWhiteSpace(src)) continue;
            string name = Path.GetFileName(src.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(name)) continue;

            string dest = Path.Combine(targetDir, name);
            if (string.Equals(NormalizeDir(src), NormalizeDir(dest), StringComparison.OrdinalIgnoreCase))
                continue;

            bool sameRoot = string.Equals(Path.GetPathRoot(src), Path.GetPathRoot(dest), StringComparison.OrdinalIgnoreCase);
            bool move = !forceCopy && sameRoot;

            try
            {
                if (Directory.Exists(src))
                {
                    if (normalizedTarget.StartsWith(NormalizeDir(src) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (move)
                        Microsoft.VisualBasic.FileIO.FileSystem.MoveDirectory(src, dest, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs);
                    else
                        Microsoft.VisualBasic.FileIO.FileSystem.CopyDirectory(src, dest, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs);
                    anyChanged = true;
                }
                else if (File.Exists(src))
                {
                    if (move)
                        Microsoft.VisualBasic.FileIO.FileSystem.MoveFile(src, dest, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs);
                    else
                        Microsoft.VisualBasic.FileIO.FileSystem.CopyFile(src, dest, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs);
                    anyChanged = true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                MessageBox.Show(
                    T($"无法处理“{name}”：{ex.Message}", $"Could not transfer \"{name}\": {ex.Message}"),
                    "PinDock",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        if (anyChanged)
        {
            DirectoryBrowserService.InvalidateCache(targetDir);
            RefreshContent();
        }
    }

    private void SetupFolderWatcher()
    {
        DisposeFolderWatcher();
        if (Config.Kind != DesktopBoxKind.FolderPortal) return;

        string dir = GetEffectiveFolderPath();
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;

        try
        {
            var watcher = new FileSystemWatcher(dir)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true
            };
            FileSystemEventHandler onChanged = (_, _) => ScheduleFolderRefresh();
            RenamedEventHandler onRenamed = (_, _) => ScheduleFolderRefresh();
            watcher.Created += onChanged;
            watcher.Deleted += onChanged;
            watcher.Changed += onChanged;
            watcher.Renamed += onRenamed;
            folderWatcher = watcher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
    }

    private void ScheduleFolderRefresh()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsLoaded) return;
            folderRefreshTimer.Stop();
            folderRefreshTimer.Start();
        });
    }

    private void DisposeFolderWatcher()
    {
        if (folderWatcher is null) return;
        folderWatcher.EnableRaisingEvents = false;
        folderWatcher.Dispose();
        folderWatcher = null;
    }

    private string GetEffectiveFolderPath() =>
        !string.IsNullOrWhiteSpace(activeSubDirectory) ? activeSubDirectory : Config.FolderPath;

    private double GetCollapsedPixelHeight() =>
        Math.Round(CollapsedPixelHeight * VisualTreeHelper.GetDpi(this).DpiScaleY);

    private string GetDefaultTitle() => Config.Kind switch
    {
        DesktopBoxKind.FolderPortal => BookmarkEditor.SuggestDisplayName(Config.FolderPath),
        DesktopBoxKind.DesktopCategory => DesktopOrganizerService.GetCategoryTitle(
            Config.Category,
            controller.Data.Settings.IsEnglish,
            manager.Workspace.SmartAppCategorization),
        _ => !string.IsNullOrWhiteSpace(Config.LinkedGroupName)
            ? Config.LinkedGroupName
            : T("收藏盒子", "Collection Box")
    };

    private static string GetDisplayLabel(DesktopDisplayEntry entry)
    {
        if (!entry.IsDirectory && entry.Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            return Path.GetFileNameWithoutExtension(entry.Name);
        if (!entry.IsDirectory && entry.Name.EndsWith(".url", StringComparison.OrdinalIgnoreCase))
            return Path.GetFileNameWithoutExtension(entry.Name);
        return entry.Name;
    }

    private static string BuildItemTooltip(DesktopDisplayEntry entry)
    {
        if (entry.FileSize > 0 && entry.LastWriteTime != DateTime.MinValue)
            return $"{entry.Name}\n{entry.FullPath}\n{DirectoryBrowserService.FormatFileSize(entry.FileSize)} · {entry.LastWriteTime:yyyy-MM-dd HH:mm}";
        return $"{entry.Name}\n{entry.FullPath}";
    }

    private static void OpenPathInExplorer(string path, bool selectItem)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (selectItem && (File.Exists(path) || Directory.Exists(path)))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else if (Directory.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
        }
    }

    private static void TrySetClipboardText(string text)
    {
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.ExternalException) { }
    }

    private static string NormalizeDir(string path) =>
        path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static bool IsInsideButton(DependencyObject? source, DependencyObject boundary)
    {
        for (var node = source; node is not null && !ReferenceEquals(node, boundary); node = VisualTreeHelper.GetParent(node))
        {
            if (node is Button) return true;
        }
        return false;
    }

    private string T(string zh, string en) => I18n.T(controller.Data.Settings, zh, en);
}
