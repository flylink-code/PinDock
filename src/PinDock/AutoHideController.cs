using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace PinDock;

public sealed class AutoHideController : IDisposable
{
    private const int VkLButton = 0x01;
    private const int VkRButton = 0x02;
    private const int VkMButton = 0x04;

    private readonly DispatcherTimer pollTimer = new() { Interval = TimeSpan.FromMilliseconds(25) };
    private readonly DispatcherTimer hideTimer = new() { Interval = TimeSpan.FromMilliseconds(650) };
    private readonly RawMousePushMonitor rawPushMonitor = new();
    private readonly AutoHideRevealTracker revealTracker = new();

    private Func<bool> popupOpen = () => false;
    private Func<bool> dragging = () => false;
    private Func<bool> dialogOpen = () => false;
    private Func<bool> suppressed = () => false;
    private Func<ScreenRect> hitArea = () => default;
    private Func<ScreenRect?> popupBounds = () => null;
    private Func<ScreenRect> edgeArea = () => default;
    private Func<ScreenRect> visibleHandleArea = () => default;
    private Func<ScreenRect> physicalEdgeArea = () => default;
    private Func<DockEdge> dockEdge = () => DockEdge.Bottom;
    private Func<int> revealDelayMs = () => AppSettings.DefaultAutoHideRevealDelayMs;
    private Func<MaximizedAutoHideMode> maximizedMode = () => MaximizedAutoHideMode.EdgePush;
    private Func<bool> isMaximizedContext = () => false;
    private Action? hiddenHealthCheck;

    private bool enabled;
    private bool hideDelayElapsed = true;
    private bool holdUntilHover;
    private bool requireCursorExitEdge;
    private int hiddenHealthCounter;
    private int maximizedPollCounter;

    public AutoHideState State { get; private set; } = AutoHideState.Visible;
    public bool IsEdgeSuppressedByMaximized { get; private set; }
    public bool IsHoverFeedbackActive { get; private set; }
    public event Action<AutoHideState>? StateChanged;
    public event Action<bool>? MaximizedEdgeSuppressionChanged;
    public event Action<bool>? HoverFeedbackChanged;

    public AutoHideController()
    {
        pollTimer.Tick += (_, _) => Evaluate();
        hideTimer.Tick += (_, _) =>
        {
            hideTimer.Stop();
            hideDelayElapsed = true;
            Evaluate();
        };
    }

    public void Configure(
        Func<bool> popupOpen,
        Func<bool> dragging,
        Func<bool> dialogOpen,
        Func<bool> suppressed,
        Func<ScreenRect> hitArea,
        Func<ScreenRect?> popupBounds,
        Func<ScreenRect> edgeArea,
        Func<ScreenRect> visibleHandleArea,
        Func<ScreenRect> physicalEdgeArea,
        Func<DockEdge> dockEdge,
        Func<int> revealDelayMs,
        Func<MaximizedAutoHideMode> maximizedMode,
        Func<bool> isMaximizedContext,
        Action? hiddenHealthCheck = null)
    {
        this.popupOpen = popupOpen;
        this.dragging = dragging;
        this.dialogOpen = dialogOpen;
        this.suppressed = suppressed;
        this.hitArea = hitArea;
        this.popupBounds = popupBounds;
        this.edgeArea = edgeArea;
        this.visibleHandleArea = visibleHandleArea;
        this.physicalEdgeArea = physicalEdgeArea;
        this.dockEdge = dockEdge;
        this.revealDelayMs = revealDelayMs;
        this.maximizedMode = maximizedMode;
        this.isMaximizedContext = isMaximizedContext;
        this.hiddenHealthCheck = hiddenHealthCheck;
    }

    public void SetEnabled(bool value)
    {
        if (enabled == value) return;
        enabled = value;
        hideTimer.Stop();
        holdUntilHover = false;
        requireCursorExitEdge = false;
        hiddenHealthCounter = 0;
        maximizedPollCounter = 0;
        revealTracker.Reset();
        if (!value)
        {
            pollTimer.Stop();
            rawPushMonitor.SetActive(false);
            SetMaximizedEdgeSuppressed(false);
            SetHoverFeedback(false);
            SetState(AutoHideState.Visible);
            return;
        }
        hideDelayElapsed = true;
        RefreshConfig();
        pollTimer.Start();
        SetState(AutoHideState.Hidden);
    }

    public void RefreshConfig()
    {
        var mode = maximizedMode();
        rawPushMonitor.SetActive(enabled && mode == MaximizedAutoHideMode.EdgePush);
        if (!enabled || mode != MaximizedAutoHideMode.HotkeyOnly)
            SetMaximizedEdgeSuppressed(false);
    }

    public void NotifyEdgeHovered()
    {
        if (enabled && State == AutoHideState.Hidden)
            Evaluate();
    }

    /// <summary>展开 Dock。holdUntilHover 为 true 时保持展开，直到鼠标进入并再次离开。</summary>
    public void Reveal(bool holdUntilHover)
    {
        if (!enabled) return;
        requireCursorExitEdge = false;
        hiddenHealthCounter = 0;
        revealTracker.Reset();
        rawPushMonitor.Armed = false;
        SetHoverFeedback(false);
        this.holdUntilHover = holdUntilHover;
        hideDelayElapsed = false;
        hideTimer.Stop();
        SetState(AutoHideState.Visible);
    }

    public void HideNow()
    {
        if (!enabled) return;
        holdUntilHover = false;
        hideTimer.Stop();
        hideDelayElapsed = true;
        hiddenHealthCounter = 0;
        revealTracker.Reset();
        rawPushMonitor.Armed = false;
        SetHoverFeedback(false);
        requireCursorExitEdge = GetCursorPos(out var cursor) &&
            (ContainsPoint(edgeArea(), cursor) || ContainsPoint(physicalEdgeArea(), cursor));
        SetState(AutoHideState.Hidden);
    }

    public void Dispose()
    {
        pollTimer.Stop();
        hideTimer.Stop();
        rawPushMonitor.Dispose();
    }

    private void Evaluate()
    {
        if (!enabled) return;
        // 锁屏、UAC 安全桌面、切换会话时输入桌面不属于本进程，GetCursorPos 会失败。
        // 那时无法判断光标位置，跳过本次轮询（25ms 后重试），不要把异常抛到 DispatcherTimer。
        if (!GetCursorPos(out var cursor)) return;

        if (State == AutoHideState.Hidden)
        {
            var edge = edgeArea();
            var visibleHandle = ExpandRect(visibleHandleArea(), 3);
            var physicalEdge = physicalEdgeArea();
            bool overEdge = ContainsPoint(edge, cursor);
            bool overVisibleHandle = ContainsPoint(visibleHandle, cursor);
            bool overPhysicalEdge = ContainsPoint(physicalEdge, cursor);
            if (requireCursorExitEdge && !overEdge && !overVisibleHandle && !overPhysicalEdge)
                requireCursorExitEdge = false;

            var maxMode = maximizedMode();
            bool isSuppressed = suppressed();
            bool maxContext = EvaluateMaximizedContext(maxMode, isSuppressed, overEdge || overVisibleHandle, overPhysicalEdge);

            int outwardPushDelta = 0;
            if (revealTracker.IsEdgePushArmed)
            {
                (int dx, int dy) = rawPushMonitor.ConsumeDelta();
                outwardPushDelta = AutoHideLogic.ComputeOutwardPushDelta(dockEdge(), dx, dy);
            }
            else
            {
                rawPushMonitor.ConsumeDelta();
            }

            var input = new AutoHideRevealInput(
                NowMs: Environment.TickCount64,
                State: State,
                Suppressed: isSuppressed,
                RequireCursorExitFirst: requireCursorExitEdge,
                CursorOverEdge: overEdge,
                CursorOverVisibleHandle: overVisibleHandle,
                CursorOverPhysicalEdge: overPhysicalEdge,
                CursorRetreatedFromPhysicalEdge: DockLayout.IsCursorRetreatedFromEdge(cursor.X, cursor.Y, physicalEdge),
                MouseButtonDown: IsAnyMouseButtonDown(),
                IsMaximizedContext: maxContext,
                RevealDelayMs: revealDelayMs(),
                MaximizedMode: maxMode,
                OutwardPushDelta: outwardPushDelta);

            bool shouldReveal = revealTracker.Evaluate(input);
            rawPushMonitor.Armed = revealTracker.IsEdgePushArmed;
            SetHoverFeedback(revealTracker.IsHoverFeedbackActive);

            if (shouldReveal)
            {
                Reveal(false);
                return;
            }

            if (++hiddenHealthCounter >= 40)
            {
                hiddenHealthCounter = 0;
                hiddenHealthCheck?.Invoke();
            }
            return;
        }

        hiddenHealthCounter = 0;
        rawPushMonitor.Armed = false;
        revealTracker.Reset();
        SetHoverFeedback(false);
        bool over = IsCursorOver(cursor, hitArea(), popupBounds(), physicalEdgeArea());
        if (over) holdUntilHover = false;
        bool stay = AutoHideLogic.ShouldStayVisible(popupOpen(), dragging(), dialogOpen(), over) || holdUntilHover;
        if (stay)
        {
            hideDelayElapsed = false;
            hideTimer.Stop();
            return;
        }
        if (!hideDelayElapsed && !hideTimer.IsEnabled) hideTimer.Start();
        SetState(AutoHideLogic.NextState(State, false, hideDelayElapsed));
    }

    private bool EvaluateMaximizedContext(MaximizedAutoHideMode mode, bool isSuppressed, bool overEdge, bool overPhysicalEdge)
    {
        if (isSuppressed || mode == MaximizedAutoHideMode.Normal)
        {
            SetMaximizedEdgeSuppressed(false);
            return false;
        }

        if (mode == MaximizedAutoHideMode.HotkeyOnly)
        {
            if (overEdge || overPhysicalEdge || ++maximizedPollCounter >= 8)
            {
                maximizedPollCounter = 0;
                bool maxNow = isMaximizedContext();
                SetMaximizedEdgeSuppressed(maxNow);
                return maxNow;
            }
            return IsEdgeSuppressedByMaximized;
        }

        SetMaximizedEdgeSuppressed(false);
        if (overEdge || overPhysicalEdge || revealTracker.HasPendingState)
            return isMaximizedContext();
        return false;
    }

    private void SetMaximizedEdgeSuppressed(bool value)
    {
        if (IsEdgeSuppressedByMaximized == value) return;
        IsEdgeSuppressedByMaximized = value;
        MaximizedEdgeSuppressionChanged?.Invoke(value);
    }

    private void SetHoverFeedback(bool value)
    {
        if (IsHoverFeedbackActive == value) return;
        IsHoverFeedbackActive = value;
        HoverFeedbackChanged?.Invoke(value);
    }

    private static ScreenRect ExpandRect(ScreenRect rect, double margin) =>
        rect.Width > 0 && rect.Height > 0
            ? new(rect.X - margin, rect.Y - margin, rect.Width + margin * 2, rect.Height + margin * 2)
            : default;

    private void SetState(AutoHideState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(state);
    }

    private static bool ContainsPoint(ScreenRect rect, Point32 cursor) =>
        rect.Width > 0 && rect.Height > 0 && rect.Contains(cursor.X, cursor.Y);

    private static bool IsCursorOver(Point32 cursor, ScreenRect dock, ScreenRect? popup, ScreenRect physicalEdge) =>
        dock.Contains(cursor.X, cursor.Y) ||
        (popup is ScreenRect p && p.Contains(cursor.X, cursor.Y)) ||
        ContainsPoint(physicalEdge, cursor);

    private static bool IsAnyMouseButtonDown() =>
        (GetAsyncKeyState(VkLButton) & 0x8000) != 0 ||
        (GetAsyncKeyState(VkRButton) & 0x8000) != 0 ||
        (GetAsyncKeyState(VkMButton) & 0x8000) != 0;

    public static bool TryGetCursorPoint(out (int X, int Y) point)
    {
        if (GetCursorPos(out var p))
        {
            point = (p.X, p.Y);
            return true;
        }
        point = default;
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point32 { public int X; public int Y; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Point32 point);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
}
