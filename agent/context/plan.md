---
status: active
updated: 2026-12-14
---

# 当前进度

## 当前目标

验证 0.1.20 在三屏开机后恢复主屏底部的 7 个分类文件夹。0.1.19 现场观察到七个窗口均位于 (-98, 908)。

## 最近一次验证

- 提交 `45f2a79`，Windows，.NET SDK 10.0.300，仓库根目录。`dotnet run --project tests/PinDock.Tests -c Release` 通过。坐标样例见 `tests/PinDock.Tests/Program.cs`。
- `node doc/codemap.mjs --check` 通过。解析诊断从 207 增至 208，增量来自测试文件。依赖配置见 `doc/CODE_MAP.md`。
- `powershell -ExecutionPolicy Bypass -File scripts/build-installer.ps1` 已生成 `dist/PinDock-Setup-0.1.20.exe`。上述结果来自本次开发会话，测试控制台输出未单独归档。

## 下一步

实际升级与冷启动待验。现场核对主屏及停靠设置，确认 7 个文件夹在主屏底部分开显示，退出再启动后仍能恢复。若异常，操作前比对窗口矩形、各屏工作区和 desktop-boxes.json 中的 IconX、IconY、MonitorDeviceName。

## 最后更新

2026-12-14 / Codex
