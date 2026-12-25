# Luma 发布与验证

## 录制验证

在仓库根目录使用 PowerShell。准备 x64 Release 版 OBS 宿主、运行库和 FFmpeg。修改原生代码后先执行 `tools/build-obs-host.ps1 -Configuration Release -RunTests`，再构建客户端。客户端与宿主必须配套使用，每次启动都有独立管道。

```powershell
./tools/test-headless.ps1 -Configuration Release -Synthetic
node --test tests/Luma.Core.Tests/LanHotkeys.test.cjs tests/Luma.Core.Tests/LanPreview.test.cjs
./tools/test-recording.ps1 -Duration Smoke -Encoder Software
./tools/test-recording.ps1 -Duration Smoke -Encoder AMD
./tools/test-recording.ps1 -Duration 2h -Encoder AMD
./tools/test-recording.ps1 -Duration 8h -Encoder AMD
```

- 合成源为纯色和静音，不读取桌面、麦克风或摄像头。分段验证覆盖 MP4、MOV、MKV、FLV、M4A，也会中断专用测试宿主并检查待恢复文件。
- 将 `-Encoder` 设置为 `Software`、`AMD`、`NVIDIA` 或 `Intel`，对应机器应实际选中预期编码器。参数用于断言 OBS 的选择结果，硬件回退到软件时硬件用例失败。多显卡机器需先确认 OBS 的选卡顺序。
- 时长可选 15 秒、2 小时或 8 小时。每 15 秒在 `tests/Luma.Obs.Tests/TestResults/soak-*.jsonl` 中记录编码时间、编码器、帧率、累计跳帧和文件大小。测试要求编码持续推进、无输出丢失、磁盘空间在预留值以上、未强制停止、成片通过校验且时长偏差不超过 2 秒。测试结束后删除合成素材。
- 在 Windows 10 和 11 的目标设备上分别执行。纯色源只覆盖编码链路。实际显示器、窗口、音频设备和高动态画面的负载需要另外验证。

## 现场验证

使用专用测试账号和无隐私素材。记录 Windows 版本、驱动版本、编码器、容器、时长、音轨数、跳帧数、可播放性和出现的提示。以下场景需要独立测试机或可恢复快照的虚拟机。

| 场景 | 步骤与验收 |
| --- | --- |
| 锁屏与解锁 | 录制测试桌面，锁屏 30 秒后解锁。核对黑屏提示、时间轴和录制状态，停录后播放成片。 |
| 睡眠与唤醒 | 录制一分钟后进入睡眠。唤醒后核对音画同步、录制状态和停止响应。若已中断，应保留恢复线索。 |
| 显示器断开 | 选外接屏后断开再接入。确认界面仍可操作、能停止并再次选择目标。 |
| 断电 | 在隔离虚拟机录制分段视频，强制关闭该测试虚拟机。重启后检查已完成分段、未完成文件提示及修复副本。 |
| 跨设备 | 用两台设备登录并核对不同编号。分别授予查看和管理，检查预览隔离，撤销管理设备并确认另一台仍能播放。 |
| 旧版升级 | 在干净测试机安装上一正式版，设置保存目录并录制样片，退出后安装候选版。核对设置和样片，卸载后确认个人数据保留。 |

## 发布流程

标签版本必须匹配 `Directory.Build.props`。工作流先验证应用和宿主，再构建安装程序。托管 Windows runner 使用同一批程序文件和较低版本号构建基线安装包，验证安装、升级、哈希、卸载和无关文件保留。历史版本的设置迁移仍需单独验证。

签名步骤读取 GitHub Actions secrets `LUMA_SIGN_PFX_BASE64` 与 `LUMA_SIGN_PASSWORD`，只用于应用、宿主和安装程序。未配置证书时默认输出警告。将仓库变量 `LUMA_SIGN_REQUIRED` 设置为 `true` 可禁止无签名发布。检查签名、证书指纹和时间戳失败会终止流程。请勿把证书或密码提交至仓库。

草稿包括安装版、便携版和两者的 SHA256 清单。核对测试记录、签名和文件哈希后再公开发布。更新检查只查询该项目 GitHub 上的最新公开正式版本。
