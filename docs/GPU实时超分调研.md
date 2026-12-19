# LocalPlayer 的 GPU 实时放大与清晰度增强

2026 年 12 月 13 日 · 0.5.5 原型调研和 0.5.6 集成记录

**0.5.6 已集成 GPU 轻度锐化与 AMD VideoSR 1.1。** 两种模式均可在“画质与解码 → 画面增强”里独立于解码器、画质预设选择，默认关闭。保存后跨次播放保留，取消时立即撤销预览。

- 正式版轻度锐化在视频缩放前按亮度差增强边缘，同时限制过冲，保留用户选择的缩放器。下表中的固定 2× 线性采样是早期原型，两版的 GPU 开销可能不同。
- AMD VideoSR 根据实际渲染适配器、硬件解码格式、色彩信息和窗口尺寸判断是否启用。视频为 SDR、8 位 NV12、方形像素、无旋转和裁剪，且 D3D11VA 直接硬解、画面需要放大时，播放器才尝试使用。放大倍率限制为 2 倍，横屏上限 3840×2160，竖屏交换长短边。
- 播放器检查锐化渲染步骤或 VideoSR 的实际输出尺寸、RGBA 格式。验证失败约 2.5 秒后尝试撤销本功能的处理，保留用户的画质预设，等切换模式或打开新文件再试。下方测试使用的显卡是 RX 7900 XTX，其他型号仍需实测。
- 集成测试使用内置 H.264 合成样片验证暂停预览、字幕选择、播放、跳转及失败回退。在支持的设备上执行播放测试时增加 `--require-amd-sr` 参数，可以强制要求实际得到 AMD 放大输出。

## 与画质预设的关系

打开“画质与解码”，选择“自动”或“D3D11VA 硬解”，画质选“高画质”。解码器负责读出视频帧。画质预设决定如何缩放、抑制色带和处理色度。“高画质”已经启用 EWA Lanczos 锐化缩放、Spline36 色度插值、抗振铃和去色带，详见 [项目预设](../src/LocalPlayer/Playback/VideoPlaybackSettings.cs) 和 [mpv 缩放选项](https://mpv.io/manual/stable/#options-scale)。

以 2560×1440 全屏播放 16∶9 影片为例，720p 需要放大 2 倍，1080p 需要放大约 1.33 倍，4K 则需要缩小。窗口缩小、显示侧栏或展开底栏时，实际视频区域会继续变化。只有画面确实需要放大时才值得运行超分。增强作用于播放画面，源文件保持原样。轮廓可能更清晰，丢失的纹理无法保证准确还原。

## 0.5.5 原型的本机实测

独立测试程序加载项目自带的 `libmpv-2.dll`，创建不可见的 2560×1440 播放窗口，启用 D3D11VA、`gpu-next`、D3D11，关闭音频和用户配置。实际渲染设备为 Radeon RX 7900 XTX，Windows 驱动版本 32.0.32029.2010。mpv 版本为 `v0.41.0-1227-ge471496c5`，libplacebo 版本为 `v7.377.0`。两组测试都是 FFmpeg 生成的动态测试图，使用 H.264、8 位 YUV 4:2:0。

| 输入和单组时长 | 放大方法 | 进程 CPU | GPU 3D 引擎 | GPU 视频编解码引擎 | 渲染 / 解码丢帧 |
| --- | --- | ---: | ---: | ---: | ---: |
| 720p30，约 3 秒 | 默认 Lanczos | 0.19% | 1.00% | 3.71% | 0 / 0 |
| 同上 | 自写 GLSL 2× 放大及轻度锐化 | 0.29% | 0.66% | 3.71% | 0 / 0 |
| 同上 | AMD VideoSR 1.1，RGBA 回读 | 1.22% | 8.64% | 3.80% | 0 / 0 |
| 1080p60，约 20 秒 | 默认 Lanczos | 0.38% | 2.57% | 13.71% | 0 / 0 |
| 同上 | 自写 GLSL 2× 放大及轻度锐化，再缩回目标尺寸 | 0.27% | 3.21% | 13.79% | 0 / 0 |
| 同上 | AMD VideoSR 1.1，RGBA 回读 | 2.18% | 16.16% | 13.80% | 0 / 0 |

CPU 根据测试进程耗时和 16 个逻辑处理器折算。GPU 数据来自 Windows PDH 的测试进程计数器，两个引擎能并行工作，百分比不能相加。每组为单次成功采样，未扣除测量噪声。基线为 mpv 默认 Lanczos，播放器“高画质”预设未参加这组对比。

**如何理解结果**　1080p60 下三组解码负载非常接近。AMF 方案的 GPU 3D 引擎占用比着色器原型高约 13 个百分点，CPU 负载也更高。观察到的差异包含颜色转换、回读和重新上传的代价。本测试验证了渲染路径、输出尺寸和短时吞吐量。没有对真实影片做盲测，也没有覆盖 HDR、10 位、4K、高倍速或长时间发热。

## 最初评估的可集成路线

| 路线 | 当前证据与限制 | 建议 |
| --- | --- | --- |
| mpv 自定义 GLSL | [mpv 支持在渲染过程中插入着色器](https://mpv.io/manual/stable/#options-glsl-shaders)。本机已在 `vo-passes` 看到自写的 `LocalShaderProbe2x`，解码帧保持 D3D11 格式。原型用线性采样叠加轻度锐化，未使用神经网络。 | 优先做低成本的清晰度滑块。按显示尺寸放大，限制锐化强度，减少噪点和白边。其他显卡仍需验证。 |
| AMD AMF VideoSR | [FFmpeg 的 sr_amf](https://ffmpeg.org/ffmpeg-filters.html#sr_005famf) 和 [AMD HQ Scaler](https://github.com/GPUOpen-LibrariesAndSDKs/AMF/blob/master/amf/doc/AMF_HQ_Scaler_API.md) 提供 VideoSR 算法。本机 SR1.1 输出成功。当前组合需要显式回读 RGBA，直接送入 mpv 的试验失败。 | 作为 AMD 可选模式，先限 SDR，复核色彩、性能与显存复制。 |
| 通用神经网络着色器 | [FSRCNNX](https://github.com/igv/FSRCNN-TensorFlow/releases) 提供 mpv 2× 模型。[Anime4K](https://github.com/bloc97/Anime4K) 针对动画的去噪和线条放大。二者均未在本轮运行。 | 分真人和动画片源做盲测。确认具体模型和着色器的分发许可、版本与校验值后再打包。上表 GLSL 数值不能推算模型性能。 |
| NVIDIA RTX VSR、Intel VSR | [mpv 的 d3d11vpp](https://mpv.io/manual/stable/#video-filters-d3d11vpp) 已有对应扩展。本地构建接受 `standard`、`intel`、`nvidia`，拒绝 `amd`。只有参数验证，缺少目标硬件实测。 | 设备匹配时再提供选项。NVIDIA 可按 [RTX Video FAQ](https://nvidia.custhelp.com/app/answers/detail/a_id/5448) 检查驱动设置和实际激活状态。 |
| AMD 驱动端 Video Upscaling | [AMD 24.1.1 发行说明](https://www.amd.com/en/resources/support-articles/release-notes/RN-RAD-WIN-24-1-1.html) 列出 RX 7000 台式机显卡和部分 DX11 应用，发布时有单屏限制。当前项目是否能触发该路径没有实测证据。 | 仅作为驱动层备选。不能依据显卡型号或 D3D11 已启用就显示“增强生效”。 |

## 原型阶段的工程接入建议

1. 在 [VideoPlaybackSettings](../src/LocalPlayer/Playback/VideoPlaybackSettings.cs) 中将放大方式和强度独立保存，默认关闭。已有解码方式与画质预设继续有效。由 [MpvPlayer.ApplyVideoSettings](../src/LocalPlayer/Playback/MpvPlayer.cs) 统一应用和撤销。项目关闭了外部配置和自动脚本加载，用户无需修改全局 mpv.conf。
2. 对 GLSL 方案，在 `MAIN` 阶段处理视频内容。通过 `glsl-shaders` 管理程序自带的着色器，检查渲染日志和 `vo-passes`。保留字幕独立合成，避免把中英文字幕、进度提示和菜单一起锐化。
3. 对 AMD 方案，按源视频比例和实际画面像素计算目标尺寸。以下是 16∶9 测试片的已验证参数，固定尺寸仅用于复现。SR1.1 使用打包 RGB，本次尝试直接使用 AMF 硬件帧和下载成 NV12 均失败。FFmpeg 还提示应检查透明通道，生产实现需核对全范围 RGB、黑位与透明度。

```ini
vf=lavfi=[sr_amf=w=2560:h=1440:algorithm=sr1-1,hwdownload,format=rgba]
```

4. 对 NVIDIA 和 Intel，可在合适的设备上试验 `d3d11vpp=scale=2:scaling-mode=nvidia` 或 `d3d11vpp=scale=2:scaling-mode=intel`，这里 2 倍对应 720p 到 1440p。mpv 文档明确指出实际效果取决于驱动和硬件。接入时给增强滤镜独立标签，关闭时仅移除本功能的滤镜。
5. 切换视频、改变窗口大小或开关侧栏时重新判断放大比例。忽略短时间内反复出现的尺寸变动，避免每次鼠标唤出底栏都重建滤镜。编译失败、颜色格式不兼容或持续丢帧时退回原预设，保留播放进度、字幕状态和音轨。

下一轮验收建议使用同一帧比较人脸、头发、暗部、运动边缘、动画线条和低码率色块。分别记录原有高画质、GLSL、VideoSR 的输出，覆盖 30 分钟连续播放、拖动跳转、双字幕、窗口与全屏切换、HDR 和软件解码回退。
