# OfflineAnswer

**OfflineAnswer** 是一款运行在 Windows 10 (22H2+) / Windows 11 x64 上的桌面托盘答题助手，基于 **.NET 8**、**Avalonia UI** 与本地 **llama.cpp** 推理引擎构建，支持划词、框选截图、离线资料库检索以及可选的在线 OpenAI 兼容服务。

## 核心特性

- **本地离线推理**：内置 `llama.cpp` 推理引擎（自动适配 Vulkan GPU / CPU 加速）；安装后可在软件内按需下载 **Qwen3.5 2B**（约 1.3 GB 权重 + 约 0.6 GB 视觉投影）与 **Qwen3.5 4B**（约 2.7 GB 权重 + 约 0.6 GB 视觉投影），支持 ModelScope / HF-Mirror / HuggingFace 多镜像、断点续传与 SHA-256 校验。
- **划词与截图双模式**：选中文字按答题快捷键，或按截图快捷键框选屏幕题目即可直接作答，结果自动写入系统剪贴板（若生成期间剪贴板已被修改，会保留新内容并提示）。
- **悬浮回答小窗与历史记录**：短答自动收起为紧凑高度，长答或代码自动扩高；支持 Markdown 渲染、代码块一键复制与切换换行、历史记录翻页，以及快捷切换本机模型或在线服务。
- **个人离线资料库**：将 TXT、MD、DOCX 或 PDF 文件放入程序目录旁的 `library` 文件夹即可离线检索；PDF 会通过 Windows OCR 自动识别并缓存到 `.offlineanswer\library-cache`。
- **可选在线服务与隐私保护**：在线模式默认关闭；API Key 按规范化接口地址单独保存在 Windows 凭据管理器中，远端接口仅允许 HTTPS，在线发送截图前需手动确认目标主机与模型。
- **GitHub 自动更新**：客户端通过多镜像自动检测 `update-manifest.json` 并在空闲时静默更新程序本体，保留用户配置、资料库与已下载的本地模型。

## 下载与安装

> 🚀 **[点击这里高速下载最新版安装包（Windows x64，自动同步最新版）](https://dl.cyanhost.me/setup.exe)**

1. 下载并运行最新版 **`OfflineAnswer-Setup-vX.Y.Z-win-x64.exe`**：
   - 🚀 **国内高速直链（推荐）**：[一键下载最新版安装包](https://dl.cyanhost.me/setup.exe)（无需点击 GitHub 底部慢速 Assets）
   - 🌐 **GitHub Releases（备用）**：前往 [Releases 页面](https://github.com/Cyan-7/OfflineAnswer/releases/latest) 查看历史版本与更新说明
   - 安装包免管理员权限，默认安装到 `%LocalAppData%\Programs\OfflineAnswer`。
   - 已内置 `llama.cpp` 推理引擎，**不包含本地模型文件**，体积轻量。
2. 启动后在系统托盘右键打开 **设置**：
   - **离线使用**：前往 **本机模型** 页面下载 2B 或 4B 模型。
   - **在线使用**：前往 **在线服务** 页面启用并填入 OpenAI 兼容接口信息与 API Key。
3. **自动更新**：已安装用户无需手动下载 `OfflineAnswer-Update-*.zip` 或 `update-manifest.json`，程序会在后台自动检测并提示更新。

## 默认快捷键

| 功能 | 默认快捷键 | 说明 |
| --- | --- | --- |
| 划词答题 | `Ctrl + L` | 发送当前选中文字 |
| 框选截图 | `Ctrl + S` | 拖拽时按 `Esc` 或右键取消 |
| 重新启动 | `Ctrl + Alt + Shift + R` | 关闭本地模型并重启程序 |
| 退出程序 | `Ctrl + Alt + Shift + X` | 关闭本地模型并退出 |

> 快捷键可在“设置 → 快捷键”中自定义；若与其他软件冲突，界面会标注“（未注册）”或“（已占用）”；截图快捷键在当前模式启用视觉输入后生效。

## 故障排查与自检

- 运行日志位于程序根目录 `OfflineAnswer.log`（超过 2 MB 自动滚动，最多保留 2 份归档），自动脱敏 `Bearer`、`sk-` 与用户目录路径。
- 在程序目录执行以下命令可运行自检：
  ```powershell
  .\OfflineAnswer.exe --self-test-fast   # 无模型快速自检（不与运行中实例冲突）
  .\OfflineAnswer.exe --self-test        # 完整模型自检
  ```

## 从源码构建

环境要求：Windows x64、**.NET 8 SDK**、**PowerShell 7**。

```powershell
# 发布到当前仓库根目录（生成 OfflineAnswer.exe 与 .offlineanswer/）
pwsh -NoProfile -File ./tools/Publish-App.ps1

# 运行回归测试
dotnet run --project tests/Regression/Regression.csproj -c Release -- --update-smoke
dotnet run --project tests/Regression/Regression.csproj -c Release -- --model-smoke
dotnet run --project tests/Regression/Regression.csproj -c Release -- --config-smoke
```

## 目录结构

```text
OfflineAnswer/
├── src/                         # 主程序源码（Avalonia UI、本地推理、自动更新等）
├── .offlineanswer/              # 随包静态资源（使用说明、知识库、开源许可证）
├── tests/Regression/            # 回归测试项目
├── tools/                       # 构建、打包、清理与发版脚本
└── .github/workflows/release.yml # GitHub Actions 自动构建与发版工作流
```

## 开源许可与第三方致谢

本项目依赖并遵循以下组件与模型的开源协议，完整许可文本位于 [`.offlineanswer/licenses/`](.offlineanswer/licenses/)：

- **llama.cpp**（MIT License）
- **Qwen3**（Apache-2.0 License）
- **.NET Runtime / Windows Desktop**
- **Avalonia UI** & **Markdig**
