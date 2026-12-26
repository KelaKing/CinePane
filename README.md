# CinePane

A native Windows client for Jellyfin, built with WinUI 3 and libmpv.

CinePane 是一款第三方 Jellyfin 客户端，支持在 Windows 上直放 Jellyfin 媒体库中的电影，也能播放本地视频。界面使用 WinUI 3，libmpv 通过 D3D11 直接绘制到同一窗口的 `SwapChainPanel`，无需启动外部播放器。

## 构建与运行

使用 Windows 11 x64、支持 D3D11 的显卡和 .NET 11 x64 SDK。在仓库根目录运行：

```powershell
dotnet build .\CinePane.slnx -c Release
dotnet run --project .\src\CinePane -c Release --no-build
```

也可以在 Visual Studio 打开解决方案，选择 x64。工程目标为 `net10.0-windows10.0.19041.0`，采用非打包模式和自包含 Windows App SDK，保留显式 STA 入口。

首次构建时，[GetMpv.cmd](native/GetMpv.cmd) 从 SourceForge 或 GitHub 获取固定的 x64 开发构建，支持断点续传。脚本先校验压缩包，再提取并校验 DLL。每次构建还会核对 DLL 的 SHA-256。断网时可提前把[同一压缩包](https://github.com/shinchiro/mpv-winbuild-cmake/releases/download/20261108/mpv-dev-x86_64-20261108-git-55d3feb45c.7z)（保留原名）或其中的 DLL 放到 `native` 目录。校验失败应移走错误文件再重试，不要跳过校验。

```text
mpv-dev-x86_64-20261108-git-55d3feb45c.7z  7c147cb7ceaba717414e782ef4398de728f679db6e86daaa8aeb175670cb7994
libmpv-2.dll                              cd99c0f06abd0090a4d216f24755aefa2d7cc594b623959dce961dc52333cd46
```

原生二进制不入库。发布前需另行核对所用 [mpv、FFmpeg 和依赖许可](https://github.com/mpv-player/mpv/blob/master/Copyright)。

## 离线回归

`Lagoon.mkv` 不提交到 Git；没有它也可以构建和播放用户选择的视频。“播放测试片”和播放器回归需要自行准备兼容测试片，放到 `src\CinePane\Assets\Lagoon.mkv` 后重新构建。测试片需要超过 10 秒并包含中文、英文两条字幕轨道，才能满足下面的播放器回归。选择“播放测试片”，或用下列第一条命令直接进入测试片。第二条命令在交互式 Windows 桌面通过 UI Automation 启动并验证自己的进程；请先完成上面的 Release 构建。

```powershell
dotnet run --project .\src\CinePane -c Release --no-build -- --sample
powershell.exe -NoProfile -STA -ExecutionPolicy RemoteSigned -File .\tests\Player.Smoke.ps1
```

仅测试片循环播放。按 K 暂停，拖至约 8 秒，C 切换字幕，M 静音。暂停时调整窗口，F11 全屏，Esc 退出全屏，再按 Esc 返回。也可用“打开视频”选择本机文件。返回和关闭时先解绑交换链，再由后台释放渲染线程与 mpv。

左上角的 `d3d11va` 才是对应的硬解读数；D3D11 是渲染后端。已提交帧数包含重绘，不能证明零丢帧。全屏显示的像素尺寸不是片源分辨率。

## Jellyfin 电影直放

1. 填写服务根地址（默认 `http://localhost:8096`，反向代理可填 `https://example.org/jellyfin`）。不要粘贴 Web 页面地址或令牌。非回环地址只允许 HTTPS。请在应用内登录，不要把密码发到聊天或命令行。
2. 可选“在此设备上记住登录”。Windows 凭据保管箱只保存一组登录令牌、服务器地址及标识、设备标识，不保存密码。下次点“使用已保存的登录”，会先核对原服务器。退出登录会清除该登录；临时登录在关闭窗口时尝试向服务器注销。
3. 选媒体库，点击电影播放。当前只列出电影，每页 40 部。播放前重新读取服务器的续播点，提交 `DeviceProfile` 并检查 `PlaybackInfo`。本阶段只接受 Jellyfin 允许 Direct Play 的普通文件和可定位的 HTTP 字节流，不会把服务端路径当本地文件，也不支持重封装、转码、直播或外挂字幕。
4. 用一部长片，在服务器允许记录续播的位置播放几秒，返回媒体库，在 Jellyfin Web 核对进度，再点同一部电影。可在服务端控制台核对播放方式。续播阈值、片尾已看判定由服务器决定。

接口按本机 Jellyfin 12.4.0 的公开 OpenAPI 核对。评估了 [官方 C# SDK](https://github.com/jellyfin/jellyfin-sdk-csharp)；当前只需少量 REST 接口与可取消的 Range 读取，先用 `HttpClient` 和类型化响应，共用同一套鉴权与禁止重定向策略。libmpv 通过只读流回调获取字节，不接收令牌、服务器路径或带凭据的 URL。网络读不在 UI 或 D3D11 渲染线程执行。

同一会话的开始、进度和停止按顺序发送。常规进度间隔 10 秒，暂停、恢复和跳转完成时额外上报。位置使用每秒 10,000,000 ticks。返回、切片、自然结束和关闭窗口都会结束旧会话。

### 模拟接口回归

```powershell
powershell.exe -NoProfile -STA -ExecutionPolicy RemoteSigned -File .\tests\Jellyfin.Smoke.ps1
```

此脚本只在随机回环端口临时模拟 Jellyfin，驱动真实 WinUI 和 libmpv，检查子路径、鉴权、Range、续播与停止顺序，以及不支持直放、重定向、断流、过期和取消时的行为。默认按配置下载公开测试片；可用 `-Media` 和 `-SeekTo` 指定本地片源和秒数。**模拟通过不代表真实服务器已保存进度。**

脚本读取 [TestMedia.json](tests/TestMedia.json)，首次运行会下载其中约 15 秒的测试片，并缓存在已忽略的 `tests/.cache`；每次使用都会按配置的 SHA-256 校验。可传入 `-Media` 使用本地文件，或传入 `-Config` 指定其他 URL、文件名和 SHA-256。片源需要超过 10 秒，且长于指定的 `-SeekTo`。此下载片源用于模拟接口回归，不包含播放器字幕回归所需的轨道，不能替代 `Lagoon.mkv`。

### 已验证范围（2026-12-26）

- Windows 11 x64，150% 缩放：本地测试片实测 `d3d11va`，暂停跳至 8.4 秒、字幕、静音、全屏恢复及循环正常。连续三次离开播放页，本进程的活动音频会话均由 1 降到 0。
- 模拟接口：另用 16 分钟测试片验证，停止位置为 3,934,040,000 ticks，重开时读到 393.504 秒；返回、自然结束和关窗各上报一次停止。
- 真实 Jellyfin 12.4.0：由用户在客户端操作并确认，登录、选片、播放、Web 进度和客户端续播均正常。未单独核实服务端控制台的播放方式，未验证 HDR 或 4K 片源。
