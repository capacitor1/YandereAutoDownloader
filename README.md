# YandereAutoDownloader

自动检查并下载[Yande.re](https://yande.re/post)图片。

由于程序简单，目前不能实现Tags筛选功能，也不支持将yandere的post信息存入图片EXIF。

## 主要功能

- 每隔N小时检查一次posts，并根据ID顺序更新本地文件夹的图片内容。

- 由于yande.re站和VPN软件的不稳定性（不清楚什么原因，有时yandere站连不上，报timeout，或者有时候下载速度特别慢），程序支持无限重试，一旦遇到非404的HTTP错误就重试，直至成功。

> 注：下载图片的重试会从头开始重新下载图片，这不会使用断点续传，故不会导致图片数据中断、数据错误或缺少字节。

## 开始使用

双击启动程序，在程序输出`[Info] Input offset post ID:`后，应当输入一个Int32值，表示postID的起始值（注意：输入的这个值对应的post会被忽略，而是从postID + 1处开始运行）。示例：如果之前通过其他途径下载的最后一张图片是`1245607`这个ID，那么应输入`1245607`本身，程序会从`1245608`开始下载。

> 如果不需要输入ID，即想从当前最新的post开始下载，则不应输入任何字符，直接回车即可。

然后程序会按照配置文件（配置文件设置方法见下文）设置的参数开始自动运行，无需人工操作。

需要退出软件时，先检查程序的最后一条输出是否为**带有分割线的`END`**，如果不是，则代表程序可能正在下载图片，此时退出可能导致图片损坏。

## 配置文件

程序支持加载可选的配置文件：需要将该文件命名为`YandereAutoDownloader.config`，并和程序放在同一目录。

配置文件示例如下：（示例配置即程序的默认配置，如果不创建配置文件，程序会加载默认配置）

```plain
[YandereAutoDownloader.Config]
Path=YandereAutoDownloader_Files
Interval=1
HttpTimeout=10
```

其中，第一行必须为`[YandereAutoDownloader.Config]`，代表这是一个可用的配置文件。

其余三个选项可任意配置，其中：

- Path是图片的保存路径，**注意应该尽量使用空文件夹，因为程序下载图片会覆盖式写入，如刚好遇到同名文件，会导致原文件损坏。**

- Interval是更新检查间隔，单位是小时。

- HttpTimeout是下载时连接服务器的超时时长，单位是秒。在yande.re站的连接过程中，如果网络存在问题或服务器偶然无法响应，HttpClient会在时间到达后触发`System.Threading.Tasks.TaskCanceledException`，然后重试。

> 注：一旦真正触发HttpTimeout，程序会输出`The request was canceled due to the configured HttpClient.Timeout of N seconds elapsing.`如果网络不佳且值设置的太小，可能导致一直重试而无法下载。
