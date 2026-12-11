using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace PinDock.Desktop;

/// <summary>
/// 手机文件夹图标点击后的现代毛玻璃展开浮窗：
/// 支持即时搜索、单击打开应用，以及按住图标拖出弹窗松手直接脱离整理放到桌面独立显示。
/// </summary>
public partial class DesktopFolderFlyoutWindow : Window
{
    private readonly DesktopBoxManager manager;
    private readonly AppController controller;
    private readonly ShellIconService icons;

    private DesktopBoxConfig? currentConfig;
    public DesktopBoxConfig? CurrentConfig => currentConfig;
    private List<DesktopDisplayEntry> allEntries = [];
    private int renderGeneration;
    private bool isContextMenuOpen;

    // 拖出图标到桌面的状态
    private DesktopDisplayEntry? draggingEntry;
    private FrameworkElement? dragCaptureElement;
    private (int X, int Y) dragStartCursor;
    private bool dragStarted;

    public DesktopFolderFlyoutWindow(DesktopBoxManager manager, AppController controller, ShellIconService icons)
    {
        this.manager = manager;
        this.controller = controller;
        this.icons = icons;

        InitializeComponent();
        NativeWindow.HideFromAltTab(this);
        SourceInitialized += (_, _) => NativeWindow.EnableHardwareRoundedCorners(this);
    }

    public void OpenForBox(DesktopBoxConfig config, ScreenRect anchorPixelBounds)
    {
        currentConfig = config;
        SearchBox.Text = "";
        SearchPlaceholder.Visibility = Visibility.Visible;
        TxtPinAsBox.Text = T("展开为盒子", "Expand as Box");
        SearchPlaceholder.Text = T("输入名称快速筛选…", "Filter items…");
        ResetFooterTip();

        NativeWindow.MoveTo(this, -32000, 0);
        Show();
        ReloadEntries();
        UpdateLayout();
        PositionNearAnchor(anchorPixelBounds);
        Activate();
    }

    public void RefreshIfOpenFor(Guid boxId)
    {
        if (!IsVisible || currentConfig is null || currentConfig.Id != boxId)
            return;
        ReloadEntries();
    }

    private void ReloadEntries()
    {
        if (currentConfig is null) return;
        TxtTitle.Text = string.IsNullOrWhiteSpace(currentConfig.Title)
            ? DesktopOrganizerService.GetCategoryTitle(currentConfig.Category, controller.Data.Settings.IsEnglish, manager.Workspace.SmartAppCategorization)
            : currentConfig.Title;
        allEntries = manager.ResolveBoxEntries(currentConfig);
        RenderFilteredEntries();
    }

    private void RenderFilteredEntries()
    {
        string q = SearchBox.Text.Trim();
        var filtered = string.IsNullOrEmpty(q)
            ? allEntries
            : allEntries.Where(e => e.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        TxtCount.Text = filtered.Count.ToString();
        ItemsGrid.Children.Clear();

        if (filtered.Count == 0)
        {
            TxtEmpty.Text = string.IsNullOrEmpty(q)
                ? T("此文件夹暂无项目", "Folder is empty")
                : T("没有找到匹配的应用或文件", "No matching items");
            TxtEmpty.Visibility = Visibility.Visible;
            return;
        }

        TxtEmpty.Visibility = Visibility.Collapsed;
        int gen = ++renderGeneration;
        var pending = new List<(Image Img, string Path, bool IsDir)>(filtered.Count);

        foreach (var entry in filtered)
        {
            var (card, img) = BuildItemCard(entry);
            ItemsGrid.Children.Add(card);
            pending.Add((img, entry.FullPath, entry.IsDirectory));
        }

        FlyoutScroller.ScrollToTop();
        _ = LoadIconsAsync(pending, gen);
    }

    private (Border Card, Image Icon) BuildItemCard(DesktopDisplayEntry entry)
    {
        var img = new Image
        {
            Width = 36,
            Height = 36,
            Margin = new Thickness(0, 2, 0, 5),
            Stretch = Stretch.Uniform
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

        var cached = entry.IsDirectory
            ? icons.TryGetCached(entry.FullPath)
            : icons.TryGetCachedFileIcon(entry.FullPath);
        if (cached is not null)
            img.Source = cached;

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
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        stack.Children.Add(img);
        stack.Children.Add(label);

        var card = new Border
        {
            Height = 86,
            Margin = new Thickness(2, 3, 2, 3),
            Padding = new Thickness(4, 6, 4, 4),
            CornerRadius = new CornerRadius(10),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Child = stack,
            ToolTip = $"{entry.Name}\n{entry.FullPath}"
        };
        ToolTipService.SetInitialShowDelay(card, 360);

        card.MouseEnter += (_, _) => card.SetResourceReference(Border.BackgroundProperty, "SoftBrush");
        card.MouseLeave += (_, _) => card.Background = Brushes.Transparent;

        card.MouseLeftButtonDown += (_, e) =>
        {
            if (AutoHideController.TryGetCursorPoint(out var pt))
            {
                draggingEntry = entry;
                dragCaptureElement = card;
                dragStartCursor = pt;
                dragStarted = false;
                card.CaptureMouse();
                e.Handled = true;
            }
        };

        card.MouseMove += (_, e) =>
        {
            if (!ReferenceEquals(dragCaptureElement, card) || draggingEntry is null) return;
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                EndCardDrag(cancelled: true);
                return;
            }

            if (AutoHideController.TryGetCursorPoint(out var pt))
            {
                int dx = pt.X - dragStartCursor.X;
                int dy = pt.Y - dragStartCursor.Y;
                if (!dragStarted && Math.Abs(dx) < 10 && Math.Abs(dy) < 10)
                    return;

                dragStarted = true;
                var winBounds = NativeWindow.GetPixelBounds(this);
                bool outside = !winBounds.Contains(pt.X, pt.Y);
                if (outside && CanDetachEntry())
                {
                    var hoveredFolder = manager.UpdateFolderDropHover(pt, currentConfig?.Id);
                    if (hoveredFolder is not null && hoveredFolder.Kind == DesktopBoxKind.DesktopCategory)
                    {
                        string folderName = string.IsNullOrWhiteSpace(hoveredFolder.Title)
                            ? DesktopOrganizerService.GetCategoryTitle(hoveredFolder.Category, controller.Data.Settings.IsEnglish, manager.Workspace.SmartAppCategorization)
                            : hoveredFolder.Title;
                        TxtFooterTip.Text = T(
                            $"松手将“{GetDisplayLabel(draggingEntry)}”移入“{folderName}”",
                            $"Drop to move \"{GetDisplayLabel(draggingEntry)}\" into \"{folderName}\"");
                    }
                    else
                    {
                        TxtFooterTip.Text = T(
                            $"松手将“{GetDisplayLabel(draggingEntry)}”放到桌面独立显示（放弃整理管理）",
                            $"Drop here to place \"{GetDisplayLabel(draggingEntry)}\" directly on desktop");
                    }
                    TxtFooterTip.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
                }
                else
                {
                    manager.ClearFolderDropHover();
                    TxtFooterTip.Text = T(
                        "继续拖到弹窗外面松手，即可移出到桌面独立显示",
                        "Drag outside this popup to release onto the desktop");
                    TxtFooterTip.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                }
            }
        };

        card.MouseLeftButtonUp += (_, e) =>
        {
            if (!ReferenceEquals(dragCaptureElement, card) || draggingEntry is null) return;
            e.Handled = true;
            EndCardDrag(cancelled: false);
        };

        card.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            ShowItemMenu(entry, card);
        };

        return (card, img);
    }

    private void EndCardDrag(bool cancelled)
    {
        var entry = draggingEntry;
        var el = dragCaptureElement;
        bool wasDragging = dragStarted;

        draggingEntry = null;
        dragCaptureElement = null;
        dragStarted = false;
        el?.ReleaseMouseCapture();
        manager.ClearFolderDropHover();
        ResetFooterTip();

        if (cancelled || entry is null)
            return;

        if (wasDragging)
        {
            if (CanDetachEntry() && currentConfig is not null && AutoHideController.TryGetCursorPoint(out var pt))
            {
                var winBounds = NativeWindow.GetPixelBounds(this);
                if (!winBounds.Contains(pt.X, pt.Y))
                {
                    if (!manager.TryDropEntryOnCategoryTarget(entry.FullPath, pt, currentConfig.Id))
                        manager.DetachItemToDesktop(entry.FullPath, GetDisplayLabel(entry), pt.X - 42, pt.Y - 47);
                    ReloadEntries();
                }
            }
            return;
        }

        // 未拖拽的普通单击：直接启动应用并收起浮窗（手机文件夹体验）
        Hide();
        LaunchEntry(entry);
    }

    private bool CanDetachEntry() =>
        currentConfig is not null && currentConfig.Kind == DesktopBoxKind.DesktopCategory;

    private void ShowItemMenu(DesktopDisplayEntry entry, FrameworkElement anchor)
    {
        var menu = new ContextMenu();
        menu.Opened += (_, _) => isContextMenuOpen = true;
        menu.Closed += (_, _) => isContextMenuOpen = false;

        var miOpen = new MenuItem { Header = T("打开", "Open") };
        miOpen.Click += (_, _) =>
        {
            Hide();
            LaunchEntry(entry);
        };
        menu.Items.Add(miOpen);

        if (CanDetachEntry())
        {
            var miDetach = new MenuItem { Header = T("移出到桌面独立显示（放弃整理）", "Release to desktop (stop organizing)") };
            miDetach.Click += (_, _) =>
            {
                var bounds = NativeWindow.GetPixelBounds(this);
                manager.DetachItemToDesktop(entry.FullPath, GetDisplayLabel(entry), bounds.X + bounds.Width + 14, bounds.Y + 14);
                ReloadEntries();
            };
            menu.Items.Add(miDetach);
        }
        else if (currentConfig is not null &&
                 currentConfig.Kind == DesktopBoxKind.Collection &&
                 string.IsNullOrWhiteSpace(currentConfig.LinkedGroupName))
        {
            var miRemove = new MenuItem { Header = T("从收藏盒子中移除（不删除原文件）", "Remove from box (keeps file)") };
            miRemove.Click += (_, _) =>
            {
                currentConfig.Items.RemoveAll(i => string.Equals(i.Path, entry.FullPath, StringComparison.OrdinalIgnoreCase));
                manager.Save();
                manager.RefreshCollectionBoxes();
                ReloadEntries();
            };
            menu.Items.Add(miRemove);
        }

        if (!PackagedApps.IsPackagedPath(entry.FullPath))
        {
            var miReveal = new MenuItem { Header = T("打开文件所在位置", "Reveal in Explorer") };
            miReveal.Click += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{entry.FullPath}\"") { UseShellExecute = true }); }
                catch (Win32Exception) { }
            };
            menu.Items.Add(miReveal);
        }

        menu.Items.Add(new Separator());

        var miPin = new MenuItem { Header = T("固定到 PinDock 悬浮栏", "Pin to PinDock") };
        miPin.Click += (_, _) => controller.AddPaths([entry.FullPath]);
        menu.Items.Add(miPin);

        menu.PlacementTarget = anchor;
        menu.IsOpen = true;
    }

    private void LaunchEntry(DesktopDisplayEntry entry)
    {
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

    private async Task LoadIconsAsync(List<(Image Img, string Path, bool IsDir)> targets, int generation)
    {
        foreach (var (img, path, isDir) in targets)
        {
            if (generation != renderGeneration || !IsVisible) return;
            if (img.Source is not null) continue;
            try
            {
                var src = isDir ? await icons.GetAsync(path) : await icons.GetFileIconAsync(path);
                if (generation != renderGeneration || !IsVisible) return;
                img.Source = src;
            }
            catch (Win32Exception)
            {
            }
        }
    }

    private void PositionNearAnchor(ScreenRect anchor)
    {
        var monitors = MonitorQuery.All();
        var mon = monitors.FirstOrDefault(m => m.Bounds.Contains(anchor.X + anchor.Width / 2, anchor.Y + anchor.Height / 2))
                  ?? monitors.FirstOrDefault(m => m.IsPrimary)
                  ?? monitors[0];

        var actual = NativeWindow.GetPixelBounds(this);
        var dpi = VisualTreeHelper.GetDpi(this);
        var work = DesktopOrganizerService.GetSafeDesktopWorkArea(
            mon.WorkingArea, controller.Data.Settings, dpi.DpiScaleX, dpi.DpiScaleY);
        double w = actual.Width > 0 ? actual.Width : Width * dpi.DpiScaleX;
        double h = actual.Height > 0 ? actual.Height : Height * dpi.DpiScaleY;

        double x, y;
        bool openBelow = manager.EffectiveFolderAnchor == DesktopFolderAnchor.Top ||
                         (anchor.Y - work.Y < 80 * dpi.DpiScaleY &&
                          anchor.X > work.X + 160 * dpi.DpiScaleX &&
                          anchor.X + anchor.Width < work.X + work.Width - 160 * dpi.DpiScaleX);
        bool openAbove = !openBelow && (manager.EffectiveFolderAnchor == DesktopFolderAnchor.Bottom ||
                         (work.Y + work.Height - (anchor.Y + anchor.Height) < 80 * dpi.DpiScaleY &&
                          anchor.X > work.X + 160 * dpi.DpiScaleX &&
                          anchor.X + anchor.Width < work.X + work.Width - 160 * dpi.DpiScaleX));

        if (openBelow)
        {
            // 顶部停靠时：水平居中于图标正下方展开
            x = anchor.X + (anchor.Width - w) / 2.0;
            y = anchor.Y + anchor.Height + 10;
            if (y + h > work.Y + work.Height - 10)
                y = anchor.Y - h - 10;
        }
        else if (openAbove)
        {
            // 底部停靠时：水平居中于图标正上方展开
            x = anchor.X + (anchor.Width - w) / 2.0;
            y = anchor.Y - h - 10;
            if (y < work.Y + 10)
                y = anchor.Y + anchor.Height + 10;
        }
        else
        {
            // 右侧停靠优先向左展开，左侧停靠优先向右展开
            bool preferLeft = (anchor.X + anchor.Width / 2.0) > (work.X + work.Width / 2.0);
            x = preferLeft ? (anchor.X - w - 10) : (anchor.X + anchor.Width + 10);
            if (x < work.X + 10)
                x = anchor.X + anchor.Width + 10;
            else if (x + w > work.X + work.Width - 10)
                x = anchor.X - w - 10;
            y = anchor.Y - 12;
        }

        x = Math.Clamp(x, work.X + 10, Math.Max(work.X + 10, work.X + work.Width - w - 10));
        y = Math.Clamp(y, work.Y + 10, Math.Max(work.Y + 10, work.Y + work.Height - h - 10));
        NativeWindow.MoveTo(this, Math.Round(x), Math.Round(y));
    }

    private void ResetFooterTip()
    {
        TxtFooterTip.Text = CanDetachEntry()
            ? T("单击打开应用 · 按住图标拖到弹窗外可独立放到桌面（放弃整理）", "Click to open · Drag item outside to place directly on desktop")
            : T("单击打开应用 · 右键查看更多操作", "Click to open · Right-click for more options");
        TxtFooterTip.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        RenderFilteredEntries();
    }

    private void BtnPinAsBox_Click(object sender, RoutedEventArgs e)
    {
        if (currentConfig is null) return;
        Guid id = currentConfig.Id;
        Hide();
        manager.SetBoxDisplayStyle(id, DesktopBoxDisplayStyle.ExpandedBox);
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Hide();

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (isContextMenuOpen || dragStarted)
            return;
        Hide();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (!string.IsNullOrEmpty(SearchBox.Text))
                SearchBox.Text = "";
            else
                Hide();
            e.Handled = true;
        }
    }

    private static string GetDisplayLabel(DesktopDisplayEntry entry)
    {
        if (!entry.IsDirectory && (entry.Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ||
                                   entry.Name.EndsWith(".url", StringComparison.OrdinalIgnoreCase)))
            return Path.GetFileNameWithoutExtension(entry.Name);
        return entry.Name;
    }

    private string T(string zh, string en) => I18n.T(controller.Data.Settings, zh, en);
}
