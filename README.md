# OfflineAnswer

**OfflineAnswer** 是一款面向 Windows 10 (22H2+) / Windows 11 x64 的便携式通用智能桌面助手，基于 **.NET 8**、**Avalonia UI** 与本地 **llama.cpp** 推理引擎构建，坚持**离线优先、结论可核验**，支持划词、框选截图、批量多题、历史追问、本地知识库检索、高精度计算以及可选的在线 OpenAI 兼容服务。

支持本机完整运行、U 盘直跑与复制独立运行，低配设备自动安全降级，高配设备按实测硬件能力自适应调度。

## 核心特性

- **可替换本地基座与离线推理**：内置 `llama.cpp` 推理引擎（自动适配 Vulkan GPU / CPU 加速），通过统一基座注册表与 GGUF 检查器兼容多规格本地模型（默认提供 **Qwen3.5 2B / 4B** 等官方清单），支持 ModelScope / HF-Mirror / HuggingFace 多镜像、分块断点续传、完整性签名校验与资产隔离。
- **划词、截图与输入三轨保真**：支持多屏混合 DPI（Per-Monitor V2）逐屏定格框选截图与划词采集；输入管线按 `Raw`（原始输入）、`Verbatim`（保真结构）与 `Search`（检索文本）三轨分流，保护数字、单位、公式、选项映射与历史上下文依赖。
- **统一编排、多维预算与流守卫核验**：采用单写者请求编排、请求代次与不可变快照，支持批量多题原子预算预扣与幂等结算；通过思考 / 正文 / 墙钟三预算与环形窗流守卫拦截复读、震荡和截断，并结合分项核验与高精度计算工具输出可核验结论。
- **个人离线知识库与可替换 OCR**：支持将 TXT、MD、DOCX、PDF 放入 `library` 文件夹离线解析与检索；文档解析与 OCR 运行在独立受控 Worker 进程中，随包集成 **PP-OCRv6 small**（ONNX Runtime CPU 离线运行，支持回退 Windows OCR），基于统一快照分段索引提供精确键、字符、全文与语义向量混合检索，并支持显式授权下的可选在线知识编译。
- **严格隐私边界与可选在线服务**：在线模式默认关闭，所有网络外发经集中式出网网关按端点、位置与用途显式授权；API Key 按实例与规范化接口地址隔离存储在 Windows 凭据管理器中，远端仅允许 HTTPS，断网或本地失败时绝不静默切换云端。
- **悬浮回答小窗、安全交付与事务化更新**：短答紧凑收起、长答与代码自动扩高，支持 Markdown 渲染、代码块一键复制与换行切换、历史翻页与追问；剪贴板写入受安全交付栅栏保护，避免覆盖用户新内容；内置多镜像自动更新，支持清单验签、三方所有权比对与健康检查超时自动回滚。

## 系统架构

OfflineAnswer 采用分层架构设计，核心业务逻辑与 UI、Windows 平台 API 及具体模型/厂商实现解耦：

```text
Desktop UI & Delivery (Avalonia / Tray / AnswerWindow / DeliveryFence)
        │  不可变状态投影 & 安全交付栅栏
        ▼
Core Orchestration & Verification (src/Core)
  ├── 会话工作区与单写者编排 (RequestSession / AnswerOrchestrator / BatchCoordinator)
  ├── 多维预算账本与路由调度 (BudgetLedger / AdaptivePolicy / InferencePlanner)
  ├── 输入三轨保真与布局解析 (InputPipeline / QuestionLayout)
  ├── 流守卫、分项核验与计算 (ProseGuard / AnswerReview / ToolRuntime)
  └── 进程监管、槽位六态与资源治理 (RuntimeGuard / SlotDrain / ResourceGovernor)
        │  强类型契约与扩展接口 (src/Contracts)
        ▼
Foundations, Storage & Adapters (src/Foundations & Adapters)
  ├── 基座注册、GGUF 检查、方言与推理后端 (FoundationRegistry / GgufInspector / LocalTextProtocol)
  ├── 可替换 OCR 与文档解析 Worker (PaddleOCR / Windows OCR / PDF / DOCX)
  ├── 三区存储与统一快照分段索引 (Facts / Artifacts / Derived Lexical & Vector)
  └── 集中式出网网关与在线服务适配 (EgressGateway / OpenAI-Compatible SSE)
        │
        ▼
Platform Windows (src/Platform)
  └── 热键、剪贴板、逐屏截图宿主、Job Object 进程托管、凭据与硬件性能探测
```

### 子系统职责一览

| 层次 | 子系统 | 核心职责 |
| --- | --- | --- |
| **契约与组合** | 基础契约与扩展 / 应用组合与配置 | 强类型契约、配置原子读写与迁移、实例/凭据/热键双重隔离、可插拔领域扩展 |
| **输入与理解** | Windows 采集与通用输入 / OCR 与文档解析 | 多屏 DPI 截图与无干扰划词采集、三轨保真输入、独立 Worker 隔离解析 PDF/DOCX/OCR |
| **编排与核验** | 会话编排与预算 / 流守卫、核验与计算 | 单写者任务协调、批量两级预算与幂等结算、三预算流监控、分项核验与确定性计算 |
| **基座与资源** | 基座平台与资产 / 进程监管与资源治理 | 跨模型/后端适配、资产校验与分片安装、Job Object 进程托管、槽位六态观测与便携降级 |
| **知识与在线** | 存储与混合检索 / 在线服务与隐私网关 | 统一快照分段索引、词法/精确/向量混合排序、集中式出网授权、可选在线推理与知识编译 |
| **交付与评测** | 桌面投影与事务更新 / 无头隔离评测 | 悬浮窗增量投影、安全剪贴板交付、验签与回滚更新、四层无头隔离评测 |

## 下载与安装

> 🚀 **[点击这里高速下载最新版安装包（Windows x64，自动同步最新版）](https://dl.cyanhost.me/setup.exe)**

1. 下载并运行 **`OfflineAnswer-Setup-vX.Y.Z-win-x64.exe`**：
   - 🚀 **国内高速直链（推荐）**：[一键下载最新版安装包](https://dl.cyanhost.me/setup.exe)
   - 🌐 **GitHub Releases（备用）**：前往 [Releases 页面](https://github.com/Cyan-7/OfflineAnswer/releases/latest) 查看历史版本与更新说明
   - 安装包免管理员权限，默认安装到 `%LocalAppData%\Programs\OfflineAnswer`。
   - 已内置 `llama.cpp` 推理引擎与离线 OCR 模型，**不包含本地大模型权重**，体积轻量。
2. 启动后在系统托盘右键打开 **设置**：
   - **离线使用**：前往 **本机模型** 页面按需下载本地模型（如 Qwen3.5 2B / 4B）。
   - **在线使用**：前往 **在线服务** 页面启用并填入 OpenAI 兼容接口地址、模型与 API Key。
3. **自动更新**：已安装用户无需手动下载更新包，程序会在后台检测并执行带校验与回滚保护的更新，保留用户配置、资料库与已下载模型。

## 本地调度与资料库使用

- **自适应硬件调度**：选择「自动」后，程序按可用 Vulkan 设备、显存、系统内存、处理器核心及模型所在存储介质动态分配负载与线程数，并按设备与模型指纹记录性能档案（`.offlineanswer/runtime-profile.json`，不含题目或答案，删除即可重置）。
- **本地资料库**：将 TXT、MD、DOCX 或 PDF 文件放入程序目录旁的 `library` 文件夹即可离线索引。划词与截图共用同一套核对边界：严格核对题干、数值、单位与完整选项，拒绝在选项乱序、缺项或冲突时错误套用旧答案，普通参考命中不降低推理预算；仅经过显式外部授权的来源才可作为权威答案依据。
- **中断保护**：因超时、复读、长度上限或断流中断时，已有正文会标记为“未完成”并保留在历史记录中，不自动写入剪贴板，支持手动复制或重新作答。

## 默认快捷键

| 功能 | 默认快捷键 | 说明 |
| --- | --- | --- |
| 划词答题 | `Ctrl + L` | 发送当前选中文字 |
| 框选截图 | `Ctrl + S` | 拖拽时按 `Esc` 或右键取消 |
| 重新启动 | `Ctrl + Alt + Shift + R` | 关闭本地引擎并重启程序 |
| 退出程序 | `Ctrl + Alt + Shift + X` | 关闭本地引擎并退出 |

> 快捷键可在“设置 → 快捷键”中自定义；若与其他软件冲突，界面会标注“（未注册）”或“（已占用）”；截图快捷键在当前模式启用视觉输入后生效。

## 从源码构建与测试

环境要求：Windows x64、**.NET 8 SDK**、**PowerShell 7**（运行缓存基准脚本另需 Node.js）。

```powershell
# 发布到当前仓库根目录（生成 OfflineAnswer.exe 与 .offlineanswer/）
pwsh -NoProfile -File ./tools/Publish-App.ps1

# 运行统一无交互回归测试（含安全护栏、协调、输入、槽位恢复、更新、模型管理与四层隔离评测）
pwsh -NoProfile -File ./tools/Test-Regression.ps1
```

## 目录结构

```text
OfflineAnswer/
├── src/
│   ├── Contracts/               # 强类型契约与扩展接口
│   ├── Core/                    # 请求编排、预算账本、输入管线、流守卫与槽位运行时
│   ├── Foundations/             # 基座注册、GGUF 检查与本地推理协议适配
│   ├── Platform/                # Windows 宿主、截图、消息与硬件性能探测
│   ├── UI/                      # Avalonia 悬浮窗、设置页、托盘菜单与动效控件
│   └── *.cs                     # 应用入口、模型资产管理、资料库、OCR 与自动更新模块
├── tests/
│   ├── Regression/              # 回归测试套件
│   ├── Evaluation/              # 四层无头隔离评测框架（RawModel / Prompted / WithKnowledge / EndToEnd）
│   └── CacheWorkload/           # 缓存与上下文基准负载
├── tools/                       # 构建、回归、打包、缓存基准与发版脚本
├── .offlineanswer/              # 随包静态资源（使用说明、知识库、开源许可证）
└── .github/workflows/release.yml # GitHub Actions 自动构建与发版工作流
```

## 开源许可与第三方致谢

本项目依赖并遵循以下组件与模型的开源协议，完整许可文本位于 [`.offlineanswer/licenses/`](.offlineanswer/licenses/)：

- **llama.cpp**（MIT License）
- **Qwen3**（Apache-2.0 License）
- **PaddleOCR / ONNX Runtime**
- **.NET Runtime / Windows Desktop**
- **Avalonia UI** & **Markdig**
