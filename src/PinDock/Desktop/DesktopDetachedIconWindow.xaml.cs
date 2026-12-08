using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace PinDock.Desktop;

/// <summary>
/// 用户从整理盒子/手机文件夹拖出到桌面、脱离整理管理的独立图标窗口（1:1 原生桌面图标质感）。
/// </summary>
public partial class DesktopDetachedIconWindow : Window, IDesktopSelectableIcon
{
    private static readonly Brush HoverFill = CreateFrozenBrush(Color.FromArgb(64, 255, 255, 255));
    private static readonly Brush HoverStroke = CreateFrozenBrush(Color.FromArgb(115, 255, 255, 255));
    private static readonly Brush SelectedFill = CreateFrozenBrush(Color.FromArgb(92, 0, 120, 212));
    private static readonly Brush SelectedStroke = CreateFrozenBrush(Color.FromArgb(205, 96, 205, 255));

    private readonly DesktopBoxManager manager;
    private readonly AppController controller;
    private readonly ShellIconService icons;

    private IDisposable? desktopHook;
    private bool isClosed;
    private bool isDragging;
    private bool isGroupDragging;
    private bool dragMoved;
    private bool marqueeSelected;
    private (int X, int Y) dragStartCursor;
    private ScreenRect dragStartBounds;
    private ScreenRect groupDragOrigin;

    public DetachedDesktopItem Item { get; }
    public string SortDisplayName => string.IsNullOrWhiteSpace(LabelText.Text) ? Item.Name : LabelText.Text;
    public int SortItemCount => 0;
    public bool IsMarqueeSelected => marqueeSelected;
    public bool IsPositionLocked => false;
    public ScreenRect GetPixelBounds() => NativeWindow.GetPixelBounds(this);

    public void SetMarqueeSelected(bool selected)
    {
        if (marqueeSelected == selected) return;
        marqueeSelected = selected;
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
        Item.X = Math.Round(x);
        Item.Y = Math.Round(y);
        ApplyPosition();
    }

    private void UpdateTileHighlight()
    {
        if (isDragging && dragMoved)
        {
            TileBorder.Background = Brushes.Transparent;
            TileBorder.BorderBrush = Brushes.Transparent;
        }
        else if (marqueeSelected)
        {
            TileBorder.Background = SelectedFill;
            TileBorder.BorderBrush = SelectedStroke;
        }
        else if (IsMouseOver)
        {
            TileBorder.Background = HoverFill;
            TileBorder.BorderBrush = HoverStroke;
        }
        else
        {
            TileBorder.Background = Brushes.Transparent;
            TileBorder.BorderBrush = Brushes.Transparent;
        }
    }

    public DesktopDetachedIconWindow(DetachedDesktopItem item, DesktopBoxManager manager, AppController controller, ShellIconService icons)
    {
        Item = item;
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
        RefreshVisual();
        ApplyPosition();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        isClosed = true;
        desktopHook?.Dispose();
        desktopHook = null;
    }

    public void RefreshVisual()
    {
        LabelText.Text = string.IsNullOrWhiteSpace(Item.Name)
            ? BookmarkEditor.SuggestDisplayName(Item.Path)
            : Item.Name;
        TileBorder.ToolTip = $"{LabelText.Text}\n{Item.Path}";
        _ = LoadIconAsync();
    }

    private async Task LoadIconAsync()
    {
        try
        {
            bool isDir = Directory.Exists(Item.Path);
            var src = isDir ? await icons.GetAsync(Item.Path) : await icons.GetFileIconAsync(Item.Path);
            if (!isClosed)
                IconImage.Source = src;
        }
        catch (Win32Exception)
        {
        }
    }

    public void ApplyPosition()
    {
        var monitors = MonitorQuery.All();
        var primary = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];
        var dpi = VisualTreeHelper.GetDpi(this);
        double pixelW = Math.Round(Width * dpi.DpiScaleX);
        double pixelH = Math.Round(Height * dpi.DpiScaleY);

        var targetMon = monitors.FirstOrDefault(m => m.WorkingArea.Contains(Item.X + pixelW / 2, Item.Y + pixelH / 2))
                        ?? primary;
        var work = targetMon.WorkingArea;
        Item.X = Math.Round(Math.Clamp(Item.X, work.X + 4, Math.Max(work.X + 4, work.X + work.Width - pixelW - 4)));
        Item.Y = Math.Round(Math.Clamp(Item.Y, work.Y + 4, Math.Max(work.Y + 4, work.Y + work.Height - pixelH - 4)));

        NativeWindow.MoveTo(this, Item.X, Item.Y);
        DesktopHostService.ReattachOwnerAndBottom(this);
    }

    private void TileBorder_MouseEnter(object sender, MouseEventArgs e) => UpdateTileHighlight();

    private void TileBorder_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!isDragging)
            UpdateTileHighlight();
    }

    private void TileBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            e.Handled = true;
            LaunchTarget();
            return;
        }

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
            FinishDrag();
            return;
        }

        if (AutoHideController.TryGetCursorPoint(out var cursor))
        {
            int dx = cursor.X - dragStartCursor.X;
            int dy = cursor.Y - dragStartCursor.Y;
            if (!dragMoved && Math.Abs(dx) < 5 && Math.Abs(dy) < 5)
                return;

            if (!dragMoved)
            {
                dragMoved = true;
                UpdateTileHighlight();
            }
            if (isGroupDragging)
            {
                manager.MoveSelectedGroupBy(dx, dy);
                if (manager.IsGroupAllDetachedIcons())
                {
                    var hovered = manager.UpdateFolderDropHover(cursor);
                    Opacity = hovered is not null ? 0.62 : 1.0;
                }
            }
            else
            {
                NativeWindow.MoveTo(this, dragStartBounds.X + dx, dragStartBounds.Y + dy);
                var hovered = manager.UpdateFolderDropHover(cursor);
                Opacity = hovered is not null ? 0.62 : 1.0;
            }
        }
    }

    private void TileBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (isDragging)
        {
            FinishDrag();
            e.Handled = true;
        }
    }

    private void FinishDrag()
    {
        bool wasGroup = isGroupDragging;
        isDragging = false;
        isGroupDragging = false;
        Opacity = 1.0;
        TileBorder.ReleaseMouseCapture();
        UpdateTileHighlight();

        if (dragMoved)
        {
            var bounds = NativeWindow.GetPixelBounds(this);
            (int X, int Y) dropCursor = AutoHideController.TryGetCursorPoint(out var pt)
                ? pt
                : ((int)Math.Round(bounds.X + bounds.Width / 2), (int)Math.Round(bounds.Y + bounds.Height / 2));

            if (wasGroup)
            {
                manager.CommitSelectedGroupDrag(dropCursor);
            }
            else
            {
                if (manager.TryDropDetachedItems([this], dropCursor))
                    return;

                CommitGroupDragPosition();
                manager.Save();
            }
        }
        else
        {
            manager.ClearFolderDropHover();
        }
    }

    private void TileBorder_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (manager.TryShowMultiSelectionContextMenu(this, TileBorder))
            return;

        var menu = new ContextMenu();

        var miOpen = new MenuItem { Header = T("打开", "Open") };
        miOpen.Click += (_, _) => LaunchTarget();
        menu.Items.Add(miOpen);

        var miReattach = new MenuItem { Header = T("重新纳入桌面整理分类", "Return to desktop organizer") };
        miReattach.Click += (_, _) => manager.ReattachItemToOrganizer(Item.Path);
        menu.Items.Add(miReattach);

        if (!PackagedApps.IsPackagedPath(Item.Path))
        {
            var miReveal = new MenuItem { Header = T("打开文件所在位置", "Reveal in Explorer") };
            miReveal.Click += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{Item.Path}\"") { UseShellExecute = true }); }
                catch (Win32Exception) { }
            };
            menu.Items.Add(miReveal);
        }

        menu.Items.Add(new Separator());

        menu.Items.Add(manager.BuildArrangeIconsMenuItem(controller.Data.Settings.IsEnglish));

        var miPin = new MenuItem { Header = T("固定到 PinDock 悬浮栏", "Pin to PinDock") };
        miPin.Click += (_, _) => controller.AddPaths([Item.Path]);
        menu.Items.Add(miPin);

        if (File.Exists(Item.Path) || Directory.Exists(Item.Path))
        {
            var miRecycle = new MenuItem { Header = T("移至回收站", "Move to Recycle Bin") };
            miRecycle.Click += (_, _) => RecycleWithConfirm();
            menu.Items.Add(miRecycle);
        }

        menu.PlacementTarget = TileBorder;
        menu.IsOpen = true;
    }

    private async void RecycleWithConfirm()
    {
        string prompt = T($"确定将“{LabelText.Text}”移至回收站吗？", $"Move \"{LabelText.Text}\" to the Recycle Bin?");
        if (MessageBox.Show(prompt, "PinDock", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        try
        {
            await DesktopSystemIconsService.SendToRecycleBinAsync(Item.Path);
            manager.ReattachItemToOrganizer(Item.Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            MessageBox.Show(ex.Message, "PinDock", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void LaunchTarget()
    {
        try
        {
            BookmarkLauncher.Open(new Bookmark { Name = LabelText.Text, Path = Item.Path });
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            MessageBox.Show(
                T($"无法打开“{LabelText.Text}”：{ex.Message}", $"Could not open \"{LabelText.Text}\": {ex.Message}"),
                "PinDock",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private string T(string zh, string en) => I18n.T(controller.Data.Settings, zh, en);

    private static Brush CreateFrozenBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }
}
