# 自动更新与 GitHub Release 发布指南

本程序采用 **GitHub Releases + 多级 HTTPS 镜像回退** 的自动更新机制（不提供 UI 开关，联网时自动静默检查、下载、校验并在空闲时平滑重启更新；断网或离线使用时静默跳过，不影响本地答题）。

## 1. GitHub 仓库配置

在 [UpdateConfig.cs](../src/UpdateConfig.cs) 中已配置仓库与默认镜像。

- `DefaultRepository`：`"Cyan-7/OfflineAnswer"`。
- `DefaultMirrorPrefixes`：可把自建的 Cloudflare Worker 或反向代理前缀放在列表最前面；末尾保留 `""` 表示直接访问 `https://github.com/...` 兜底。
- `ManifestPublicKeyPem`（可选）：填入 ECDSA P-256 公钥 PEM 后，客户端会强制验证 `update-manifest.json` 的数字签名。

程序版本只在 [OfflineAnswer.csproj](../src/OfflineAnswer.csproj) 的 `<Version>` 中维护。构建时由它生成程序集版本和 Windows 清单。发布脚本的 `-Version` 参数仅校验预期版本，无法覆盖项目版本。GitHub 标签应为 `vX.Y.Z`，与项目版本不符时工作流会在打包前终止。

## 2. 生成发布产物

使用 .NET 8 SDK 和 PowerShell 7 运行 [Package-Update.ps1](../tools/Package-Update.ps1)。只有生成首次安装包或随包更新引擎时才需要本地引擎文件。

```powershell
# 日常更新（不含 engine-13045 与 GGUF 模型），同时生成首次安装用 NoModel 包（默认自动使用 origin 仓库 Cyan-7/OfflineAnswer）
pwsh -NoProfile -File tools/Package-Update.ps1 -Notes "修复若干问题"

# 从全新检出的仓库只打更新包（在 PowerShell 7 中执行）
./tools/Package-Update.ps1 -IncludeFullInstaller:$false

# 升级了 llama.cpp 推理引擎时，带上 -IncludeEngine
pwsh -NoProfile -File tools/Package-Update.ps1 -IncludeEngine

# 启用清单签名时，传入 ECDSA P-256 私钥 PEM 路径
pwsh -NoProfile -File tools/Package-Update.ps1 -SigningKeyPath "C:\path\to\private.pem"
```

默认会在 `dist/` 生成：

1. `OfflineAnswer-Update-vX.Y.Z.zip`：轻量自动更新包（不含 `model/`、`config.json`、`library/`）。
2. `OfflineAnswer-vX.Y.Z-win-x64-NoModel.zip`：GitHub 首次安装用无模型包（含 `engine-13045/` 和默认 `config.json`，不含 `model/`）。
3. `update-manifest.json`：包含版本号、下载地址、文件大小、SHA-256、可选镜像列表与可选签名。

U 盘 / 网盘离线完整包（含本地 GGUF 模型）继续使用 [Package-Portable.ps1](../tools/Package-Portable.ps1)。

## 3. 上传到 GitHub Releases

推送版本标签后，[发布工作流](../.github/workflows/release.yml) 会自动在 Windows Runner 上运行回归检查、打包并发布 `OfflineAnswer-Update-vX.Y.Z.zip` 与 `update-manifest.json` 到 GitHub Releases。

本地运行 `Package-Update.ps1` 时，还会额外生成含推理引擎 `engine-13045/` 的 `OfflineAnswer-vX.Y.Z-win-x64-NoModel.zip`，可按需手动补充上传作为首次下载包。

1. 将 `<Version>` 升至新版本，提交后在 PowerShell 中运行 `$tag = 'v' + (& ./tools/Get-ReleaseVersion.ps1)`，然后运行 `git tag -a $tag -m $tag`。
2. 运行 `git push origin master $tag`，等待 Actions 自动创建 Release。
3. 如需提供首次安装无模型包，将本地生成的同版本 NoModel ZIP 补充上传到该 Release 附件。

## 4. 安全与回滚机制

- 更新包必须通过 **文件大小 + SHA-256 校验**、**ZIP 魔数检测**、**防路径穿越（Zip Slip）审计**，且禁止包含 `config.json`、`library/`、`.offlineanswer/model/` 等受保护的用户数据路径。
- 下载文件在校验解压或下载失败后清除。更新助手从 `.offlineanswer/temp` 运行，下一次启动时清理超过两分钟的旧更新暂存目录。
- 更新助手使用 `.offlineanswer.rollback` 临时保存将被替换的文件。新进程确认健康或恢复成功后立即删除快照。健康检查超时或恢复失败时保留现场供排查。
- 若新版本启动异常退出，会自动回滚并写入 `.offlineanswer/update-state.json` 的 `failed_versions` 列表，避免无限重复下载坏版本。

## 5. 本地调试与验证

- **跳过自动更新**（开发调试防误覆盖）：启动时传入 `--no-update`；此外在 `src\bin\*` 非便携目录中默认不触发自动更新。
- **指定测试清单地址**：设置环境变量 `OFFLINEANSWER_UPDATE_MANIFEST_URL`（如本地回环 `http://127.0.0.1:8080/update-manifest.json`）即可覆盖默认 GitHub 地址进行联调。
- **自动化回归测试**：
  ```powershell
  dotnet run --project tests/Regression/Regression.csproj -c Release -- --update-smoke
  ```

## 6. 本地模型镜像装卸（方案 a / b 统一链路）

程序本体与 GGUF 本地大模型解耦，运行期统一通过 `.offlineanswer/model/` 是否存在有效模型文件来判断：

- **方案 a（GitHub 无模型包）**：首次启动发现没有任何本地模型时，自动从国内镜像下载当前默认模型（主模型 + 配套 `mmproj` 视觉模块）；下载完成后自动挂载并进入「已就绪」。
- **方案 b（U 盘 / 网盘完整包）**：包内已带模型文件，启动即直接加载本地模型，零网络下载、纯离线可用；后续程序自动更新不会触碰 `model/` 目录。

### 镜像回退与校验
- 内置下载优先级：`ModelScope（魔搭社区）` → `HF-Mirror（hf-mirror.com）` → `HuggingFace` 直连。
- 支持 **HTTP Range 断点续传（`.part` 临时文件）**、**GGUF 文件头魔数校验**、**低速自动换源续传**、**磁盘剩余空间预检**与 **SHA-256 原子落盘**。
- 在「设置 → 本机模型」中支持按模型点击 **下载 / 继续 / 取消 / 补齐视觉 / 卸载**；卸载当前正在使用的模型前会自动停止 `llama-server.exe` 释放文件锁，并安全切换到其他已安装模型（若无其他模型则进入待安装状态）。

### 调试与验证参数
- **关闭启动时自动下载模型**：启动时传入 `--no-model-download`。
- **自定义模型镜像模板**：设置环境变量 `OFFLINEANSWER_MODEL_MIRROR_TEMPLATE`（支持 `{repo}` 与 `{file}` 占位符，例如 `http://127.0.0.1:9001/{repo}/{file}`）。
- **模型管理回归测试**：
  ```powershell
  dotnet run --project tests/Regression/Regression.csproj -c Release -- --model-smoke
  ```

## 7. 控制工作区体积

本次整理前，工作区约有 620 MiB 可再生文件。它们大多已被 Git 忽略，仍占用本地磁盘。常规更新包从独立暂存目录组装，清理这些文件不会等量缩小下载包。

| 来源 | 整理前约占用 | 后续处理 |
| --- | ---: | --- |
| 应用和回归项目各自的 `bin`、`obj` | 242 MiB | 两个自包含项目各复制一份运行库。发布改用临时构建目录，普通开发构建结束后可运行清理脚本。 |
| `dist` 中的更新包和安装包 | 133 MiB | 以前按版本命名后一直保留。成功打包后仅清理默认目录内同包型、同模型与视觉选项的较旧版本。自定义输出目录由调用者管理。 |
| `.build` 下的源码副本、试编译和评测输出 | 126 MiB | 代码历史用 Git 提交或标签保存。临时评测、截图放到 `.build`，结束后删除本次生成的目录。脚本不批量删除可能仍有价值的评测记录。 |
| 旧发布脚本保留的完整回滚副本 | 120 MiB | 本地发布只在替换期间保留临时恢复文件。历史版本从 Git 标签重新构建，引擎和模型需另行提供。 |

过期界面稿、审查截图与旧图标已从当前目录移除，仍可在 Git 历史中查询。保留[设计规范](design.md)和[图标源文件](AppLogo.svg)。运行中的启动器、运行库、引擎、模型、知识库、许可证、用户配置和个人资料均不属于清理目标。

在 PowerShell 7 中从仓库根目录执行以下命令。先停止使用开发构建的测试进程。

```powershell
./tools/Clean-Outputs.ps1 -Packages -WhatIf  # 预览编译目录和发布包
./tools/Clean-Outputs.ps1                    # 只清理两个项目的 bin 和 obj
./tools/Clean-Outputs.ps1 -Packages          # 同时清除已识别的发布包和更新清单
```

不要对整个工作区执行 `git clean -fdx`。本地模型、引擎和个人资料也在忽略列表中。
