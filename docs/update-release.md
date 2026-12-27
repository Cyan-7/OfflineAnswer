# 自动更新与 GitHub Release 发布指南

本程序采用 **GitHub Releases + 多级 HTTPS 镜像回退** 的自动更新机制（不提供 UI 开关，联网时自动静默检查、下载、校验并在空闲时平滑重启更新；断网或离线使用时静默跳过，不影响本地答题）。

## 1. GitHub 仓库配置

在 [UpdateConfig.cs](file:///d:/Dev/Projects/OfflineAnswer/src/UpdateConfig.cs) 中已配置仓库与默认镜像：

- `DefaultRepository`：`"Cyan-7/OfflineAnswer"`。
- `DefaultMirrorPrefixes`：可把自建的 Cloudflare Worker 或反向代理前缀放在列表最前面；末尾保留 `""` 表示直接访问 `https://github.com/...` 兜底。
- `ManifestPublicKeyPem`（可选）：填入 ECDSA P-256 公钥 PEM 后，客户端会强制验证 `update-manifest.json` 的数字签名。

> 说明：程序版本号统一以 [OfflineAnswer.csproj](file:///d:/Dev/Projects/OfflineAnswer/src/OfflineAnswer.csproj) 中的 `<Version>` 为准（当前为 `1.0.0`）。

## 2. 生成发布产物

运行 [Package-Update.ps1](file:///d:/Dev/Projects/OfflineAnswer/tools/Package-Update.ps1)：

```powershell
# 日常更新（不含 engine-13045 与 GGUF 模型），同时生成首次安装用 NoModel 包（默认自动使用 origin 仓库 Cyan-7/OfflineAnswer）
powershell -NoProfile -ExecutionPolicy Bypass -File tools/Package-Update.ps1 -Notes "修复若干问题"

# 升级了 llama.cpp 推理引擎时，带上 -IncludeEngine
powershell -NoProfile -ExecutionPolicy Bypass -File tools/Package-Update.ps1 -IncludeEngine

# 启用清单签名时，传入 ECDSA P-256 私钥 PEM 路径
powershell -NoProfile -ExecutionPolicy Bypass -File tools/Package-Update.ps1 -SigningKeyPath "C:\path\to\private.pem"
```

默认会在 `dist/` 生成：

1. `OfflineAnswer-Update-vX.Y.Z.zip`：轻量自动更新包（不含 `model/`、`config.json`、`library/`）。
2. `OfflineAnswer-vX.Y.Z-win-x64-NoModel.zip`：GitHub 首次安装用无模型包（含 `engine-13045/` 和默认 `config.json`，不含 `model/`）。
3. `update-manifest.json`：包含版本号、下载地址、文件大小、SHA-256、可选镜像列表与可选签名。

U 盘 / 网盘离线完整包（含本地 GGUF 模型）继续使用 [Package-Portable.ps1](file:///d:/Dev/Projects/OfflineAnswer/tools/Package-Portable.ps1)。

## 3. 上传到 GitHub Releases

推送 `v*` 标签（如 `v1.1.0`）后，[.github/workflows/release.yml](file:///d:/Dev/Projects/OfflineAnswer/.github/workflows/release.yml) 会自动在 Windows Runner 上运行回归检查、打包并发布 `OfflineAnswer-Update-vX.Y.Z.zip` 与 `update-manifest.json` 到 GitHub Releases。

本地运行 `Package-Update.ps1` 时，还会额外生成含推理引擎 `engine-13045/` 的 `OfflineAnswer-vX.Y.Z-win-x64-NoModel.zip`，可按需手动补充上传作为首次下载包。

1. 将 `<Version>` 升至新版本（例如 `1.1.0`），提交并打 tag `v1.1.0`。
2. 推送分支与标签到 GitHub（`git push origin master --tags`），等待 Actions 自动创建 Release。
3. 如需提供首次安装无模型包，将本地生成的 `dist/OfflineAnswer-v1.1.0-win-x64-NoModel.zip` 补充上传到该 Release 附件。

## 4. 安全与回滚机制

- 更新包必须通过 **文件大小 + SHA-256 校验**、**ZIP 魔数检测**、**防路径穿越（Zip Slip）审计**，且禁止包含 `config.json`、`library/`、`.offlineanswer/model/` 等受保护的用户数据路径。
- 更新由暂存目录中的新版本进程以 `--apply-update` 模式接管执行：备份被替换文件至 `.offlineanswer.rollback` → 原子替换 → 直接启动新版本 `.offlineanswer\OfflineAnswer.exe` 并监控健康状态。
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
