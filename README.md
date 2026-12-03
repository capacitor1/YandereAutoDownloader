# YandereAutoDownloader

自动检查并下载 [Yande.re](https://yande.re/post) 图片。

> 目前不实现按 Tags 筛选。程序**不会改动图片本身**（不写入 EXIF 等元数据），以保证下载文件的 HASH 与站点一致。

## 主要功能

- 每隔 N 小时检查一次 posts，并按 ID 顺序把新内容下载到本地文件夹。
- **断点续传**：先写 `<文件名>.tmp` + `<文件名>.tmp.state` 状态侧车，字节完整并通过校验后才原子重命名成正式文件名。任何时刻强制结束进程、蓝屏或断电都不会留下“看起来正常但其实残缺”的图片。
- **实时状态**：游标与正在下载的文件写在程序根目录的 `YandereAutoDownloader.state.json`，每处理完一张图就更新。下次启动自动恢复，无需再手动输入初始 ID。
- **本地网络监控台**：普通运行日志不再输出到控制台，而是进入 100 行的环形缓冲区，通过 `http://127.0.0.1:59001/` 以纯文本形式查看。
- **无限重试但不再盲目**：网络超时、连接中断、5xx、429 会以指数退避（带抖动，有上限）一直重试并保留已下载字节；403/404/410 等确定性错误只重试有限次数后放弃该图片。放弃时不会留下任何占位文件：已下载的半成品（`.tmp` 与侧车）会被删除，只保留 `<id>.json` 元数据，游标随即越过该 post。
- **JSON 配置**：配置文件为 `YandereAutoDownloader.json`，格式严格校验，不再支持旧的 INI 配置。

## 开始使用

1. 把程序放在任意文件夹，双击运行。
2. 首次运行会自动生成默认配置 `YandereAutoDownloader.json` 与状态文件 `YandereAutoDownloader.state.json`。
3. 程序默认从**当前最新**的 post 开始，只下载之后的新内容。若要补下更早的内容，把 `startPostId` 设为“最后一个已下载的 ID”再启动一次（该 ID 本身会被跳过）。

程序会按配置自动运行，无需人工干预。需要退出时直接关闭即可：正在下载的文件已落在 `.tmp` 中，下次启动会从断点继续。

## 配置文件

`YandereAutoDownloader.json`，与程序同目录。默认值如下：

```json
{
  "downloadPath": "YandereAutoDownloader_Files",
  "intervalHours": 1,
  "httpTimeoutSeconds": 10,
  "startPostId": 0,
  "maxRetryDelaySeconds": 60,
  "monitor": {
    "enabled": true,
    "port": 59001
  }
}
```

| 字段 | 说明 |
| --- | --- |
| `downloadPath` | 图片保存路径。相对路径以程序目录为基准；也支持绝对路径。 |
| `intervalHours` | 两轮检查之间的间隔，单位小时，可为小数。 |
| `httpTimeoutSeconds` | 单次 HTTP 连接/读取的静默超时（秒）。触发后保留已下载字节并重试。 |
| `startPostId` | 仅用于**首次运行**的起始游标（0 表示从当前最新 post 开始）。之后一律以状态文件为准。 |
| `maxRetryDelaySeconds` | 指数退避的等待上限（秒）。 |
| `monitor.enabled` | 是否开启本地日志监控台。 |
| `monitor.port` | 监控台监听的本地端口，仅绑定 `127.0.0.1`。 |

配置格式错误时程序会把原因写到 stderr 并退出（返回码 2），不会带着错误参数继续跑。

## 实时状态与断点续传

- `YandereAutoDownloader.state.json` 只保存两项内容：已处理到的最新 post ID，以及当前正在下载的文件信息。**不记录日志、不记录错误历史**，因此文件大小恒定，长期无人值守也不会膨胀。
- 每张图片的下载过程中：
  - 元数据（post 原始 JSON）先写入 `<id>.json`；
  - 图片字节写入 `<id>.<ext>.tmp`；
  - 断点信息（ETag、文件总长、已校验偏移）写入 `<id>.<ext>.tmp.state`；
  - 下载完成且大小/MD5 校验通过后，`File.Move` 原子重命名为 `<id>.<ext>`。
- 续传时使用 `Range: bytes=<offset>-` 并携带 `If-Range: <ETag>`。若站点返回 200（忽略 Range）或 ETag 变化，程序会安全地从头重下，不会拼接不一致的数据。
- 若图片本身永久不可用（403/404/410 等），半成品与侧车会被删除，**不会生成任何图片文件或占位文件**，仅保留 `<id>.json` 元数据。

## 本地网络监控台

- 地址：`http://127.0.0.1:<monitor.port>/`，仅根路径 `/` 可用；其他任何路径一律 404。
- 返回最近 100 行日志的纯文本，适合浏览器或任意 HTTP 客户端轮询。
- 只绑定回环地址，不对外网开放；`HEAD` 可用，其他方法返回 405。
- 端口被占用时程序仍会正常运行，只是本轮没有监控台（日志仅留存在内存中）。

## 控制台输出

- 正常运行**不打印日志**，避免无人值守时控制台被刷屏。
- 只有无法继续的致命错误（例如下载目录无法创建）和配置错误会写 stderr。

## 构建

```powershell
dotnet publish -c Release -r win-x64 `
  -p:PublishSingleFile=true -p:SelfContained=false
```

产物为单个 `YandereAutoDownloader.exe`（约 220 KB），依赖目标机器已安装 .NET 8 Runtime（仅需 `Microsoft.NETCore.App 8.x`，不需要桌面运行时）。若目标机器未安装运行时，请先安装 .NET 8 Runtime。

