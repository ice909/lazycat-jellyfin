# Jellyfin Playback for LazyCat

本仓库内新建的独立播放服务。以 Jellyfin 上游为基础，不复用设备上的旧 jellyfin-playback 项目。
当前为开发基线，尚未完成整个 PLAN。开发入口为 https://jellyfin-engine-dev.iceee.heiyu.space 。

0.2.0 面向原生播放器与 `lzc-movie` 插件直链替换补齐完整转码引擎底座：
- 动态 VOD HLS：`index.m3u8` 输出完整片长 `#EXT-X-PLAYLIST-TYPE:VOD` + `#EXT-X-ENDLIST`；重封装基于关键帧（Matroska Cues / ffprobe，按指纹缓存）对齐边界，视频转码按帧率校正等长分片；客户端请求任意 `segmentN.ts` 时自动按需起播、命中已缓存分片、24 秒前瞻窗口内平滑等待或自动重定位 FFmpeg（`-copyts -avoid_negative_ts disabled -start_number N`），同时刷新空闲计时自动回收会话，原生播放器无需调用 `/seek` 与 `/heartbeat`。
- 内网调用鉴权：配置 `Playback:InternalApiToken` 后，允许受信任内网调用方携带 `Authorization: Bearer <token>`（或 `X-Playback-Token`）+ `X-Playback-User` 调用 `/api/playback/*`（恒定时间校验，跳过浏览器同源 CSRF 校验）；`POST /api/playback/sessions` 与 `/api/playback/resolve` 支持省略 `deviceProfile` 使用内置原生 HLS 配置，并支持 `maxWidth` / `maxHeight` / `maxBitrate` / `tokenTtlSeconds`。
- 签名公开播放出口：每个会话签发限会话、限用户、限源指纹前缀、限时效的 HMAC-SHA256 `playToken`，通过 `/play/{token}/master.m3u8`、`index.m3u8`、`segmentN.ts`、`original`、`subtitles/{index}.m3u8` 与 `.vtt` 输出（仅开放 `GET`/`HEAD`，`lzc-manifest.yml` 的 `public_path` 仅放开 `/play/`），会话停止或空闲回收后令牌立即失效。
- 批量懒签名流入口：`POST /api/playback/sign` 可一次为多集播放列表签发无状态 `lazyToken`（不探测、不占会话名额）；播放器实际请求 `/play/stream/{lazyToken}/media`（直放返回 206 Range，转码 302 跳 VOD HLS）或 `/play/stream/{lazyToken}/master.m3u8`、`index.m3u8`（零重定向直出相对路径清单）时才按需创建会话，并自动释放同用户上一集的懒会话。
- 转码节流、硬件回退与 HDR 色调映射：领先播放 90s 通过 Linux `SIGSTOP` 暂停 FFmpeg、消耗至 45s 内 `SIGCONT` 恢复；QSV/VAAPI 硬件转码启动失败自动单次回退软件 `libx264`；启用上游 `EnableTonemapping` / `EnableVppTonemapping`（`bt2390`）支持 HDR → SDR 转码。

0.1.9 修复文本字幕默认未显式 showing、加载失败静默的问题；先获取 WebVTT，再创建并开启 track，加载、空内容和错误可见。跳转字幕提取从起播前 30 秒开始并保留时间戳。HLS 明确 startPosition=0，网络/解码分级恢复，连续跳转合并，换流保留暂停/倍速；分片有限等待代替立即 404。官方差异审计见 OFFICIAL-PARITY.md，动态 VOD 分片与节流未宣称完成。24 项后端测试、8 项前端测试及实际 cue showing 浏览器检查通过。

0.1.8 增加同会话 seek 接口：保留授权输入句柄、探测模型和播放方案，仅重定位转码进程；不再在跳转时关闭/重建会话或调用探测。输出按 stream generation 隔离，旧分片请求返回 404，避免时间轴串流。目标分片时长改为 2 秒；提示区分准备媒体、切换设置和跳转。合成媒体回归覆盖三类处理模式同会话跳转、旧 URL 失效及用户隔离。尚未迁移官方完整动态 VOD 分片调度，超出生成范围仍需等待新分片。

0.1.7 修复跳转时旧 timeupdate/emptied 将进度条回写旧位置的问题。请求目标在换流期间优先显示，连续相对跳转以待完成目标累加；可定位媒体范围内直接 seek，超出范围才重建。新增 3 项跳转状态测试，并通过延迟会话响应的浏览器回归验证 19:51 连续快进到 20:11、旧事件不回跳。

0.1.6 将字幕、音轨和齿轮按钮分为独立 action sheet：轨道列表标记当前项，齿轮包含画质、倍速、画面比例和播放信息，选择后实际更新播放。菜单支持方向键及关闭后恢复播放器控件；暂未支持双字幕、字幕偏移。浏览器自动验证音轨、字幕、码率请求与倍速生效。

0.1.5 已在目标 Intel 微服启用 QSV。实机合成 HEVC 10-bit + AC3 经播放 API 返回 h264_qsv，输出 H.264/AAC HLS，分片通过 ffprobe 验证。跳转携带 replacesSessionId 释放当前用户旧会话，实测 MaxTranscodes=1 时成功并清理旧缓存。硬件不可用时目前明确失败，尚未实现运行时软件回退；可配置 Playback:HardwareAcceleration=none。

0.1.4 迁移 Jellyfin Web 原始 OSD 模板及样式，使用宿主控制适配器连接独立播放 API。关闭浏览器原生 controls，整片时间轴、音量、快退快进、全屏和设置统一在画面内。不是完整 Jellyfin Web 应用移植，媒体库及账号相关操作保持隐藏。浏览器测试验证 19:51 / 1:56:15、跳到 1:00:00 后重建会话、单一进度条和设置弹窗。

0.1.3 修复懒猫用户目录下 `.remotefs` / `.media` 平台入口的显式映射：仍限制到当前用户 RemoteFS 或显式授权根，不允许任意符号链接。修复前平台链接被 openat2 拒绝，显示 source_open_failed。实机 `.remotefs` 目录入口已能解析到目标目录；用户原始文件还需页面重选验证。播放器增加 16:9 比例和桌面最小高度，媒体加载前也保持正常画面区域。

## 已实现

- 直接引用仓库内 MediaEncoder、StreamBuilder、EncodingHelper；链接必要的配置、路径、文件系统和本地化基础设施，未启动媒体库或完整 Jellyfin API。
- 懒猫用户身份、同源请求检查、用户范围的文稿/RemoteFS 路径解析。
- Linux openat2 限定路径、不跟随符号链接、只读句柄固定输入。
- 原文件 Range/HEAD 输出、TS HLS 重封装、仅音频转码及软件视频转码。
- 会话归属、并发限制、心跳、空闲回收、进程终止、缓存预算和剩余空间检查。
- 官方 FilePicker 2.1.3、上游浏览器能力检测、hls.js、轨道选择、限次回退及按用户保存的服务端续播。
- 完整时长进度条：直放直接 seek，转码从目标位置重建会话；快速连续跳转合并为最后一个目标。
- 有容量与有效期限制的内存探测缓存；按源指纹隔离，读取时复制模型，每次使用前仍校验文件访问权。
- 内封文本字幕转 WebVTT；图形字幕及烧录路径明确拒绝。
- 独立 LPK/Docker 构建配置骨架。

## 本地构建和运行

需要 .NET 10 SDK、Node.js 和 FFmpeg/ffprobe。正式部署使用 jellyfin-ffmpeg。

```sh
cd src/Jellyfin.Playback/Frontend
npm ci
npm run build
cd ../../..
dotnet build src/Jellyfin.Playback -c Release
dotnet test tests/Jellyfin.Playback.Tests -c Release
```

本地开发使用仅在 Development 环境启用的用户：

```sh
ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/Jellyfin.Playback -c Release -- \
  --urls http://127.0.0.1:8097 \
  --ffmpeg=/usr/bin/ffmpeg \
  --Playback:DataPath=/tmp/playback/data \
  --Playback:CachePath=/tmp/playback/cache \
  --Playback:HomeRoot=/path/to/test-homes \
  --Playback:DevelopmentUser=alice
```

将测试文件放在 `/path/to/test-homes/alice/`。FilePicker 需要懒猫平台环境，本地自动验证直接向 API 提交测试文件描述。
生产环境身份头只应来自懒猫可信入口；不要向不可信网络发布后端端口。

API 前缀 `/api/playback`：me、capabilities、sessions、sessions/{id}/heartbeat、DELETE sessions/{id}、original、hls 和字幕输出。
所有媒体输出沿用平台登录身份，不配置公开播放目录。

## 当前验证

- Release 构建通过，零警告；前端依赖锁定并可打包。
- 文件测试覆盖 Unicode 文件名、路径替换后的句柄固定、目录越界、伪造 owner、符号链接、目录输入、RemoteFS 根及 URL 拒绝。
- 本地生成 H.264/AAC 与 H.264/AC3 样本，确认直放、重封装、仅音频转码、视频转码四条路径能够生成响应/输出。
- 原文件 Range 返回 206 与正确 Content-Range；跨用户会话访问返回 404；停止返回 204。
- 可重复的端到端脚本：`python3 tests/Jellyfin.Playback.Tests/smoke.py --url http://127.0.0.1:8097 --home /测试根目录/alice`，需要生产身份模式的本地测试入口；不要对任意生产接口使用伪造身份头。
- 已验证内封 SRT 转 WebVTT、FLAC 纯音频转 AAC；浏览器首页可加载且没有脚本异常。完整浏览器播放和平台 FilePicker 尚未验收。
- 这些结果不等于已经完成浏览器、多用户共享和懒猫安装验收。
- 当前有 22 项后端单元测试、3 项前端输入/消息来源测试通过。最新镜像使用 jellyfin-ffmpeg7，容器内四种播放模式、Range、HEAD、续播、隔离及停止回归通过。
- 实机 0.1.2 已安装并启动，两个容器健康；文稿/RemoteFS 挂载存在，平台未登录入口返回 307，后端无身份返回 401。

## 尚未完成的计划项

- 懒猫真实 FilePicker 字段与挂载映射验收。当前默认仅接受当前用户范围的文件；跨 owner 选择必须先通过平台授权映射到接收者的共享路径，不能直接读取所有者目录。
- 外接盘通过 AdditionalRoots 按用户显式授权，尚未自动接平台共享 ACL。
- 已使用画面内 Jellyfin OSD 整片进度条，跳到未生成位置会重建转码会话；完整 Jellyfin 动态 HLS 分片请求尚未迁移。系统强制原生全屏或画中画的时间轴仍可能受浏览器媒体 API 限制，需要逐平台验证。
- Intel QSV 已验证；其他 GPU、运行时软件回退、HDR 色调映射、ASS 样式/字体、PGS 烧录、外挂字幕尚待完成。
- 持久媒体索引与磁盘探测缓存。内存探测缓存已实现；播放进度已按用户和源指纹以原子文件保存，媒体变化后不继承旧进度，尚未完成记录容量回收。
- 允许跨 owner 元数据的文件仅通过接收用户 .shared-center 路径访问；平台真实选择结果映射、共享撤销/挂载变化仍需实机验证。
- 全浏览器回归、长视频资源测试、镜像 digest/软件包固定、许可证清单、LPK 构建及安装验收。

## 上游追踪

服务端起点 commit：27d2979675cb06fb4a456ffd319f8ad414297892。上游引用采用 ProjectReference 或 Compile Link，未复制后修改核心兼容性规则。
浏览器代码来源与本宿主偏好适配见 Frontend/UPSTREAM.md；保留了上游 LICENSE。
发布前需逐组件核对许可和源码分发要求。
