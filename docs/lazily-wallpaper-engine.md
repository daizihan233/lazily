# Lazily — Wallpaper Engine 支持说明

本仓是 Lively Wallpaper 的改版 **Lazily**，在原有壁纸库之上增加了对 Steam 创意工坊 Wallpaper Engine 内容的导入、播放与转码。

## 已实现

### 1. 从已安装的 WE 导入（零 Steam 依赖）
- 自动探测 Steam 安装目录（注册表 + 常见路径），也可在工坊页手动指定。
- 扫描 `steamapps/workshop/content/431960/<id>`，读取 `project.json` 判定类型：
  `video`（视频壁纸）、`scene`（场景壁纸，含 `scene.pkg`）、`web`（网页壁纸）。
- 导入后写入标准的 `LivelyInfo.json`，因此**原版 Lively 的库逻辑、播放器分发、删除、自定义面板全部照常工作**。

### 2. 播放（不需要 Steam、不需要 WE 本体）
- `video`：建 NTFS junction，交给 mpv/WMF 播放器走文件系统直接播放，不复制大文件。
- `scene`：由 `WebWallGL`（打包在 `Assets/we2lively/webwallgl.global.min.js`）在 WebView2 里解析 `scene.pkg` 渲染。
  资源不再用 junction —— **WebView2 的虚拟主机映射不穿透 NTFS junction**（实测 fetch 直接失败），
  改为播放器内置 `WebResourceRequested` 处理器，从 Steam 目录按 `/__src/` 前缀按需读文件。
- `web`：只复制入口 `index.html`，其余资源同样由该处理器供给。
- 同时注入 WE 的用户属性协议：`window.__weProperties`、`wallpaperPropertyListener.applyUserProperties/...`、
  `wallpaperRegisterAudioListener`、`wallpaperMediaIntegration`，因此读取用户属性的壁纸（视频源、配色）能正常工作。
- **页面不能拉起外部程序**：壁纸页面是不可信内容，而 WebView2 会把自己不识别的 scheme 交给系统 shell，
  即 `location.href = 'steam://open/main'` 会真的启动 Steam。播放器现在拦截一切非 web 顶层导航与弹窗，
  只放行 `http/https/about/data/blob`；被拦时日志写 `Blocked non-web navigation: <scheme>`。
  实测一个自建的探测壁纸（`location.href='livelyguardtest://probe'` + `window.open`）两次都被拦下，
  Steam 进程数保持 0，同一构建下正常 web 壁纸照常加载（`{"Type":2,"Success":true}`）。

### 2b. 壁纸自带的设置面板（WE 用户属性）

导入时把 `project.json` 里的 `general.properties` 转成 Lively 的 `LivelyProperties.json`，
于是 **Lively 自己的「自定义壁纸」面板里就能调 WE 的属性**，不用回 Wallpaper Engine：

| WE 类型 | Lively 控件 | 说明 |
| --- | --- | --- |
| `slider` | slider | 保留 min/max/step |
| `bool` | checkbox | |
| `combo` | dropdown | 选项文案照搬，值按下标映射回 WE 的 option value |
| `color` | color | WE 的 `"r g b"`（0..1 浮点）与 `#RRGGBB` 双向换算 |
| `textinput` | textbox | |
| `group` / `text` | label | HTML 标签剥成纯文本 |
| `scenetexture` | — | 无对应控件，丢弃（不伪造） |

- 场景壁纸：页面把 `livelyPropertyListener(name, value)` 转给 `WebWallGL` 实例的 `setProperties()`，
  **改完即时生效，不重载页面**；mount 完成前到达的值会缓冲后补发。
- 网页壁纸：注入的属性脚本把 Lively 值翻译回 WE 形状再交给页面自己的 `wallpaperPropertyListener.applyUserProperties`。
- 实测：12 个作品的属性文件全部能被 Lively 的控件解析器读出（伊蕾娜 104 个属性 → 103 个控件，
  Perfect Wallpaper 172 → 167）；伊蕾娜的 `timevarying` 属性改 false 后渲染仍在（884×661，nonblack=567643）。
- 低端机收益：这些属性里就包含时间/日期/音频条/鼠标尾迹等装饰组件的开关，能直接在 Lively 面板里关掉。

### 3. 转码（复制，绝不覆盖源文件）
- 在 `scene.pkg` 内逐个 `tex` 视频条目用随包 ffmpeg 重编码（默认 1280x720 / 30fps / crf30），重建新 pkg 写到壁纸目录的 `src/`。
- 源 `scene.pkg` 的 SHA256、字节数、mtime 全程不变（已用 SHA256 验证）。
- 实测：`3326873240` 的 `scene.pkg` 从 246,870,455 B 降到 32,447,700 B（约 -87%）。

### 4. 低端机适配
- 工坊页 **Low-end preset** 一键套用：720p30 转码 + 0.75 渲染缩放。
- **Render scale**：写进 sidecar 的 `renderDpr`。
  - scene（转换生成的页面）：页面自己读 sidecar，实测 0.5 时画布从 784×561 降到 392×281、像素数降为 1/4，渲染仍正常。
  - web（工坊自带 `index.html`）：第三方页面不会读 sidecar，所以改由播放器把 `renderDpr` 乘进 WebView2 的
    `RasterizationScale`。日志会显示 `Attempt to set scale: 0.5` / `Updated scale: 0.5`。
    只对拷贝的第三方页面生效；转换生成的 scene 页面自带缩放，两处不会叠乘。
- 转码参数（宽高/FPS/CRF/开关/渲染缩放）持久化在 `Settings.json`，下次启动沿用。

### 5. 自动更新
- 优先读自建静态站 `https://static.khbit.cn/lazily/latest.json`（字段 `version` / `file` / `url` / `notes`），
  读不到或格式不对就**安全回落**到原 GitHub Releases 逻辑，不会误报更新。

## 已知边界（请先读这一段）

1. **工坊页会同时列出「已下载」和「已订阅但未下载」的作品。**
   - 已下载：直接读本地目录，零依赖导入播放。
   - 已订阅未下载：从 `steamapps/workshop/appworkshop_431960.acf` 读出 id 与体积，
     列表里显示为 `#<id>`，点导入时才下载。这条路径**不需要任何 Web API Key**。

2. **新订阅的下载需要 steamcmd 交互登录一次。**
   - 已安装/已下载的内容：完全零依赖，直接导入播放。
   - 未下载的内容：用随包的 `steamcmd` 下载。
   - Steam 的 `ConnectCache` refresh token 可以完成 Steam 客户端登录（实测 `loggedon=OK`），
     但 **workshop 文件下载通道（UFS）无法用该 token 建立**：`ClientUFSLoginRequest`/`ClientUFSGetUGCDetails` 无任何响应，
     `IClientUFS` Web API 404，CDN 直连全部 404。所以必须让 steamcmd 自己登录一次。
   - 首次可在界面填一次账号密码：密码通过 stdin 传给 steamcmd，**不弹控制台窗口**；
     之后 steamcmd 自己缓存会话，再下载无需密码。
    - **必须填账号名**：留空会走 `+login anonymous`，实测返回
      `ERROR! Download item <id> failed (Failure)`，而 steamcmd 的退出码仍是 0。
      所以判断成败只看目标目录有没有真的出现文件，不信任退出码；失败时按有没有填账号给不同提示。

3. **在线搜索需要自备 Steam Web API Key**（`steamcommunity.com/dev/apikey`）。
   Steam 的 `IPublishedFileService/QueryFiles` 强制要求 `key=`，不认 refresh token。

4. 自动更新需要你先把 `latest.json` 和安装包放到 `static.khbit.cn/lazily/`，否则会自动回落到 GitHub。

## 附：`3326873240` 卡顿根因（实测数据）

对 `scene.pkg`（246,870,455 B / 104 条目）逐条解析后：

| 类型 | 数量 | 体积 |
| --- | --- | --- |
| `.tex` | 26 | **216.1 MB** |
| `.ttf` | 1 | 16.2 MB |
| `.mp3` | 1 | 2.8 MB |
| `.json` | 61 | 0.2 MB |
| `.otf` | 3 | 0.1 MB |

体积最大的 5 个 `.tex` 全部是**内嵌视频纹理**，解码后实测：

| 资源 | 声明尺寸 | 视频规格 | 体积 |
| --- | --- | --- | --- |
| `窗边的伊蕾娜 昼夜变化.tex` | 3840×2160 | h264, **3840×2160, 60fps**, 79.4s | 97.7 MB |
| `窗边的伊蕾娜（黄昏）.tex` | 3840×2160 | h264, 3840×2160, 60fps | 29.2 MB |
| `窗边的伊蕾娜（白天）.tex` | 3840×2160 | h264, 3840×2160, 60fps | 29.1 MB |
| `窗边的伊蕾娜（清晨）.tex` | 3840×2160 | h264, 3840×2160, 60fps | 29.1 MB |
| `窗边的伊蕾娜（夜晚）.tex` | 3840×2160 | h264, 3840×2160, 60fps | 29.1 MB |

**根因**：低配机要同时承担 4K@60fps h264 软/硬解码 + 5 张 4K 纹理上传显存 + WebGL 着色器合成。
大多数核显的 4K 60fps 解码能力与显存带宽都不够，帧率直接掉。

**不改源文件的改善手段（按性价比排序）**：
1. 界面里开 **Low-end preset**（或手动设 Render scale 0.5–0.75）：WebGL 渲染像素降到 1/4 或 1/2，
   实测 0.5 时画布 784×561 → 392×281、像素 439,824 → 110,152。这解决合成/填充，不解决解码。
2. 开 **Transcode on import**：把 4K@60 视频重新编码为 1280×720@30，scene.pkg 从 246.9 MB 降到 32.4 MB（-87%），
   解码压力与显存占用同步下降。源文件 SHA256/大小/mtime 保持不变（已用 SHA256 验证）。
3. 关掉壁纸自带的装饰组件（时间/日期/星期/音频条/鼠标尾迹/帧率显示等开关）。
   注意：作者描述里写的「人物动效由精细改为简略或关闭」在这个版本**并不存在**对应控件，
   是过期文案，不要去找。
4. 系统层面把该壁纸的播放帧率上限压到 30fps。

## 构建与分发

一条命令产出可直接运行的目录：

```powershell
pwsh -File scripts/publish.ps1          # 构建三个工程并组装到 dist/lazily
pwsh -File scripts/publish.ps1 -Zip     # 额外产出 dist/lazily.zip（便携压缩包，不是更新包）
```

**注意 zip 不是自动更新包。** 更新器把下载到的文件直接当 Inno 安装器执行
（`Process.Start(filePath, "/SILENT /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS")`，
见 `src/Lively/Lively/RPC/AppUpdateServer.cs:71`），所以 `latest.json` 的 `url` 必须指向
Inno 产出的安装器 exe（`src/installer/Script_x64.iss`），指向 zip 会更新失败。
zip 只用于把整个目录拷给别人解压使用。

脚本依次做四件事：**先把 `src/Lively/Lively/Plugins/` 备齐**（构建 Watchdog、检查 mpv），
再构建核心 / UI / WebView2 播放器，把三份输出按下面的布局叠起来，最后**校验 9 个必需件**，
缺任何一个直接失败——避免打包不完整到目标机才炸。

这一步单独提出来，是因为 `src/Lively/Lively/Plugins/` 整个被 `.gitignore` 排除，
**新 clone 上没有这个目录**。核心 csproj 的 `Plugins\**` 规则只在构建时把已有内容复制进输出，
不会替你生成，所以脚本必须在构建核心之前把目录铺好：

- `Watchdog`：脚本用 `dotnet build` 现编 `Lively.Utility.Watchdog.csproj`，
  把产物复制成 `Plugins/Watchdog/Lively.Watchdog`（那个 exe 不带扩展名）。
- `mpv`：二进制不在仓库里，脚本只检查 `Plugins/mpv/mpv.exe` 在不在，缺了就报错并写清来源。
  需要自己放：从 [shinchiro/mpv-winbuild-cmake] 的 x86_64 release 取 `mpv.exe` 与
  `d3dcompiler_43.dll`，放进 `src/Lively/Lively/Plugins/mpv/`（该目录也是 gitignore 的，不会入库）。

[shinchiro/mpv-winbuild-cmake]: https://github.com/shinchiro/mpv-winbuild-cmake/releases

```
dist/lazily/
  Lively.exe                     核心
  plugins/UI/                    Lively.UI.WinUI（界面）
  plugins/UI/plugins/ffmpeg/     随包 ffmpeg（转码）
  plugins/UI/plugins/steamcmd/   随包 steamcmd（下载工坊项）
  plugins/webview2/              场景/网页播放器
  plugins/mpv/                   video 壁纸播放器
  plugins/Watchdog/              崩溃恢复
```

随包二进制（目标机不需要预装任何东西）：

| 组件 | 体积 | 来源 |
| --- | --- | --- |
| `plugins/mpv/mpv.exe` | 123 MB | **不在仓库里**（被 gitignore）。自行放入 `src/Lively/Lively/Plugins/mpv/`，构建时由 `Plugins\**` 规则复制 |
| `plugins/UI/plugins/ffmpeg/ffmpeg.exe` | 110 MB | `tools/we2lively/bin/`，由 UI csproj 条件复制 |
| `plugins/UI/plugins/steamcmd/` | 158 MB | `tools/we2lively/steamcmd/`，同上 |
| `plugins/Watchdog/Lively.Watchdog` | 7 KB | `publish.ps1` 现编 `Lively.Utility.Watchdog.csproj` 得到 |

注意：`Lively.exe` **不会自动拉起界面**（`RunnerService.cs` 只在托盘双击/自定义面板时才启动
`plugins/UI/Lively.UI.WinUI.exe`），排查问题时手动启动那个 exe 即可。