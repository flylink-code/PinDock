using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace PinDock.Desktop;

/// <summary>
/// 手机桌面文件夹形态的桌面收纳图标（2×2 真实缩略图 + 数量角标，单击展开浮窗，拖拽调整桌面位置）。
/// </summary>
public partial class DesktopFolderIconWindow : Window, IDesktopSelectableIcon
{
    private static readonly Brush HoverFill = CreateFrozenBrush(Color.FromArgb(56, 255, 255, 255));
    private static readonly Brush HoverStroke = CreateFrozenBrush(Color.FromArgb(110, 255, 255, 255));
    private static readonly Brush SelectedFill = CreateFrozenBrush(Color.FromArgb(92, 0, 120, 212));
    private static readonly Brush SelectedStroke = CreateFrozenBrush(Color.FromArgb(205, 96, 205, 255));
    private static readonly Brush DropTargetVeilFill = CreateFrozenBrush(Color.FromArgb(26, 255, 255, 255));
    private static readonly Brush DropTargetVeilStroke = CreateFrozenBrush(Color.FromArgb(88, 255, 255, 255));
    private static readonly ScaleTransform DropTargetScale = CreateFrozenScale(1.09);
    private static readonly System.Windows.Media.Effects.DropShadowEffect DefaultPlateShadow = CreateFrozenShadow(Colors.Black, 12, 2, 0.34);
    private static readonly Brush DarkPlateBorder = CreateFrozenGradient(Color.FromArgb(105, 255, 255, 255), Color.FromArgb(30, 255, 255, 255));
    private static readonly Brush LightPlateBorder = CreateFrozenGradient(Color.FromArgb(175, 255, 255, 255), Color.FromArgb(65, 255, 255, 255));

    private readonly DesktopBoxManager manager;
    private readonly AppController controller;
    private readonly ShellIconService icons;

    private IDisposable? desktopHook;
    private bool isClosed;
    private bool isDragging;
    private bool isGroupDragging;
    private bool dragMoved;
    private bool marqueeSelected;
    private bool dropTargetHighlighted;
    private (int X, int Y) dragStartCursor;
    private ScreenRect dragStartBounds;
    private ScreenRect groupDragOrigin;
    private int renderGeneration;

    public DesktopBoxConfig Config { get; }
    public string SortDisplayName => string.IsNullOrWhiteSpace(Config.Title) ? GetDefaultTitle() : Config.Title;
    public int SortItemCount => int.TryParse(TxtCount.Text, out int c) ? c : 0;
    public bool IsMarqueeSelected => marqueeSelected;
    public bool IsPositionLocked => Config.Locked;
    public ScreenRect GetPixelBounds() => NativeWindow.GetPixelBounds(this);

    public void SetMarqueeSelected(bool selected)
    {
        if (marqueeSelected == selected) return;
        marqueeSelected = selected;
        UpdateTileHighlight();
    }

    public void SetDropTargetHighlight(bool active)
    {
        if (dropTargetHighlighted == active) return;
        dropTargetHighlighted = active;

        PlateHost.RenderTransformOrigin = new Point(0.5, 0.5);
        CountPill.RenderTransformOrigin = new Point(0.5, 0.5);

        if (active)
        {
            Color accent = TryFindResource("AccentBrush") is SolidColorBrush accentBrush
                ? accentBrush.Color
                : Color.FromRgb(71, 91, 109);
            Color ringColor = Color.FromArgb(
                238,
                (byte)Math.Round(accent.R + (255 - accent.R) * 0.28),
                (byte)Math.Round(accent.G + (255 - accent.G) * 0.28),
                (byte)Math.Round(accent.B + (255 - accent.B) * 0.28));
            PlateHost.RenderTransform = DropTargetScale;
            CountPill.RenderTransform = DropTargetScale;
            GlassPlate.Opacity = 0.98;
            GlassPlate.BorderThickness = new Thickness(2);
            GlassPlate.BorderBrush = CreateFrozenBrush(ringColor);
            GlassPlate.Effect = CreateFrozenShadow(accent, 16, 0, 0.48);
        }
        else
        {
            PlateHost.RenderTransform = Transform.Identity;
            CountPill.RenderTransform = Transform.Identity;
            ApplyContrastPlateStyle();
        }

        UpdateTileHighlight();
    }

    public void BeginGroupDrag() => groupDragOrigin = NativeWindow.GetPixelBounds(this);

    public void ApplyGroupDragOffset(int dx, int dy) =>
        NativeWindow.MoveTo(this, groupDragOrigin.X + dx, groupDragOrigin.Y + dy);

    public void CommitGroupDragPosition(IReadOnlySet<IDesktopSelectableIcon>? ignoreOverlapIcons = null)
    {
        var bounds = NativeWindow.GetPixelBounds(this);
        var (rx, ry) = manager.ResolveNonOverlappingPositionFor(
            this, bounds.X, bounds.Y, bounds.Width, bounds.Height, ignoreOverlapIcons);
        MoveAndCommitPosition(rx, ry);
    }

    public void MoveAndCommitPosition(double x, double y)
    {
        var bounds = NativeWindow.GetPixelBounds(this);
        var monitors = MonitorQuery.All();
        var hitMon = monitors.FirstOrDefault(m => m.Bounds.Contains(x + bounds.Width / 2, y + bounds.Height / 2))
                     ?? monitors.FirstOrDefault(m => m.IsPrimary);
        Config.IconX = Math.Round(x);
        Config.IconY = Math.Round(y);
        Config.MonitorDeviceName = hitMon?.DeviceName;
        ApplyPositionFromConfig();
    }

    private void UpdateTileHighlight()
    {
        if (dropTargetHighlighted)
        {
            TileBorder.Background = DropTargetVeilFill;
            TileBorder.BorderBrush = DropTargetVeilStroke;
            TileBorder.BorderThickness = new Thickness(1);
        }
        else if (marqueeSelected)
        {
            TileBorder.Background = SelectedFill;
            TileBorder.BorderBrush = SelectedStroke;
            TileBorder.BorderThickness = new Thickness(1);
        }
        else if (IsMouseOver)
        {
            TileBorder.Background = HoverFill;
            TileBorder.BorderBrush = HoverStroke;
            TileBorder.BorderThickness = new Thickness(1);
        }
        else
        {
            TileBorder.Background = Brushes.Transparent;
            TileBorder.BorderBrush = Brushes.Transparent;
            TileBorder.BorderThickness = new Thickness(1);
        }
    }

    public DesktopFolderIconWindow(DesktopBoxConfig config, DesktopBoxManager manager, AppController controller, ShellIconService icons)
    {
        Config = config;
        this.manager = manager;
        this.controller = controller;
        this.icons = icons;

        InitializeComponent();

        SourceInitialized += OnSourceInitialized;
        Closed += OnWindowClosed;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        desktopHook = DesktopHostService.AttachToDesktopLayer(this, () =>
        {
            Dispatcher.BeginInvoke(() => manager.HandleExplorerRestarted());
        });
        ApplyPositionFromConfig();
        RefreshContent();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        isClosed = true;
        desktopHook?.Dispose();
        desktopHook = null;
    }

    public void ApplyPositionFromConfig()
    {
        var monitors = MonitorQuery.All();
        var dpi = VisualTreeHelper.GetDpi(this);
        double pixelW = Math.Round(Width * dpi.DpiScaleX);
        double pixelH = Math.Round(Height * dpi.DpiScaleY);

        var bounds = new ScreenRect(Config.IconX, Config.IconY, pixelW, pixelH);
        var (x, y) = DesktopOrganizerService.ResolveFolderIconPosition(bounds, monitors, Config.MonitorDeviceName);
        NativeWindow.MoveTo(this, x, y);
        DesktopHostService.ReattachOwnerAndBottom(this);
    }

    public void RefreshContent()
    {
        if (isClosed) return;

        ApplyContrastPlateStyle();
        string title = string.IsNullOrWhiteSpace(Config.Title) ? GetDefaultTitle() : Config.Title;
        TxtLabel.Text = title;

        var entries = manager.ResolveBoxEntries(Config);
        TxtCount.Text = entries.Count.ToString();
        CountPill.Visibility = entries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        string previewTip = entries.Count > 0
            ? $"{title} ({entries.Count})\n" + string.Join("、", entries.Take(6).Select(e => Path.GetFileNameWithoutExtension(e.Name)))
            : title;
        TileBorder.ToolTip = previewTip;

        MiniIconsGrid.Children.Clear();
        int gen = ++renderGeneration;
        var pending = new List<(Image Img, string Path, bool IsDir)>(4);

        var topFour = entries.Take(4).ToList();
        for (int i = 0; i < 4; i++)
        {
            var slot = new Border
            {
                Width = 23,
                Height = 23,
                Margin = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Background = Brushes.Transparent
            };

            if (i < topFour.Count)
            {
                var item = topFour[i];
                var img = new Image
                {
                    Width = 21,
                    Height = 21,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

                var cached = item.IsDirectory
                    ? icons.TryGetCached(item.FullPath)
                    : icons.TryGetCachedFileIcon(item.FullPath);
                if (cached is not null)
                    img.Source = cached;
                else
                    pending.Add((img, item.FullPath, item.IsDirectory));

                slot.Child = img;
            }

            MiniIconsGrid.Children.Add(slot);
        }

        _ = LoadMiniIconsAsync(pending, gen);
    }

    private async Task LoadMiniIconsAsync(List<(Image Img, string Path, bool IsDir)> targets, int generation)
    {
        foreach (var (img, path, isDir) in targets)
        {
            if (generation != renderGeneration || isClosed) return;
            try
            {
                var src = isDir ? await icons.GetAsync(path) : await icons.GetFileIconAsync(path);
                if (generation != renderGeneration || isClosed) return;
                img.Source = src;
            }
            catch (Win32Exception)
            {
            }
        }
    }

    private void TileBorder_MouseEnter(object sender, MouseEventArgs e) => UpdateTileHighlight();

    private void TileBorder_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!isDragging)
            UpdateTileHighlight();
    }

    private void TileBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (AutoHideController.TryGetCursorPoint(out var cursor))
        {
            isDragging = true;
            dragMoved = false;
            isGroupDragging = manager.BeginGroupDragIfMultiSelected(this);
            dragStartCursor = cursor;
            dragStartBounds = NativeWindow.GetPixelBounds(this);
            TileBorder.CaptureMouse();
            e.Handled = true;
        }
    }

    private void TileBorder_MouseMove(object sender, MouseEventArgs e)
    {
        if (!isDragging) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndLeftInteraction();
            return;
        }

        if (Config.Locked && !isGroupDragging) return;

        if (AutoHideController.TryGetCursorPoint(out var cursor))
        {
            int dx = cursor.X - dragStartCursor.X;
            int dy = cursor.Y - dragStartCursor.Y;
            if (!dragMoved && Math.Abs(dx) < 6 && Math.Abs(dy) < 6)
                return;

            dragMoved = true;
            if (isGroupDragging)
                manager.MoveSelectedGroupBy(dx, dy);
            else
                NativeWindow.MoveTo(this, dragStartBounds.X + dx, dragStartBounds.Y + dy);
        }
    }

    private void TileBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (isDragging)
        {
            EndLeftInteraction();
            e.Handled = true;
        }
    }

    private void EndLeftInteraction()
    {
        bool wasGroup = isGroupDragging;
        isDragging = false;
        isGroupDragging = false;
        TileBorder.ReleaseMouseCapture();
        UpdateTileHighlight();

        if (dragMoved)
        {
            if (wasGroup)
            {
                manager.CommitSelectedGroupDrag();
            }
            else
            {
                CommitGroupDragPosition();
                manager.Save();
            }
        }
        else
        {
            // 单击微缩文件夹：清除多选高亮并展开详细应用浮窗
            manager.ClearMarqueeSelection();
            manager.OpenFolderFlyout(Config, NativeWindow.GetPixelBounds(this));
        }
    }

    private void TileBorder_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (manager.TryShowMultiSelectionContextMenu(this, TileBorder))
            return;

        var menu = new ContextMenu();

        var miExpand = new MenuItem { Header = T("展开查看应用", "Open folder") };
        miExpand.Click += (_, _) => manager.OpenFolderFlyout(Config, NativeWindow.GetPixelBounds(this));
        menu.Items.Add(miExpand);

        if (Config.Kind == DesktopBoxKind.FolderPortal && Directory.Exists(Config.FolderPath))
        {
            var miOpenDir = new MenuItem { Header = T("在资源管理器中打开目录", "Open folder in Explorer") };
            miOpenDir.Click += (_, _) =>
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{Config.FolderPath}\"") { UseShellExecute = true }); }
                catch (Win32Exception) { }
            };
            menu.Items.Add(miOpenDir);
        }

        var miToBox = new MenuItem { Header = T("切换为常驻展开窗口盒子", "Switch to expanded desktop box") };
        miToBox.Click += (_, _) => manager.SetBoxDisplayStyle(Config.Id, DesktopBoxDisplayStyle.ExpandedBox);
        menu.Items.Add(miToBox);

        var miRename = new MenuItem { Header = T("重命名文件夹…", "Rename folder…") };
        miRename.Click += (_, _) =>
        {
            var prompt = new PromptDialog(
                T("重命名桌面文件夹", "Rename Desktop Folder"),
                T("请输入新的文件夹名称：", "Enter a new folder title:"),
                Config.Title);
            if (prompt.ShowDialog() == true && !string.IsNullOrWhiteSpace(prompt.Result))
            {
                Config.Title = prompt.Result.Trim();
                RefreshContent();
                manager.Save();
                manager.NotifyStateChanged();
            }
        };
        menu.Items.Add(miRename);

        var miLock = new MenuItem
        {
            Header = T("锁定图标位置", "Lock position"),
            IsChecked = Config.Locked
        };
        miLock.Click += (_, _) =>
        {
            Config.Locked = !Config.Locked;
            manager.Save();
        };
        menu.Items.Add(miLock);

        menu.Items.Add(manager.BuildArrangeIconsMenuItem(controller.Data.Settings.IsEnglish));

        menu.Items.Add(new Separator());

        var miHide = new MenuItem { Header = T("隐藏此文件夹", "Hide folder") };
        miHide.Click += (_, _) => manager.SetBoxVisible(Config.Id, false);
        menu.Items.Add(miHide);

        var miDelete = new MenuItem { Header = T("删除此文件夹（不删除原文件）", "Delete folder (keeps files)") };
        miDelete.Click += (_, _) =>
        {
            string confirm = T(
                $"确定移除桌面文件夹“{TxtLabel.Text}”吗？不会删除磁盘上的任何原文件。",
                $"Remove desktop folder \"{TxtLabel.Text}\"? Your actual files will not be deleted.");
            if (MessageBox.Show(confirm, "PinDock", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                manager.RemoveBox(Config.Id);
        };
        menu.Items.Add(miDelete);

        menu.PlacementTarget = TileBorder;
        menu.IsOpen = true;
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) ||
            e.Data.GetData(DataFormats.FileDrop) is not string[] paths ||
            paths.Length == 0)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (Config.Kind == DesktopBoxKind.Collection)
            e.Effects = DragDropEffects.Link;
        else if (Config.Kind == DesktopBoxKind.DesktopCategory &&
                 manager.Workspace.NativeHybridMode &&
                 DesktopBoxManager.ContainsDesktopPaths(paths))
            e.Effects = DragDropEffects.Link;
        else
            e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) ||
            e.Data.GetData(DataFormats.FileDrop) is not string[] dropped ||
            dropped.Length == 0)
        {
            return;
        }

        e.Handled = true;
        if (Config.Kind == DesktopBoxKind.DesktopCategory && manager.Workspace.NativeHybridMode)
        {
            if (manager.ManageDroppedDesktopPaths(dropped, Config.Id))
                RefreshContent();
            return;
        }

        if (Config.Kind != DesktopBoxKind.Collection)
            return;
        if (!string.IsNullOrWhiteSpace(Config.LinkedGroupName))
        {
            controller.AddPathsToGroup(dropped, Config.LinkedGroupName);
        }
        else
        {
            foreach (string raw in dropped)
            {
                string p = raw.Trim();
                if (p.Length == 0) continue;
                if (!Config.Items.Any(i => string.Equals(i.Path, p, StringComparison.OrdinalIgnoreCase)))
                    Config.Items.Add(new DesktopBoxItem { Name = BookmarkEditor.SuggestDisplayName(p), Path = p });
            }
            manager.Save();
        }
        RefreshContent();
        manager.NotifyStateChanged();
    }

    private string GetDefaultTitle() => Config.Kind switch
    {
        DesktopBoxKind.FolderPortal => BookmarkEditor.SuggestDisplayName(Config.FolderPath),
        DesktopBoxKind.DesktopCategory => DesktopOrganizerService.GetCategoryTitle(
            Config.Category, controller.Data.Settings.IsEnglish, manager.Workspace.SmartAppCategorization),
        _ => !string.IsNullOrWhiteSpace(Config.LinkedGroupName)
            ? Config.LinkedGroupName
            : T("收藏文件夹", "Collection Folder")
    };

    private string T(string zh, string en) => I18n.T(controller.Data.Settings, zh, en);

    private bool IsDarkTheme()
    {
        var mode = controller.Data.Settings.ThemeMode;
        return mode == PinDock.ThemeMode.Dark || (mode == PinDock.ThemeMode.System && ThemeService.IsSystemDark());
    }

    private void ApplyContrastPlateStyle()
    {
        bool isDark = IsDarkTheme();
        var paper = TryFindResource("PaperBrush") is SolidColorBrush pb
            ? pb.Color
            : (isDark ? Color.FromRgb(26, 32, 42) : Color.FromRgb(245, 247, 250));
        var accent = TryFindResource("AccentBrush") is SolidColorBrush ab
            ? ab.Color
            : Color.FromRgb(120, 140, 170);

        if (isDark)
        {
            var top = BlendRgb(paper, accent, 0.08, 206);
            top = BlendRgb(top, Colors.White, 0.06, 206);
            var bottom = BlendRgb(paper, Colors.Black, 0.22, 220);
            GlassPlate.Background = CreateFrozenGradient(top, bottom);
            GlassPlate.BorderBrush = DarkPlateBorder;
        }
        else
        {
            var top = BlendRgb(paper, Colors.White, 0.45, 218);
            var bottom = BlendRgb(paper, accent, 0.06, 202);
            GlassPlate.Background = CreateFrozenGradient(top, bottom);
            GlassPlate.BorderBrush = LightPlateBorder;
        }
        GlassPlate.BorderThickness = new Thickness(0.8);
        GlassPlate.Opacity = Math.Clamp(Config.Opacity, 0.76, 0.96);
        GlassPlate.Effect = DefaultPlateShadow;
    }

    private static Color BlendRgb(Color a, Color b, double t, byte alpha) => Color.FromArgb(
        alpha,
        (byte)Math.Round(a.R + (b.R - a.R) * t),
        (byte)Math.Round(a.G + (b.G - a.G) * t),
        (byte)Math.Round(a.B + (b.B - a.B) * t));

    private static Brush CreateFrozenBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private static Brush CreateFrozenGradient(Color top, Color bottom)
    {
        var b = new LinearGradientBrush(top, bottom, 90);
        b.Freeze();
        return b;
    }

    private static ScaleTransform CreateFrozenScale(double scale)
    {
        var t = new ScaleTransform(scale, scale);
        t.Freeze();
        return t;
    }

    private static System.Windows.Media.Effects.DropShadowEffect CreateFrozenShadow(Color color, double blurRadius, double shadowDepth, double opacity)
    {
        var s = new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = color,
            BlurRadius = blurRadius,
            ShadowDepth = shadowDepth,
            Opacity = opacity
        };
        s.Freeze();
        return s;
    }
}
