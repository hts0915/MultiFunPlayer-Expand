# 抖音 · DouyinPlayer

这是 MultiFunPlayer 中文增强版的 Windows x64 内置插件。播放器在 MFP 进程中使用 libmpv 显示本地视频，播放状态和脚本通过宿主事件总线同步。插件自身无需配置网络端口。

## 开始使用

1. 启动 MultiFunPlayer，在最右侧与 PotPlayer 并排的播放器标签中选择「抖音」，点击「打开播放器」。分页布局下切换到连接页。窗口打开时标签显示绿色 Connected，关闭后显示红色 Disconnected。切换标签不会自动断开其他媒体源。若新版宿主更换了媒体源布局，插件会回退到左侧的「抖音」标签。
2. 选择「添加文件夹」建立视频库，或直接拖放本地文件和文件夹。视频库默认包含子目录。点击「抖音」卡片上的齿轮，在「管理视频目录」中停用、移除目录或修改递归选项。移除目录保留收藏、标签和历史。
3. 点击左侧列表开始播放。支持 MP4、MKV、MOV、WebM、AVI、TS、M4V、WMV、FLV。实际解码能力取决于视频编码与显卡驱动，底部显示分辨率、帧率、编码和解码器。
4. 使用侧栏筛选、搜索和标签。可将搜索与目录、标签组合。顺序连播、随机刷和单曲循环在左下角切换，随机模式也能返回刚看过的视频。

## 我的收藏

双击画面收藏，按 L 或点击爱心切换收藏。展开右侧「抖音」卡片中的「我的收藏」，可直接播放最近收藏的五条视频，点击红心可取消收藏。「查看全部」会打开播放器并切到收藏列表。播放器侧栏也有独立的「我的收藏」入口。

在「抖音」标签下拖动「收藏权重」滑块，范围 1× 至 5×，默认 2×。调整后会立即更新随机待播队列，保留上一条、下一条历史和当前播放位置，重启后沿用上次的设置。1× 表示同等权重，3× 表示混合随机刷时每轮每条收藏视频安排三次，普通视频一次。顺序连播和单曲循环不受影响。

随机刷会避免连续重复同一条。只有一个收藏视频时，实际倍数最多为当前列表中的普通视频数。只有两条时交替播放。全部收藏或全部未收藏时，每条每轮出现一次。

## 脚本与同步

例如 `demo.mp4` 可配合同目录的 `demo.funscript`、`demo.twist.funscript`、`demo.surge.funscript` 或 `demo.zip`。支持单文件多轴脚本。轴别名取自当前 MFP 设备。也会扫描宿主配置中已保存的本地脚本库。新设置在 MFP 保存前可能尚未出现在侧栏，播放时按宿主实际返回的结果修正索引。

- 点击「脚本」或底部徽章，选择同目录脚本、浏览其他文件或恢复自动匹配。手动绑定的单轴脚本使用 L0，多轴脚本保留各自轴。菜单中的时间偏移会改变 **MFP 全局脚本偏移**，每次 50 毫秒，可以重置。
- 悬停进度条查看行程热力、幅度和章节，点击或拖动后松手跳转。优先显示 L0，否则使用第一个有效轴。速度单位为归一化行程每秒。
- 切换视频时先向宿主发送停播和重置，再等待 180 毫秒加载最后选中的视频。没有脚本时，视频继续播放，插件不启动脚本驱动。回中行为由宿主各轴 AutoHome 和同步设置决定。
- 音频随动需在 MFP 中将采集源选为「默认系统输出」或「MultiFunPlayer」进程。随动按钮颜色仅表示本插件最近请求的状态，无法反查宿主界面手动更改的开关。插件会在关窗时请求停止由它开启的随动。
- 若看到外部播放器连接提醒，建议先在 MFP 断开其他媒体源。「尝试暂停外部播放」只发暂停请求，外部播放器仍可能继续上报位置。

## 键鼠操作

| 操作 | 功能 |
| --- | --- |
| 滚轮、↑ / ↓、K / J | 上一条 / 下一条 |
| 单击画面、空格 | 播放 / 暂停 |
| 双击画面、L | 双击收藏，L 切换收藏 |
| ← / →、Shift 加方向键 | 跳转 5 秒、15 秒 |
| 长按 → 或右键 | 临时 2 倍速，松开恢复 |
| 短按右键 | 打开播放菜单 |
| M、Ctrl 加滚轮 | 静音、调节播放器音量 |
| R、A | 切换播放模式、请求开关音频随动 |
| Tab、F / Enter、Esc | 折叠侧栏、切换全屏、退出全屏。鼠标可点击右上角全屏图标进入，再点击同一区域的「退出全屏」返回 |

可在 MFP 快捷键设置中使用 `DouyinPlayer::OpenWindow`、`DouyinPlayer::NextVideo`、`DouyinPlayer::PrevVideo`、`DouyinPlayer::ToggleFavorite`。

## 安装和升级

使用 .NET 9 Windows Desktop x64 运行时和支持 net9.0-windows 的 SDK。本机验证使用 .NET SDK 10.0.102、Windows Desktop 9.0.18、MFP 2.5.2 中文增强版。默认路径见 `Directory.Build.props` 与 `scripts/deploy.ps1`。

**先完全退出 MFP，插件不支持热重载。** 在项目目录运行 PowerShell。

```powershell
# 首次构建或缺少 vendor 下的 DLL 时运行，需要 7-Zip 或支持 7z 的 tar
.\scripts\download-libmpv.ps1
dotnet test DouyinPlayer.sln -c Release
.\scripts\deploy.ps1
```

其他安装位置用 `.\scripts\deploy.ps1 -MfpDir 'E:\MultiFunPlayer'`，测试时传入 `"-p:MfpDir=E:\MultiFunPlayer"`。部署脚本检查进程和解码库哈希，执行框架依赖的 Release 发布，写入插件及宿主指纹。预编译压缩包可在相同宿主版本下解压到 MFP 根目录，保留包内的 Plugins 层级。若升级宿主后出现指纹提醒或插件加载失败，请退出 MFP 并针对新版本重新部署。

仅部署以下四个文件。卸载时退出 MFP，移除入口及插件私有目录即可。

```text
Plugins/DouyinPlayer.cs
Plugins/DouyinPlayer/DouyinPlayer.Core.dll
Plugins/DouyinPlayer/host-fingerprint.txt
Plugins/DouyinPlayer/native/libmpv-2.dll
```

数据位于 MFP 根目录的 `Data/DouyinPlayer`。请优先备份 `user-data.json` 和 `settings.json`。写入采用临时文件、刷盘、原子替换和上一版备份，解析失败时尝试恢复 `.bak`。可重建的 `library-index.json` 保存媒体索引。缩略图在 `thumbs` 按需生成，默认上限 500 MB，可在「抖音」卡片的齿轮菜单中清理。

## 实现与测试

- `src/DouyinPlayer.PluginEntry` 是交给宿主 Roslyn 的单文件入口。`src/DouyinPlayer.Core` 包含 WPF 界面、Win32 视口、播放、同步与视频库。宿主 DLL 仅供编译引用。
- 宿主视图用原生 `PluginViewBase` 实例承载卡片，避免跨程序集派生类触发宿主 BAML 资源校验失败。主窗和透明控制层使用预编译 XAML。
- `tests/DouyinPlayer.Core.Tests` 在独立测试进程中初始化宿主默认设备并测试匹配、同步、队列、热力图、备份恢复和缓存淘汰。不连接实体设备。
- 解码库来自 [shinchiro mpv-winbuild-cmake 20261210](https://github.com/shinchiro/mpv-winbuild-cmake/releases/tag/20261210) 的 x86_64 开发包。下载脚本固定压缩包 SHA-256，部署时再次校验 DLL。

