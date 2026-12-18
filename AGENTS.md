# PinDock 开发规范

- 实现、排查及交付前阅读 `agent/rules/10-code.md`，遵守工程实践、异常处理和根因修复要求。
- 在 Windows 仓库根目录执行 `dotnet run --project tests/PinDock.Tests -c Release` 验证，构建环境见 `agent/context/software.md`。
- 提交与推送前查阅 `agent/rules/20-git.md`。

## 版本与安装包构建规范

- **版本号管理**：项目起始版本为 `0.1.0`，当前版本以 `src/PinDock/PinDock.csproj` 中的 `<Version>` 为准，同步维护 `installer/PinDock.Setup/PinDock.Setup.csproj` 与 `installer/PinDock.iss` 中的版本号。每次发布新版本时同步递增版本号并更新 `CHANGELOG.md`。
- **直接编译安装包**：代码修改与测试验证完成后，直接运行打包脚本生成可分发的独立安装包：
  ```powershell
  powershell -ExecutionPolicy Bypass -File scripts\build-installer.ps1
  ```
  产物输出至 `dist\PinDock-Setup-<Version>.exe`（同名 `.sha256` 校验文件用于在线升级完整性校验，发布时需与安装包一并上传），支持自动读取历史安装目录与勾选项、图形向导安装、静默覆盖升级（`/SILENT`）与标准卸载（`--uninstall`）。
- **Microsoft Store (MSIX) 与 WinGet 清单生成**：
  - 生成微软商店 `.msix` 自包含上传包：`powershell -ExecutionPolicy Bypass -File scripts\build-msix.ps1`（输出至 `dist\PinDock-<Version>-x64.msix`）。
  - 生成 WinGet 官方软件源清单：`powershell -ExecutionPolicy Bypass -File scripts\generate-winget-manifest.ps1`（输出至 `installer\winget\flylink-code.PinDock\<Version>\`）。
  - 上架指南与审核说明见 `doc/MICROSOFT_STORE_GUIDE.md`，商店隐私政策地址为 `PRIVACY.md`。
- **GitHub 升级与国内镜像**：
  - 在线升级通过 `UpdateService` 查询 `https://api.github.com/repos/flylink-code/PinDock/releases/latest` 并匹配 `.exe` 安装包资产。
  - 设置中提供「使用国内镜像加速」（`UseGithubMirror`）开关与镜像前缀配置（`GithubMirrorUrl`，默认 `https://ghfast.top/`，支持切换内置源或自定义输入），改动升级逻辑时需保持镜像加速与直连兼容。

## 代码地图

- 已知符号用 `node doc/codemap.mjs --find <名字>`；已知文件用 `--outline <文件>`；按模块浏览 `doc/CODE_MAP_INDEX.md`。
- `--map` 和 `doc/codemap/hubs.md` 仅反映支持的导入边；本项目 C# 只有声明索引，没有引用边，不能用枢纽排行或零引用判断依赖。调用关系和 XAML 关联用源码、`rg` 或 LSP 确认。
- 代码文件增删改后运行 `node doc/codemap.mjs`，再运行 `node doc/codemap.mjs --check`；诊断变化须检查并说明。
- 生成器独占 `doc/CODE_MAP_INDEX.md` 和 `doc/codemap/`，不要手改；使用说明见 `doc/CODE_MAP.md` 和 `doc/codemap-guide.md`。

<!-- agent-kit:begin -->

## Agent 主路由（agent-kit）

按任务从 `agent/index.md` 选读规则、手册和事实卡。

- 只问问题、要方案或评审时不改文件。行动边界和证据判断见 `agent/rules/00-global.md`。
- 接手工程时查 `agent/context/software.md` 的运行与验证命令，读 `agent/context/plan.md` 对齐进度。

本节由 agent-scaffold 生成与维护；重复执行只替换本节。**本节之外的既有约定优先**，冲突时以项目原有规则为准。
<!-- agent-kit:end -->