# VMIC

VMIC 是 Windows x64 上的麦克风音效板。它通过 Windows 音频处理对象（Capture APO）把音效混入所选麦克风的输入流，无需安装虚拟声卡。

## 使用

1. 从 [Releases](../../releases/latest) 下载 `VMIC-win-x64.zip`，完整解压后运行 `Vmic.exe`。
2. 选择麦克风，点击「配置 APO」并同意管理员权限请求。配置时 Windows 音频服务可能重启，通话会短暂中断。
3. 在语音软件中选择同一支麦克风。将音频文件拖入 VMIC，点击「试听」在本机预听，点击「播放」混入麦克风。
4. 戴上耳机后可开启「麦克风监听」检查混音效果。右键音频可设置独立音量、快捷键、分类或裁剪范围。

设备驱动需要支持 Windows 音频效果。若听不到音效，请确认设备的音频增强已开启，并检查语音软件是否启用了会滤掉音乐的降噪功能。

停用时，选中配置过的设备并点击「移除 APO」。音效及设置保存在 `%LOCALAPPDATA%\VMIC`。

## 导入音效库

从 Releases 下载 `VMIC-Sounds.zip` 并完整解压。关闭 VMIC，在解压目录打开 PowerShell，运行

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Import-Sounds.ps1
```

脚本会备份已有的 `library.json`，将音效复制到 `%LOCALAPPDATA%\VMIC\Audio\Community`，再合并分类和音量设置。重复导入同一音效包会保留已添加条目的设置。

## 从源码构建

安装 Visual Studio 2022 的「使用 C++ 的桌面开发」工作负载（MSVC v143、Windows SDK）、.NET 10 SDK 和 PowerShell 7。在项目根目录运行

```powershell
pwsh -NoProfile -File .\Build.ps1
```

输出目录为 `out\VMIC`。默认包含 .NET 运行时。使用 `-FrameworkDependent` 可减小体积，目标机器需另装 .NET 10 桌面运行时。分发时保留同目录下的 `VmicApo.dll`、`Setup-Vmic.ps1` 及其他依赖文件。

桌面端使用 WPF 和 [NAudio.Wasapi](https://github.com/naudio/NAudio) 2.2.1，原生音频处理代码位于 `Native`，设备配置脚本位于 `Deployment`。

## 许可

项目源码采用 [MIT 许可证](LICENSE)。独立音效包中的音频来自 [语音盒](https://apps.yyh6.cn/)，版权归各自权利人所有，不适用本项目的 MIT 许可证。
