using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace PinDock.Desktop;

/// <summary>
/// 手机 App 资源库风格的现代一键整理预览弹窗：
/// 以 2×2 真实应用图标微缩宫格直观展示每个即将生成的分类盒子，并支持实时切换智能细分/极简模式与是否隐藏原生图标。
/// </summary>
public partial class DesktopOrganizeDialog : Window
{
    private readonly IReadOnlyList<DirectoryEntryItem> desktopEntries;
    private readonly IReadOnlySet<string>? excludedPaths;
    private readonly ShellIconService icons;
    private readonly bool isEnglish;
    private int renderGeneration;

    public bool HideNativeIcons => ChkHideNativeIcons.IsChecked == true;
    public bool SmartCategorize => ChkSmartCategorize.IsChecked == true;
    public bool OrganizeAsFolderIcons => ChkFolderIconStyle.IsChecked == true;

    public DesktopOrganizeDialog(
        IReadOnlyList<DirectoryEntryItem> desktopEntries,
        ShellIconService icons,
        bool isEnglish,
        bool initialSmartCategorize,
        bool initialHideNativeIcons,
        bool initialOrganizeAsFolderIcons = true,
        IReadOnlySet<string>? excludedPaths = null)
    {
        this.desktopEntries = desktopEntries;
        this.excludedPaths = excludedPaths;
        this.icons = icons;
        this.isEnglish = isEnglish;

        InitializeComponent();

        ChkFolderIconStyle.IsChecked = initialOrganizeAsFolderIcons;
        ChkSmartCategorize.IsChecked = initialSmartCategorize;
        ChkHideNativeIcons.IsChecked = initialHideNativeIcons;

        ApplyLocalizedTexts();
        SourceInitialized += (_, _) => NativeWindow.EnableHardwareRoundedCorners(this);
        Loaded += (_, _) => RenderPreviewCards();
    }

    private void ApplyLocalizedTexts()
    {
        Title = T("一键智能整理桌面", "Smart Organize Desktop");
        TxtTitle.Text = T("一键智能整理桌面", "Smart Organize Desktop");
        TxtOptFolderIconTitle.Text = T("以微缩文件夹形态整理", "Organize as Mini Folders");
        TxtOptFolderIconDesc.Text = T(
            "平时仅占单个图标大小，点击弹出应用列表，释放整面壁纸",
            "Sits on desktop as a compact folder icon; click to expand apps and keep wallpaper clear");
        TxtOptSmartTitle.Text = T("按软件用途智能细分", "Smart Categorize Apps");
        TxtOptSmartDesc.Text = T(
            "自动归类为开发编程、硬件嵌入式、AI 效率、社交协作等分组",
            "Automatically groups apps by purpose (Dev, Hardware, AI, Chat, Media, etc.)");
        TxtOptHideTitle.Text = T("整理后隐藏原生桌面图标", "Hide Native Desktop Icons");
        TxtOptHideDesc.Text = T(
            "保留已选系统图标在桌面原位；关闭桌面模式或退出时自动还原",
            "Keeps selected system icons in place; restores automatically when turned off or exiting");
        TxtSafetyBadge.Text = T("零移动原文件 · 随时可一键还原", "No files moved · Instant restore anytime");
        BtnCancel.Content = T("取消", "Cancel");
        BtnConfirm.Content = T("立即整理桌面", "Organize Now");
    }

    private void RenderPreviewCards()
    {
        var preview = DesktopOrganizerService.BuildPreview(desktopEntries, isEnglish, SmartCategorize, excludedPaths);
        string unitZh = OrganizeAsFolderIcons ? "个微缩文件夹" : "个分类收纳盒";
        string unitEn = OrganizeAsFolderIcons ? "mini folders" : "category boxes";
        int detachedCount = excludedPaths?.Count ?? 0;
        string detachedNote = detachedCount > 0
            ? T($"（已排除 {detachedCount} 个独立桌面图标）", $" ({detachedCount} detached kept separate)")
            : string.Empty;
        TxtSubtitle.Text = T(
            $"已识别 {preview.TotalItemCount} 个桌面项目 · 将生成 {preview.Buckets.Count} {unitZh}{detachedNote}",
            $"{preview.TotalItemCount} desktop items · {preview.Buckets.Count} {unitEn} ready{detachedNote}");

        CardsGrid.Children.Clear();
        CardsGrid.Columns = preview.Buckets.Count <= 3 ? Math.Max(1, preview.Buckets.Count) : 4;

        int gen = ++renderGeneration;
        var pendingIcons = new List<(Image Img, string Path, bool IsDir)>();

        foreach (var bucket in preview.Buckets)
        {
            var card = BuildCategoryCard(bucket, pendingIcons);
            CardsGrid.Children.Add(card);
        }

        CardsScroller.ScrollToTop();
        _ = LoadCardIconsAsync(pendingIcons, gen);
    }

    private Border BuildCategoryCard(DesktopCategoryBucket bucket, List<(Image Img, string Path, bool IsDir)> pendingIcons)
    {
        // 2×2 手机文件夹风格微缩图标宫格
        var miniGrid = new UniformGrid
        {
            Rows = 2,
            Columns = 2,
            Width = 74,
            Height = 74,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var topItems = bucket.Items.Take(4).ToList();
        for (int i = 0; i < 4; i++)
        {
            var cell = new Border
            {
                Width = 31,
                Height = 31,
                Margin = new Thickness(2.5),
                CornerRadius = new CornerRadius(7),
                Background = (Brush)FindResource("PaperBrush"),
                BorderBrush = (Brush)FindResource("LineBrush"),
                BorderThickness = new Thickness(0.6)
            };

            if (i < topItems.Count)
            {
                var entry = topItems[i];
                var img = new Image
                {
                    Width = 22,
                    Height = 22,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

                var cached = entry.IsDirectory
                    ? icons.TryGetCached(entry.FullPath)
                    : icons.TryGetCachedFileIcon(entry.FullPath);
                if (cached is not null)
                    img.Source = cached;
                else
                    pendingIcons.Add((img, entry.FullPath, entry.IsDirectory));

                cell.Child = img;
            }
            else
            {
                cell.Opacity = 0.25;
            }

            miniGrid.Children.Add(cell);
        }

        var iconContainer = new Border
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(7),
            Background = (Brush)FindResource("SoftBrush"),
            BorderBrush = (Brush)FindResource("LineBrush"),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = miniGrid
        };

        var titleText = new TextBlock
        {
            Text = bucket.Title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("InkBrush"),
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 8, 0, 2)
        };

        var countText = new TextBlock
        {
            Text = T($"{bucket.Items.Count} 项", $"{bucket.Items.Count} items"),
            FontSize = 10.5,
            Foreground = (Brush)FindResource("MutedBrush"),
            TextAlignment = TextAlignment.Center
        };

        var stack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        stack.Children.Add(iconContainer);
        stack.Children.Add(titleText);
        stack.Children.Add(countText);

        string previewNames = string.Join("、", bucket.Items.Take(8).Select(i => Path.GetFileNameWithoutExtension(i.Name)));
        if (bucket.Items.Count > 8)
            previewNames += T($" 等 {bucket.Items.Count} 项", $" and {bucket.Items.Count - 8} more");

        var card = new Border
        {
            Margin = new Thickness(5),
            Padding = new Thickness(6, 10, 6, 8),
            CornerRadius = new CornerRadius(14),
            Background = Brushes.Transparent,
            ToolTip = $"{bucket.Title} ({bucket.Items.Count})\n{previewNames}",
            Child = stack
        };
        ToolTipService.SetInitialShowDelay(card, 220);
        card.MouseEnter += (_, _) => card.SetResourceReference(Border.BackgroundProperty, "SoftBrush");
        card.MouseLeave += (_, _) => card.Background = Brushes.Transparent;
        return card;
    }

    private async Task LoadCardIconsAsync(List<(Image Img, string Path, bool IsDir)> targets, int generation)
    {
        foreach (var (img, path, isDir) in targets)
        {
            if (generation != renderGeneration || !IsLoaded) return;
            try
            {
                var source = isDir
                    ? await icons.GetAsync(path)
                    : await icons.GetFileIconAsync(path);
                if (generation != renderGeneration || !IsLoaded) return;
                img.Source = source;
            }
            catch (Win32Exception)
            {
            }
        }
    }

    private void ChkSmartCategorize_Click(object sender, RoutedEventArgs e) => RenderPreviewCards();

    private void ChkFolderIconStyle_Click(object sender, RoutedEventArgs e) => RenderPreviewCards();

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void BtnConfirm_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            DialogResult = true;
            e.Handled = true;
        }
    }

    private string T(string zh, string en) => isEnglish ? en : zh;
}
