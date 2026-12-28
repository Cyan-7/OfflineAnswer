# OfflineAnswer Telemetry Worker (Cloudflare Worker + D1)

无需绑定信用卡或支付方式（Cloudflare 免费额度：5 GB 存储 / 每日 10 万次写入 / 每日 500 万次读取）。

接收客户端后台自动上报的**已脱敏** `OfflineAnswer.log`（gzip JSONL），校验后写入 Cloudflare D1 `log_batches` 表。客户端 `src/LogUploadService.cs` 无需任何修改。

## 1. 创建 D1 数据库并初始化表

```powershell
cd D:\Dev\Projects\OfflineAnswer\tools\telemetry-worker
npm install
npx wrangler login

# 创建免费 D1 数据库，终端会输出 database_id
npx wrangler d1 create offlineanswer-logs
```

把输出的 `database_id` 填进 `wrangler.toml` 的 `REPLACE_WITH_D1_DATABASE_ID`，然后初始化表结构：

```powershell
npx wrangler d1 execute offlineanswer-logs --remote --file=./schema.sql
```

## 2. 配置访问密钥并部署

```powershell
# 生成两串 32 位随机密钥，复制记好
-join ((48..57)+(65..90)+(97..122) | Get-Random -Count 32 | ForEach-Object {[char]$_})
-join ((48..57)+(65..90)+(97..122) | Get-Random -Count 32 | ForEach-Object {[char]$_})

# 第一串：客户端上传密钥
npx wrangler secret put INGEST_TOKEN

# 第二串：管理员查看密钥
npx wrangler secret put ADMIN_TOKEN

# 正式部署
npm run deploy
```

部署完成后用浏览器打开 `https://offlineanswer-telemetry.<你的子域>.workers.dev/health`，看到 `{"ok":true}` 即成功。

## 3. 客户端接入（当前内部跑通阶段，无 UI 开关）

在 `D:\Dev\Projects\OfflineAnswer\.offlineanswer\log-upload.json` 写入：

```json
{
  "enabled": true,
  "endpoint": "https://offlineanswer-telemetry.<你的子域>.workers.dev/v1/logs",
  "token": "<INGEST_TOKEN>"
}
```

启动 `OfflineAnswer.exe` 等待约 20 秒，即可自动上传。

## 4. 查看已上报日志

```powershell
# 列出最近批次（可加 ?day=2026-12-28&host=<host>&limit=50）
Invoke-RestMethod -Headers @{ Authorization = "Bearer <ADMIN_TOKEN>" } `
  "https://offlineanswer-telemetry.<你的子域>.workers.dev/v1/logs" | ConvertTo-Json -Depth 5

# 按 batch id 下载原始 JSONL
Invoke-RestMethod -Headers @{ Authorization = "Bearer <ADMIN_TOKEN>" } `
  "https://offlineanswer-telemetry.<你的子域>.workers.dev/v1/logs/download?id=<BATCH_ID>"
```

也可以直接在 Cloudflare 控制台 **Workers & Pages → D1 → offlineanswer-logs → Console** 里用 SQL 查询。
