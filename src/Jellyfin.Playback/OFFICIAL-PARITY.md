# Jellyfin 播放链路差异审计

对照当前仓库服务端和 jellyfin-web fc3db856cbee0394e1b271d917a3c4a14c39bf95。下表区分已适配与未迁移，不将相似 UI 当作行为一致。

| 官方处理 | 源码 | 独立服务状态 |
| --- | --- | --- |
| VOD 完整播放列表、请求分片定位 | DynamicHlsController.GetDynamicSegment | 已实现：完整 VOD `#EXT-X-ENDLIST` 清单（重封装提取 Matroska/ffprobe 关键帧并缓存，转码按帧率校正等长），按 `segmentN.ts` 请求自动按需定位 FFmpeg（`-copyts -avoid_negative_ts disabled -start_number N`），同时提供 `master.m3u8` 与字幕 `.m3u8`/`.vtt` |
| 距当前生成位置 24 秒以内等待，否则重定位；缓存命中直接返回 | DynamicHlsController.GetDynamicSegment | 已实现：已落盘完成分片直接命中返回；24 秒前瞻窗口内等待当前转码任务，超出或回跳未缓存区间自动重定位并保留已完成分片复用 |
| 同播放列表锁、活跃读请求结束后替换任务 | DynamicHlsController.WaitForActiveTranscodingRequests | 会话级 `TranscodeLock` + `temp_file` 原子发布；已完成分片不删除，替换任务仅清理 `*.tmp`，避免阻塞或破坏正在读取已完成分片的请求 |
| 等待分片完成才响应 | DynamicHlsController.GetSegmentResult | `temp_file` 原子发布 + 最多 20 秒等待，与请求取消及会话停止联动 |
| 领先播放阈值暂停 FFmpeg、请求新片段时恢复 | TranscodingThrottler | 未迁移；当前依赖空闲回收与磁盘配额，长暂停期间仍可能继续写完后续分片 |
| HLS 网络恢复、解码恢复、音频 codec swap，最后回退 | jellyfin-web htmlMediaHelper | 已适配，每实例有限重试，403/404 等不无限重试 |
| 当前时间与起播偏移、拖动状态分离 | playbackmanager、video controller | 已切换为 VOD 整片时间轴（`offset = 0`），直接原生 seek 触发按需分片，无需重建播放器实例 |
| 静态内容不按直播边缘起播 | htmlVideoPlayer 播放配置 | VOD 清单配合 `startPosition: startSeconds` 起播，限制前后缓冲 |
| 字幕 renderer / cue 时间偏移及显式轨道选择 | htmlVideoPlayer 字幕处理 | 内封文本转全片 WebVTT（带会话级缓存），支持 HLS `master.m3u8` 字幕轨清单与 Web 显式 showing；尚无 ASS 字体与图形字幕 |
| 自动画质和带宽检测、多种输出容器 | browserDeviceProfile、qualityOptions | 支持 `maxBitrate` / `maxWidth` / `maxHeight` 固定档位与 TS HLS；未实现自动测速与多码率自适应 |

下一优先级为 `TranscodingThrottler` 转码节流、硬件加速运行时软件回退与实机 `lzc-player` / QSV 长时间回归。

字幕注意：菜单选择不代表字幕成功。前端须验证 track.mode=showing 和 cues；远程长文件提取需要超时、取消和进度提示。目前从起播点前 30 秒开始保留原始时间戳提取，返回前统一移到该播放会话时间轴，超时仍需反馈而不能静默。
