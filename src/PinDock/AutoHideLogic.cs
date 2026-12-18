namespace PinDock;

public enum AutoHideState { Hidden, Visible }

public readonly record struct AutoHideRevealInput(
    long NowMs,
    AutoHideState State,
    bool Suppressed,
    bool RequireCursorExitFirst,
    bool CursorOverEdge,
    bool CursorOverVisibleHandle,
    bool CursorOverPhysicalEdge,
    bool CursorRetreatedFromPhysicalEdge,
    bool MouseButtonDown,
    bool IsMaximizedContext,
    int RevealDelayMs,
    MaximizedAutoHideMode MaximizedMode,
    int OutwardPushDelta);

public static class AutoHideLogic
{
    public const int EdgePushThreshold = 60;
    public const long EdgePushDecayWindowMs = 450;
    public const long EdgePushPhysicalDwellMinMs = 350;
    public const long EdgePushHandleDwellExtraMs = 250;
    public const long EdgePushHandleDwellMinMs = 450;
    public const long DoubleTouchMaxHoldMs = 1200;
    public const long DoubleTouchWindowMs = 800;

    public static bool ShouldStayVisible(bool popupOpen, bool dragging, bool dialogOpen, bool cursorOverDockOrPopup)
        => popupOpen || dragging || dialogOpen || cursorOverDockOrPopup;

    /// <summary>已收起时保持收起，展开只能由用户触发；已展开时在需要保持或延时未到时继续展开。</summary>
    public static AutoHideState NextState(AutoHideState current, bool stayVisible, bool hideDelayElapsed)
    {
        if (current == AutoHideState.Hidden) return AutoHideState.Hidden;
        return stayVisible || !hideDelayElapsed ? AutoHideState.Visible : AutoHideState.Hidden;
    }

    /// <summary>
    /// 类 macOS 智能避让：仅常驻 + 置顶 + 开启“最大化或大窗口遮挡时自动避让”且未被真正全屏压制时，
    /// 前台窗口在 Dock 所在显示器最大化或大窗口遮挡 Dock 区域才临时进入自动隐藏/边缘唤出状态。
    /// </summary>
    public static bool ShouldUsePersistentAvoidance(
        DisplayMode mode,
        bool topmost,
        bool avoidMaximizedWindows,
        bool suppressedByFullscreen,
        bool foregroundMaximized)
        => mode == DisplayMode.Persistent &&
           topmost &&
           avoidMaximizedWindows &&
           !suppressedByFullscreen &&
           foregroundMaximized;

    /// <summary>收起状态下通过光标进入边缘触发条区域来兜底唤出，防止触发条被遮挡或漏触发 MouseEnter 时无法呼出。</summary>
    public static bool ShouldRevealFromEdge(
        AutoHideState current,
        bool suppressed,
        bool cursorOverEdge,
        bool requireCursorExitFirst)
    {
        if (current != AutoHideState.Hidden || suppressed || requireCursorExitFirst)
            return false;
        return cursorOverEdge;
    }

    /// <summary>将原始鼠标相对位移投影到停靠边缘的向外方向，过滤沿边缘横向滑动的噪声。</summary>
    public static int ComputeOutwardPushDelta(DockEdge edge, int dx, int dy)
    {
        (int outward, int cross) = edge switch
        {
            DockEdge.Bottom => (dy, Math.Abs(dx)),
            DockEdge.Top => (-dy, Math.Abs(dx)),
            DockEdge.Left => (-dx, Math.Abs(dy)),
            DockEdge.Right => (dx, Math.Abs(dy)),
            _ => (0, 0)
        };
        if (outward < 0) return outward;
        return outward >= cross ? outward : 0;
    }
}

public sealed class AutoHideRevealTracker
{
    private enum DoubleTouchPhase { Idle, FirstTouch, WaitingSecondTouch }

    private MaximizedAutoHideMode lastEffectiveMode = MaximizedAutoHideMode.Normal;
    private long? hoverStartMs;
    private long? physicalDwellStartMs;
    private bool edgePushArmed;
    private int pushAccumulated;
    private long? lastPushMs;
    private DoubleTouchPhase doubleTouchPhase = DoubleTouchPhase.Idle;
    private long doubleTouchTimestampMs;

    public bool IsEdgePushArmed => edgePushArmed;
    public bool HasPendingState => hoverStartMs is not null || physicalDwellStartMs is not null || edgePushArmed || doubleTouchPhase != DoubleTouchPhase.Idle;
    public bool IsHoverFeedbackActive => hoverStartMs is not null || physicalDwellStartMs is not null || edgePushArmed || doubleTouchPhase == DoubleTouchPhase.FirstTouch;

    public void Reset()
    {
        hoverStartMs = null;
        physicalDwellStartMs = null;
        edgePushArmed = false;
        pushAccumulated = 0;
        lastPushMs = null;
        doubleTouchPhase = DoubleTouchPhase.Idle;
        doubleTouchTimestampMs = 0;
    }

    public bool Evaluate(in AutoHideRevealInput input)
    {
        if (input.State != AutoHideState.Hidden || input.Suppressed || input.RequireCursorExitFirst)
        {
            Reset();
            return false;
        }

        var effectiveMode = input.IsMaximizedContext ? input.MaximizedMode : MaximizedAutoHideMode.Normal;
        if (effectiveMode != lastEffectiveMode)
        {
            Reset();
            lastEffectiveMode = effectiveMode;
        }

        if (input.MouseButtonDown)
        {
            Reset();
            return false;
        }

        return effectiveMode switch
        {
            MaximizedAutoHideMode.HotkeyOnly => false,
            MaximizedAutoHideMode.Normal => EvaluateHoverDelay(input),
            MaximizedAutoHideMode.EdgePush => EvaluateEdgePush(input),
            MaximizedAutoHideMode.DoubleTouch => EvaluateDoubleTouch(input),
            _ => false
        };
    }

    private bool EvaluateHoverDelay(in AutoHideRevealInput input)
    {
        if (!input.CursorOverEdge)
        {
            hoverStartMs = null;
            return false;
        }

        if (input.RevealDelayMs <= 0)
        {
            hoverStartMs = null;
            return true;
        }

        hoverStartMs ??= input.NowMs;
        if (input.NowMs - hoverStartMs.Value >= input.RevealDelayMs)
        {
            hoverStartMs = null;
            return true;
        }

        return false;
    }

    private bool EvaluateEdgePush(in AutoHideRevealInput input)
    {
        if (input.CursorOverPhysicalEdge)
        {
            hoverStartMs = null;

            // 光标刚贴到物理边缘的首帧丢弃到达前惯性，仅累计贴边后继续向外推的位移压力。
            if (!edgePushArmed)
            {
                edgePushArmed = true;
                pushAccumulated = 0;
                lastPushMs = null;
                physicalDwellStartMs = input.NowMs;
                return false;
            }

            if (input.OutwardPushDelta < -12)
            {
                pushAccumulated = 0;
                lastPushMs = null;
            }
            else
            {
                if (lastPushMs is not null && input.NowMs - lastPushMs.Value > AutoHideLogic.EdgePushDecayWindowMs)
                    pushAccumulated = 0;

                if (input.OutwardPushDelta > 0)
                {
                    pushAccumulated += input.OutwardPushDelta;
                    lastPushMs = input.NowMs;
                }
            }

            if (pushAccumulated >= AutoHideLogic.EdgePushThreshold)
            {
                Reset();
                return true;
            }

            // 在物理屏幕最外缘持续停靠足够时长也可唤出，兼容无额外超程位移的触控板或远程桌面。
            physicalDwellStartMs ??= input.NowMs;
            long physicalDwellRequired = Math.Max(input.RevealDelayMs, AutoHideLogic.EdgePushPhysicalDwellMinMs);
            if (input.NowMs - physicalDwellStartMs.Value >= physicalDwellRequired)
            {
                Reset();
                return true;
            }

            return false;
        }

        edgePushArmed = false;
        pushAccumulated = 0;
        lastPushMs = null;
        physicalDwellStartMs = null;

        // 当用户主动把光标稳停在可见的 Pin 隐藏条上时，经更长防误触延时后也允许展开，避免视觉条看起来“毫无反应”。
        if (!input.CursorOverVisibleHandle)
        {
            hoverStartMs = null;
            return false;
        }

        hoverStartMs ??= input.NowMs;
        long handleDwellRequired = Math.Max(input.RevealDelayMs + AutoHideLogic.EdgePushHandleDwellExtraMs, AutoHideLogic.EdgePushHandleDwellMinMs);
        if (input.NowMs - hoverStartMs.Value >= handleDwellRequired)
        {
            Reset();
            return true;
        }

        return false;
    }

    private bool EvaluateDoubleTouch(in AutoHideRevealInput input)
    {
        switch (doubleTouchPhase)
        {
            case DoubleTouchPhase.Idle:
                if (input.CursorOverPhysicalEdge)
                {
                    doubleTouchPhase = DoubleTouchPhase.FirstTouch;
                    doubleTouchTimestampMs = input.NowMs;
                }
                return false;

            case DoubleTouchPhase.FirstTouch:
                if (input.CursorRetreatedFromPhysicalEdge)
                {
                    if (input.NowMs - doubleTouchTimestampMs <= AutoHideLogic.DoubleTouchMaxHoldMs)
                    {
                        doubleTouchPhase = DoubleTouchPhase.WaitingSecondTouch;
                        doubleTouchTimestampMs = input.NowMs;
                    }
                    else
                    {
                        doubleTouchPhase = DoubleTouchPhase.Idle;
                    }
                }
                return false;

            case DoubleTouchPhase.WaitingSecondTouch:
                if (input.NowMs - doubleTouchTimestampMs > AutoHideLogic.DoubleTouchWindowMs)
                {
                    doubleTouchPhase = input.CursorOverPhysicalEdge ? DoubleTouchPhase.FirstTouch : DoubleTouchPhase.Idle;
                    doubleTouchTimestampMs = input.NowMs;
                    return false;
                }
                if (input.CursorOverPhysicalEdge)
                {
                    Reset();
                    return true;
                }
                return false;

            default:
                doubleTouchPhase = DoubleTouchPhase.Idle;
                return false;
        }
    }
}
