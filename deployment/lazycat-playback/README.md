# 懒猫开发包

该包使用独立 ID `cloud.lazycat.app.jellyfin-engine.dev`。没有复用或修改设备上的旧失败项目。

从本目录使用支持 LPK v2 的 lzc-cli 构建：

```sh
lzc-cli project build
```

需要 Docker 构建环境、互联网访问和 lzc-cli 2.x。当前配置为构建骨架，尚未在设备安装验收。
正式发布前固定基础镜像 digest、FFmpeg 软件包版本，核对许可、补齐图标，并实测系统权限。

默认不配置 `public_path`、不发布局域网控制端口、不请求 GPU 权限。
新服务通过平台入口读取身份头，不能直接把服务端口暴露给不可信调用方。

外接盘或额外共享根目录由管理员按用户显式配置，例如服务环境变量：

```yaml
Playback__AdditionalRoots__ice__0: /lzcapp/media/sdb1/Movies
```

这项配置将整个指定目录授权给该用户；应仅填写希望该用户可读取的范围。
系统已有用户共享优先通过接收者自己的 `.shared-center` 挂载访问。
当前版本拒绝通过伪造或跨用户 `owner` 直接进入其他用户目录。
