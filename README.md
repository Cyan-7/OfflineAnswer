# OfflineAnswer

**OfflineAnswer** 是一款运行在 Windows 10 (22H2+) / Windows 11 x64 上的桌面托盘答题助手，基于 **.NET 8**、**Avalonia UI** 与本地 **llama.cpp** 推理引擎构建，支持划词、框选截图、离线资料库检索以及可选的在线 OpenAI 兼容服务。

## 核心特性

- **本地离线推理**：内置 `llama.cpp` 推理引擎（自动适配 Vulkan GPU / CPU 加速）；安装后可在软件内按需下载 **Qwen3.5 2B**（约 1.3 GB 权重 + 约 0.6 GB 视觉投影）与 **Qwen3.5 4B**（约 2.7 GB 权重 + 约 0.6 GB 视觉投影），支持 ModelScope / HF-Mirror / HuggingFace 多镜像、断点续传与 SHA-256 校验。
- **划词与截图双模式**：选中文字按答题快捷键，或按截图快捷键框选屏幕题目即可直接作答，结果自动写入系统剪贴板（若生成期间剪贴板已被修改，会保留新内容并提示）。
- **悬浮回答小窗与历史记录**：短答自动收起为紧凑高度，长答或代码自动扩高；支持 Markdown 渲染、代码块一键复制与切换换行、历史记录翻页，以及快捷切换本机模型或在线服务。
- **个人离线资料库**：将 TXT、MD、DOCX 或 PDF 文件放入程序目录旁的 `library` 文件夹即可离线检索；PDF 会通过本机 PP-OCRv6 small 自动识别并缓存到 `.offlineanswer\library-cache`。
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

## 本地性能调度

在设置中选择「自动」后，程序会在加载模型时核对可用的 Vulkan 设备、显存、系统内存和处理器核心。显存紧张时可以把部分模型层或视觉模块留在 CPU 上。手动选择「CPU」或「GPU」会限定推理后端。手动线程数同时用于读题和生成，最多使用当前进程可用的逻辑处理器数。

本机截图答题默认直接生成正文，首次截图可能需要加载视觉模块。选择题默认要求模型只写选项，多选连写，多题按题号分行。文字题保留自适应思考，要求解释或指定格式时按原题作答。截图始终保留原图，只有本机资料检索开启且有可用资料时才尝试一次 OCR。截图和 PDF 资料共用随包的 PP-OCRv6 small 模型，通过 ONNX Runtime 在 CPU 上离线运行，模型加载失败时回退到 Windows OCR。截图识别超时或未精确匹配时直接使用原图。

### 本地试题资料格式

划词和截图共用同一套试题核对规则。建议每题以独立的数字题号或 Markdown 标题开头，选项从 A 开始连续排列，每个选项单独一行。答案可填在题干括号里，也可以在选项之后另写一行“答案：B”或“答案：AC”。简答题在题干后另起一行写“答：”，再写完整要点。

程序会核对题干、数字、运算符和全部选项内容；原始资料缺乏可验证的选项独立性依据时，仅在选项完全同序且无重复、无冲突、上下文完整的情况下提供参考，乱序选择题会拒绝迁移旧答案并正常求解。命中选择题时只提供参考答案的文字，不触发按参考值找字母的捷径，也不因命中降低推理预算。缺项、重复选项、同题答案冲突、缺少上下文或多题无法逐一核对时会放弃参考。截图请尽量框全题干和所有选项，保留清晰的题号及上下标。

本版本生产环境默认暂停 `教师答案：` 直出：资料中的 `教师答案：`、`正确答案：`、`参考答案：`、`答：` 等正文标签均只作为符合条件的普通参考参与核对，不再绕过模型直出，也不读取任何临时授权 JSON 文件。面向用户的外部来源授权与撤销界面尚未交付，将在后续里程碑（`S1-007` / `S1-010`）提供；截图仍由模型核对原图。

因超时、复读、长度限制或断流而中断时，已有正文会标为“未完成”并留在历史中，不自动写入剪贴板。可手动复制或从更多菜单重新回答。等待超时后程序会检查本机引擎能否继续使用。

普通文字题根据实际生成速度和首段正文等待时间逐步调整后续请求的思考预算。短回答、取消和重试不会用于估算生成速度。自动模式下若核显持续偏慢，程序会在下一次正常加载时尝试 CPU，结合可比样本选择设备。正常作答期间不会因为速度波动而重新加载模型。

性能统计与限时故障记录保存在本机的 `.offlineanswer/runtime-profile.json`。可比配置共享解码吞吐，文字和截图的读题与等待时间分开统计。档案不保存题目、截图、思考过程或答案。退出程序后删除该文件即可重新学习。无法写入时仍可在当前会话调优。

## 默认快捷键

| 功能 | 默认快捷键 | 说明 |
| --- | --- | --- |
| 划词答题 | `Ctrl + L` | 发送当前选中文字 |
| 框选截图 | `Ctrl + S` | 拖拽时按 `Esc` 或右键取消 |
| 重新启动 | `Ctrl + Alt + Shift + R` | 关闭本地模型并重启程序 |
| 退出程序 | `Ctrl + Alt + Shift + X` | 关闭本地模型并退出 |

> 快捷键可在“设置 → 快捷键”中自定义；若与其他软件冲突，界面会标注“（未注册）”或“（已占用）”；截图快捷键在当前模式启用视觉输入后生效。

## 故障排查与自检

- 脱敏诊断保存在 `.offlineanswer/logs/diagnostics/OfflineAnswer.log`，默认增量上报，约 4 MiB 滚动，保留三份归档。旧版根目录日志启动时移入该目录，legacy 文件可能含个人路径。
- 详细答题记录默认开启，题目、回答、复制文本、参考资料和框选截图以明文按日期保存在 `.offlineanswer/logs/private/`，仅供本地回放。请勿分享整个日志目录。创建空文件 `.offlineanswer/logs/disable-private.txt` 即可从下一题起暂停详细记录，删除后恢复。历史记录可在退出后按日期清理。
- 每行是一条 JSON 诊断记录，包含 UTC 时间、构建版本、随机会话和请求编号。记录处理器、显卡及驱动、内存余量、调度参数、输入长度、耗时、吞吐、重试和故障分类。不写入题目、截图、答案、思考正文、文件名、服务地址或密钥。
- 开发者可用 PowerShell 7 执行 `./tools/Measure-Diagnostics.ps1 -Path ./.offlineanswer/logs/diagnostics/OfflineAnswer.log`。按构建、模型、档位和是否截图汇总。耗时统计仅含成功请求，生成速度只采用有效样本。首段正文时间从本地请求开始计算，包含等待模型就绪和资料检索。失败率的分母包含取消请求，取消单独计数。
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
