namespace PinDock;

public readonly record struct ScreenRect(double X, double Y, double Width, double Height)
{
    public bool Contains(double x, double y) => x >= X && y >= Y && x < X + Width && y < Y + Height;

    public ScreenRect Union(ScreenRect other)
    {
        double left = Math.Min(X, other.X);
        double top = Math.Min(Y, other.Y);
        double right = Math.Max(X + Width, other.X + other.Width);
        double bottom = Math.Max(Y + Height, other.Y + other.Height);
        return new(left, top, right - left, bottom - top);
    }
}

public readonly record struct DockPlacement(ScreenRect Bounds, int Capacity, ScreenRect EdgeHandle);

public static class DockLayout
{
    public const int MinIconPixels = 32;
    public const double HandleThickness = 5;
    public const double TriggerInwardThickness = 12;
    public const double TriggerOutwardBleed = 4;
    public const double PhysicalTriggerThickness = 8;
    public const double MinHandleSpan = 120;
    public const double MinTriggerSpan = 240;
    public const double MinPhysicalTriggerSpan = 360;
    public const double TriggerAlongPadding = 24;
    public const double PhysicalTriggerAlongPadding = 48;
    public const double DockGap = 9;
    public const double DockMargin = 18;

    private const double ChromePadding = 24;
    private const double LabelExtra = 16;
    private const double LabelGap = 10;
    private const double VerticalLabelExtra = 20;
    private const double SeparatorExtent = 10;
    private const double CustomSeparatorExtent = 19;

    public static int IconPixels(IconSize size) => (int)size;

    /// <summary>
    /// 按屏幕可用空间计算能完整显示的固定项数量。与 macOS Dock 一样优先展示全部固定项，
    /// 仅在图标缩到下限仍放不下时才把末尾项目移入「更多」。
    /// </summary>
    public static int FitPinnedCount(
        int pinnedCount,
        int groupCount,
        int customSeparatorCount,
        bool utilityCollapsed,
        bool showLabels,
        bool vertical,
        double availablePixels,
        double iconPixels,
        double dpiScale)
    {
        if (pinnedCount <= 0) return 0;

        double item = ItemExtent(iconPixels, showLabels, vertical);
        double drawer = Math.Max(28, iconPixels * 0.58) + DockGap;
        double customSeparators = customSeparatorCount * CustomSeparatorExtent;

        for (int visible = pinnedCount; visible >= 1; visible--)
        {
            int overflow = pinnedCount - visible;
            int utilities = (utilityCollapsed ? 0 : 3) + (overflow > 0 ? 1 : 0);
            bool hasMain = visible + groupCount + customSeparatorCount > 0;

            int separators = 0;
            if (hasMain && utilities > 0) separators++;
            if (hasMain && utilityCollapsed) separators++;
            if (customSeparatorCount == 0 && visible > 0 && groupCount > 0) separators++;

            // 最后一个元素的外边距会被清零，这里扣除对应间隙。
            double content = ChromePadding
                + visible * item
                + groupCount * item
                + utilities * item
                + drawer
                + customSeparators
                + separators * SeparatorExtent
                - DockGap;

            if (content * dpiScale + DockMargin * 2 <= availablePixels)
                return visible;
        }

        return 1;
    }

    private static double ItemExtent(double iconPixels, bool showLabels, bool vertical) =>
        vertical
            ? iconPixels + (showLabels ? VerticalLabelExtra + DockGap : DockGap)
            : iconPixels + (showLabels ? LabelExtra + LabelGap : DockGap);

    public static ScreenRect Fit(ScreenRect workArea, DockEdge edge, double width, double height, double edgeOffset, bool lockPosition)
    {
        bool vertical = edge is DockEdge.Left or DockEdge.Right;
        double along = vertical ? height : width;
        double offset = lockPosition ? 0 : ClampEdgeOffset(workArea, edge, along, edgeOffset);
        double x, y;
        switch (edge)
        {
            case DockEdge.Bottom:
                x = workArea.X + (workArea.Width - width) / 2 + offset;
                y = workArea.Y + workArea.Height - height - DockMargin;
                break;
            case DockEdge.Top:
                x = workArea.X + (workArea.Width - width) / 2 + offset;
                y = workArea.Y + DockMargin;
                break;
            case DockEdge.Left:
                x = workArea.X + DockMargin;
                y = workArea.Y + (workArea.Height - height) / 2 + offset;
                break;
            case DockEdge.Right:
                x = workArea.X + workArea.Width - width - DockMargin;
                y = workArea.Y + (workArea.Height - height) / 2 + offset;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(edge), edge, null);
        }
        return new ScreenRect(x, y, width, height);
    }

    public static ScreenRect EdgeHandleFor(ScreenRect workArea, DockEdge edge, ScreenRect dockBounds, double dpiScale = 1.0)
    {
        double scale = dpiScale > 0 ? dpiScale : 1.0;
        double thickness = Math.Max(HandleThickness, Math.Round(HandleThickness * scale));
        double minSpan = Math.Round(MinHandleSpan * scale);
        switch (edge)
        {
            case DockEdge.Bottom:
            {
                (double x, double w) = ComputeAlongSpan(dockBounds.X, dockBounds.Width, workArea.X, workArea.Width, 0, minSpan);
                return new(x, workArea.Y + workArea.Height - thickness, w, thickness);
            }
            case DockEdge.Top:
            {
                (double x, double w) = ComputeAlongSpan(dockBounds.X, dockBounds.Width, workArea.X, workArea.Width, 0, minSpan);
                return new(x, workArea.Y, w, thickness);
            }
            case DockEdge.Left:
            {
                (double y, double h) = ComputeAlongSpan(dockBounds.Y, dockBounds.Height, workArea.Y, workArea.Height, 0, minSpan);
                return new(workArea.X, y, thickness, h);
            }
            case DockEdge.Right:
            {
                (double y, double h) = ComputeAlongSpan(dockBounds.Y, dockBounds.Height, workArea.Y, workArea.Height, 0, minSpan);
                return new(workArea.X + workArea.Width - thickness, y, thickness, h);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(edge), edge, null);
        }
    }

    /// <summary>
    /// 返回逻辑悬停触发热区（比视觉细条更厚更宽，但不拦截点击，方便在悬停延时期间稳住光标）。
    /// </summary>
    public static ScreenRect EdgeTriggerFor(
        ScreenRect workArea,
        ScreenRect monitorBounds,
        DockEdge edge,
        ScreenRect dockBounds,
        double dpiScale = 1.0)
    {
        if (workArea.Width <= 0 || workArea.Height <= 0)
            return default;
        double scale = dpiScale > 0 ? dpiScale : 1.0;
        double inward = Math.Max(TriggerInwardThickness, Math.Round(TriggerInwardThickness * scale));
        double outward = Math.Max(TriggerOutwardBleed, Math.Round(TriggerOutwardBleed * scale));
        double padAlong = Math.Round(TriggerAlongPadding * scale);
        double minSpan = Math.Round(MinTriggerSpan * scale);
        bool hasMonitor = monitorBounds.Width > 0 && monitorBounds.Height > 0;

        switch (edge)
        {
            case DockEdge.Bottom:
            {
                (double x, double w) = ComputeAlongSpan(dockBounds.X, dockBounds.Width, workArea.X, workArea.Width, padAlong, minSpan);
                double top = workArea.Y + workArea.Height - inward;
                double maxBottom = hasMonitor ? monitorBounds.Y + monitorBounds.Height : workArea.Y + workArea.Height;
                double bottom = Math.Min(maxBottom, workArea.Y + workArea.Height + outward);
                return new(x, top, w, Math.Max(inward, bottom - top));
            }
            case DockEdge.Top:
            {
                (double x, double w) = ComputeAlongSpan(dockBounds.X, dockBounds.Width, workArea.X, workArea.Width, padAlong, minSpan);
                double minTop = hasMonitor ? monitorBounds.Y : workArea.Y;
                double top = Math.Max(minTop, workArea.Y - outward);
                double bottom = workArea.Y + inward;
                return new(x, top, w, Math.Max(inward, bottom - top));
            }
            case DockEdge.Left:
            {
                (double y, double h) = ComputeAlongSpan(dockBounds.Y, dockBounds.Height, workArea.Y, workArea.Height, padAlong, minSpan);
                double minLeft = hasMonitor ? monitorBounds.X : workArea.X;
                double left = Math.Max(minLeft, workArea.X - outward);
                double right = workArea.X + inward;
                return new(left, y, Math.Max(inward, right - left), h);
            }
            case DockEdge.Right:
            {
                (double y, double h) = ComputeAlongSpan(dockBounds.Y, dockBounds.Height, workArea.Y, workArea.Height, padAlong, minSpan);
                double left = workArea.X + workArea.Width - inward;
                double maxRight = hasMonitor ? monitorBounds.X + monitorBounds.Width : workArea.X + workArea.Width;
                double right = Math.Min(maxRight, workArea.X + workArea.Width + outward);
                return new(left, y, Math.Max(inward, right - left), h);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(edge), edge, null);
        }
    }

    /// <summary>返回显示器物理屏幕边缘对应的触发区（在底部有系统任务栏时位于物理底边而非工作区底边）。</summary>
    public static ScreenRect PhysicalEdgeFor(ScreenRect monitorBounds, DockEdge edge, ScreenRect dockBounds, double dpiScale = 1.0)
    {
        if (monitorBounds.Width <= 0 || monitorBounds.Height <= 0)
            return default;
        double scale = dpiScale > 0 ? dpiScale : 1.0;
        double thickness = Math.Max(PhysicalTriggerThickness, Math.Round(PhysicalTriggerThickness * scale));
        double padAlong = Math.Round(PhysicalTriggerAlongPadding * scale);
        double minSpan = Math.Round(MinPhysicalTriggerSpan * scale);
        switch (edge)
        {
            case DockEdge.Bottom:
            {
                (double x, double w) = ComputeAlongSpan(dockBounds.X, dockBounds.Width, monitorBounds.X, monitorBounds.Width, padAlong, minSpan);
                return new(x, monitorBounds.Y + monitorBounds.Height - thickness, w, thickness);
            }
            case DockEdge.Top:
            {
                (double x, double w) = ComputeAlongSpan(dockBounds.X, dockBounds.Width, monitorBounds.X, monitorBounds.Width, padAlong, minSpan);
                return new(x, monitorBounds.Y, w, thickness);
            }
            case DockEdge.Left:
            {
                (double y, double h) = ComputeAlongSpan(dockBounds.Y, dockBounds.Height, monitorBounds.Y, monitorBounds.Height, padAlong, minSpan);
                return new(monitorBounds.X, y, thickness, h);
            }
            case DockEdge.Right:
            {
                (double y, double h) = ComputeAlongSpan(dockBounds.Y, dockBounds.Height, monitorBounds.Y, monitorBounds.Height, padAlong, minSpan);
                return new(monitorBounds.X + monitorBounds.Width - thickness, y, thickness, h);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(edge), edge, null);
        }
    }

    private static (double Start, double Length) ComputeAlongSpan(
        double dockStart,
        double dockLength,
        double containerStart,
        double containerLength,
        double padEachSide,
        double minSpan)
    {
        if (containerLength <= 0)
            return (dockStart, dockLength);
        double targetLength = Math.Min(containerLength, Math.Max(dockLength + padEachSide * 2, minSpan));
        double center = dockStart + dockLength / 2;
        double start = Math.Clamp(center - targetLength / 2, containerStart, containerStart + containerLength - targetLength);
        return (start, targetLength);
    }

    public static bool IsCursorRetreatedFromEdge(double x, double y, ScreenRect edgeArea, double retreatPixels = 12)
    {
        if (edgeArea.Width <= 0 || edgeArea.Height <= 0)
            return true;
        var expanded = new ScreenRect(
            edgeArea.X - retreatPixels,
            edgeArea.Y - retreatPixels,
            edgeArea.Width + retreatPixels * 2,
            edgeArea.Height + retreatPixels * 2);
        return !expanded.Contains(x, y);
    }

    public static double ClampEdgeOffset(ScreenRect workArea, DockEdge edge, double dockAlong, double offset)
    {
        bool vertical = edge is DockEdge.Left or DockEdge.Right;
        double available = vertical ? workArea.Height : workArea.Width;
        double maxOffset = Math.Max(0, available - dockAlong - DockMargin * 2);
        return Math.Clamp(offset, -maxOffset / 2, maxOffset / 2);
    }
}
