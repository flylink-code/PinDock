---
status: active
updated: 2026-12-14
---

# PinDock 需求摘要

## 事实源

- `README.md` 提供早期功能概览，0.1.20 的变更见 `CHANGELOG.md`。
- `tests/PinDock.Tests/Program.cs` 中的 TestDesktopMonitorRestore 记录本次坐标恢复的验收样例。
- `src/PinDock/Desktop/DesktopBoxManager.cs` 记录停靠布局重叠时的处理条件。

## 当前结论

现场反馈与测试用例确认，多屏启动后原有可见位置的分类文件夹应分开显示。当前实现对停靠模式下同坐标的文件夹重新排列，自由布局保留手动位置。

## 未决项

旧版退出后若已保存重叠坐标，需由现场测试确认升级后能恢复停靠布局。

## 最后更新

2026-12-14 / Codex
