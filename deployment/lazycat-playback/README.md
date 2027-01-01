# 懒猫开发包

该包使用独立 ID `cloud.lazycat.app.jellyfin-engine.dev`。没有复用或修改设备上的旧失败项目。

从本目录使用支持 LPK v2 的 lzc-cli 构建：

```sh
lzc-cli project build
```

需要 Docker 构建环境、互联网访问和 lzc-cli 2.x。0.1.2 已在目标微服安装并启动，两个容器健康；真实 FilePicker 选择和端到端浏览器播放尚未验收。
正式发布前固定基础镜像 digest、FFmpeg 软件包版本，核对许可、补齐图标，并实测系统权限。

当前设备的开发者工具远端构建器缺少 FUSE，构建报错；不修改宿主配置。可在本地使用 Podman：

```sh
# 在仓库根目录
podman build -f deployment/lazycat-playback/Dockerfile -t localhost/jellyfin-engine-dev:0.1.1 .
cd deployment/lazycat-playback
node pack-local.mjs /path/to/node_modules/@lazycatcloud/lzc-cli localhost/jellyfin-engine-dev:0.1.1
lzc-cli lpk lint dist/cloud.lazycat.app.jellyfin-engine.dev-v0.1.2.lpk
```

本地封装保留 Podman 原始 OCI 层，并验证每层哈希、大小及解压后的 diff_id。当前 CLI 2.0.9 的 Docker archive 转换路径在本环境曾截短部分层，因此避免使用该路径。包内图标为开发用播放图形。

实机访问： https://jellyfin-engine-dev.iceee.heiyu.space ，使用微服账号登录。0.1.5 已启用 QSV，完整 API 验证 HEVC 10-bit 到 h264_qsv。

`/api/` 控制接口仍受平台登录网关保护（或通过内网 `Playback__InternalApiToken` + `X-Playback-User` 调用）；`public_path` 仅开放 `/play/`，用于无 Cookie 的原生播放器访问限会话、限用户、限时效的 HMAC 签名流（`/play/{token}/master.m3u8`、`index.m3u8`、`segmentN.ts`、`original`、`subtitles/{i}.m3u8/.vtt`）。0.1.5 请求 device.dri.render 并启用 gpu_accel，使用目标 Intel 设备 QSV。
新服务通过平台入口读取身份头，不能直接把服务端口暴露给不可信调用方；如需启用服务间调用，请配置强随机 `Playback__InternalApiToken`（可选固定 `Playback__SigningKey`）。

外接盘或额外共享根目录由管理员按用户显式配置，例如服务环境变量：

```yaml
Playback__AdditionalRoots__ice__0: /lzcapp/media/sdb1/Movies
```

这项配置将整个指定目录授权给该用户；应仅填写希望该用户可读取的范围。
系统已有用户共享优先通过接收者自己的 `.shared-center` 挂载访问。
当前版本拒绝通过伪造或跨用户 `owner` 直接进入其他用户目录。
