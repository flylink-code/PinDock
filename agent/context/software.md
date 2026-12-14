---
status: active
updated: 2026-12-14
---

# PinDock 软件与验证

## 事实源

- 当前版本、目标框架和 DPI 设置见 `src/PinDock/PinDock.csproj`。`README.md` 中的旧版本示例仅供参考。
- 测试入口见 `tests/PinDock.Tests/Program.cs`，打包流程见 `scripts/build-installer.ps1`。
- 声明索引见 `doc/CODE_MAP_INDEX.md`，生成依赖及 CODEMAP_REQUIRE_FROM 配置见 `doc/CODE_MAP.md`。

## 当前结论

源码确认，0.1.20 使用 .NET 10 Windows、WPF 和 WinForms 屏幕枚举。C# 调用关系和 XAML 绑定需查源码。

## 构建与最小验证

在 Windows 仓库根目录执行。测试程序运行成功时退出码为 0，末行包含 DesktopOrganizer。

```powershell
dotnet run --project tests/PinDock.Tests -c Release
```

完整构建用 `dotnet build PinDock.sln -c Release`。代码变更后按根规则生成并检查代码地图，测试通过后执行 `powershell -ExecutionPolicy Bypass -File scripts/build-installer.ps1`。

## 未决项

多屏登录后的实际窗口位置由现场验证，判据见 `agent/context/plan.md`。

## 最后更新

2026-12-14 / Codex
