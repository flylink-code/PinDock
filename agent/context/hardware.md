---
status: active
updated: 2026-12-14
---

# Windows 显示环境

## 事实源

- 0.1.20 屏幕枚举和主屏策略见 `src/PinDock/MonitorInfo.cs`。
- 坐标样例见 `tests/PinDock.Tests/Program.cs`，当前定位逻辑见 `src/PinDock/Desktop/DesktopOrganizerService.cs`。

## 当前结论

2026-12-14 现场实测三屏均为 1920×1080，96 DPI，主屏原点为 (0, 0)，左屏原点为 (-1920, 0)，右屏原点为 (1920, 0)。旧配置中的 DISPLAY1 当时对应左屏。自动化样例覆盖左屏和主屏。

## 未决项

显示器编号变化的具体时机待现场复核。下次冷启动前后对照设备名、主屏标记和工作区。

## 最后更新

2026-12-14 / Codex
