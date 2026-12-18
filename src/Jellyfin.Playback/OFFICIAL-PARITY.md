# Jellyfin 播放链路差异审计

对照当前仓库服务端和 jellyfin-web fc3db856cbee0394e1b271d917a3c4a14c39bf95。下表区分已适配与未迁移，不将相似 UI 当作行为一致。

| 官方处理 | 源码 | 独立服务状态 |
| --- | --- | --- |
| VOD 完整播放列表、请求分片定位 | DynamicHlsController.GetDynamicSegment | 尚未迁移；当前 EVENT + 同会话 seek 仍有重载成本，这是主要差距 |
| 距当前生成位置 24 秒以内等待，否则重定位；缓存命中直接返回 | DynamicHlsController.GetDynamicSegment | 本地已缓冲范围直接 seek；服务端还没有完整分片索引与区间复用 |
| 同播放列表锁、活跃读请求结束后替换任务 | DynamicHlsController.WaitForActiveTranscodingRequests | 会话级 seek 锁、输出 generation 隔离；尚无完整读引用管理 |
| 等待分片完成才响应 | DynamicHlsController.GetSegmentResult | temp_file 原子发布 + 最多 15 秒等待，取消联动 |
| 领先播放阈值暂停 FFmpeg、请求新片段时恢复 | TranscodingThrottler | 未迁移；当前依赖磁盘配额，仍可能持续占 GPU |
| HLS 网络恢复、解码恢复、音频 codec swap，最后回退 | jellyfin-web htmlMediaHelper | 已适配，每实例有限重试，403/404 等不无限重试 |
| 当前时间与起播偏移、拖动状态分离 | playbackmanager、video controller | 已有目标锁定、范围内 seek、连续点击合并；保留暂停和倍速 |
| 静态内容不按直播边缘起播 | htmlVideoPlayer 播放配置 | 当前 EVENT 明确 startPosition=0，限制前后缓冲 |
| 字幕 renderer / cue 时间偏移及显式轨道选择 | htmlVideoPlayer 字幕处理 | 内封文本转 WebVTT，显式 showing、下载/解析错误；跳转后偏移；尚无 ASS 字体与图形字幕 |
| 自动画质和带宽检测、多种输出容器 | browserDeviceProfile、qualityOptions | 固定码率上限、TS HLS；未实现自动测速与多码率自适应 |

下一优先级为动态 VOD 播放列表和按片段调度、缓存区间复用，再接入节流。实现时必须先验证关键帧边界、copyts、片段 PTS、非零起播和音频同步，不能用任意等长 EXTINF 清单冒充完整支持（重封装的关键帧边界并不固定）。

字幕注意：菜单选择不代表字幕成功。前端须验证 track.mode=showing 和 cues；远程长文件提取需要超时、取消和进度提示。目前从起播点前 30 秒开始保留原始时间戳提取，返回前统一移到该播放会话时间轴，超时仍需反馈而不能静默。
