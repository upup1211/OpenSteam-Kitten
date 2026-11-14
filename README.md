# 玉兔 SteamTools

玉兔 SteamTools 是面向 Windows Steam 用户的轻量 WPF 工具。它提供玉兔主题悬浮窗和托盘菜单，用来安装内核 DLL、管理 Lua/manifest 文件，并处理客户端和内核自动更新。

## 下载与运行

从 `https://www.weyydsgame.com/yutu-steamtools/` 下载最新的 `YutuSteamTools-*-Release.zip`，解压到任意位置后运行 `YutuSteamTools.exe`。

请保持这些文件在同一目录中：

```text
YutuSteamTools.exe
VERSION
version.json
Resources/
```

当前发布包是精简版，需要 .NET 6 Desktop Runtime。首次运行如缺少运行时，Windows 通常会引导安装。

## 主要功能

- 一键安装 `OpenSteamTool.dll`、`dwmapi.dll`、`xinput1_4.dll` 到 Steam 根目录。
- 一键清理已安装 DLL、Lua 配置、manifest 文件。
- 自动获取 Manifest：内核默认通过 ManifestDeX 获取请求代码，让 Steam 在线拉取最新清单；“自动获取 Manifest”按钮仍保留为 R2/GitHub 文件兜底。
- 托盘常驻，可隐藏/显示悬浮窗；悬浮窗不会出现在任务栏或 Alt+Tab 切换列表中。
- 可设置随 Steam 启动。
- 可开启“Steam 游戏时隐藏悬浮窗”：当前前台进程加载 Steam Overlay 时隐藏玉兔，切出游戏后恢复。
- 内置更新检查，发布包会通过 `version.json` 里的 SHA256/size 校验关键文件。

安装 DLL 后需要重启 Steam 才会生效。

## 常用操作

| 操作 | 功能 |
|---|---|
| 双击悬浮窗 | 启动 Steam |
| 右键悬浮窗 | 打开功能菜单 |
| 拖入 `.lua` | 复制到 `Steam/config/lua/` |
| 拖入 `.manifest` | 复制到 `Steam/depotcache/` |
| Ctrl + 拖入文件 | 删除 Steam 对应目录里的文件 |
| 拖动悬浮窗 | 移动位置 |

### 自动获取 Manifest

Steam 更新 Manifest 后端后，内核仍可修复请求码，但 Steam 本地没有对应 `.manifest` 文件时，下载仍会失败。右键玉兔悬浮窗，选择「自动获取 Manifest」即可按 Lua 中的 depot 批量查询并下载清单，文件会直接写入 `Steam/depotcache/`。完成提示后回到 Steam 重试下载。

手动点击“自动获取 Manifest”时，程序可以访问内置的 Cloudflare R2 `mani` 清单库，再回退到 GitHub 国内镜像和 GitHub 原始仓库。R2 桶可以集中存放所有游戏的清单，文件名必须为 `depotId_gid.manifest`，例如 `3321467_6504286068078412358.manifest`。这两个文件源不再由后台任务轮询，正常在线更新统一由 ManifestDeX + Steam 完成。

安装或启动内核时，玉兔会把旧版 `opensteamtool.toml` 的 `[manifest].url` 自动迁移并固定为 `manifestdex`，因此老用户不需要手动修改配置。其他 provider 仍保留在内核代码中作为故障回退，但不会成为主源。

玉兔会比较本地已有清单的 GID，已是同一 GID 的 depot 会直接跳过，不重复下载。ManifestDeX 由内核在 Steam 请求清单时自动调用，不依赖右键菜单，也不会后台轮询 R2/GitHub。若 Steam 无法在线获取，仍可手动点击“自动获取 Manifest”，或将 `.manifest` 文件直接拖入玉兔悬浮窗作为兜底。

注意：R2 公共开发 URL 不能直接列出桶对象。推荐使用下面的批量上传脚本，它会优先读取 R2 现有对象，再合并本地新增文件并自动更新 `manifest-index.json`，通常不需要重新上传已经存在的 Manifest。

批量上传可使用仓库内的 `tools/Upload-ManifestsToR2.ps1`（需要先安装 Wrangler 并完成 `wrangler login`）：

```powershell
.\tools\Upload-ManifestsToR2.ps1 -SourcePath "D:\manifests"
# 上传后检查索引和每个索引对象是否能公开读取
.\tools\Test-R2ManifestRepository.ps1
```

如果玉兔提示“R2 的 manifest-index.json 未找到”，说明桶里可能已有单个 Manifest，
但没有索引。新版玉兔会继续查询 Lua 中关联的 DLC AppID 来解析 GID，但推荐仍然重新运行上传脚本生成并上传 `manifest-index.json`，这样可以减少 PICS 请求并立即发现没有公开 PICS 数据的清单。

## 自动更新部署

客户端读取：

```text
https://www.weyydsgame.com/wp-content/yutu-steamtools/version.json
```

发布新版本时：

```powershell
.\build-release.ps1 -Version 1.5.71
```

然后把这两个文件上传到网站同一目录：

```text
dist/YutuSteamTools-1.5.71-Release.zip
dist/publish/version.json
```

上传后应能访问：

```text
https://www.weyydsgame.com/wp-content/yutu-steamtools/YutuSteamTools-1.5.71-Release.zip
https://www.weyydsgame.com/wp-content/yutu-steamtools/version.json
```

`version.json` 是权威更新清单，里面包含 `package.name` / `package.url`、zip SHA256、文件 size 和关键文件 SHA256。程序启动和手动“检查更新”都会用它比对版本、下载 zip、校验包完整性，并自动替换壳 exe 或覆盖内核 DLL。

## 官网联动

客户端启动时会在当前 Windows 用户下注册 `yutu-steamtools://` 协议，落地页可以通过链接唤起本机客户端：

```text
yutu-steamtools://show
yutu-steamtools://check-update
yutu-steamtools://open-lua-folder
yutu-steamtools://open-steam
yutu-steamtools://import-lua?appid=1245620&name=游戏名&url=https%3A%2F%2Fwww.weyydsgame.com%2Fwp-json%2Fsteamtools%2Fv1%2Fdownload-client%3F...
```

`import-lua` 只接受 WEsteam 官网签发的短时效 `download-client` 链接。网页负责完成登录、扣费/授权和一次性导入链接签发；客户端负责下载 Lua、写入 `Steam/config/lua/`，并提示用户重启 Steam。

网页只负责读取官网 `version.json` 和发起协议唤起；客户端更新的下载、SHA256 校验、内核覆盖、壳更新替换仍由客户端内部完成。

## 上游 OpenSteamTool 更新

`.github/workflows/auto-update-dlls.yml` 会定时检查 `OpenSteam001/OpenSteamTool` 的最新 release：

1. 下载上游 `OpenSteamTool.dll`、`dwmapi.dll`、`xinput1_4.dll`。
2. 和当前 `OpenSteamKitten/Resources/dlls/` 比对版本和文件内容。
3. 如果有变化，自动递增玉兔版本号、更新 `VERSION` 和 `OpenSteamKitten/version.json`。
4. 构建 `YutuSteamTools-*-Release.zip` 并创建 GitHub Release。

客户端更新源策略：

- 使用 `www.weyydsgame.com/wp-content/yutu-steamtools/version.json` 作为唯一权威更新源。
- 最稳的发布流程是：构建或 GitHub Action 自动发版后，把 release 里的 `YutuSteamTools-*-Release.zip` 和 `version.json` 同步到官网目录。

如果要完全自动同步官网，需要在 GitHub 仓库里配置网站部署密钥，例如 SFTP/WebDAV/OSS/CDN token，再给 workflow 增加上传步骤。

## 系统要求

- Windows 10/11
- .NET 6 Desktop Runtime
- 已安装 Steam

## 开发

```powershell
dotnet build
dotnet run --project OpenSteamKitten
```

本地发布专业版：

```powershell
.\build-release.ps1 -Version 1.5.71
```

产物输出到 `dist/`，不要把 exe、zip、publish 输出放到仓库根目录。

## 项目结构

```text
OpenSteam-Kitten/
  OpenSteamKitten/
    App.xaml(.cs)
    MainWindow.xaml(.cs)
    Services/
    Utils/
    Resources/
      branding/
      dlls/
    version.json
  VERSION
  build-release.ps1
  .github/workflows/
```

核心版本文件：

- `VERSION`: 玉兔 SteamTools 版本。
- `OpenSteamKitten/Resources/dlls/VERSION.txt`: OpenSteamTool 内核版本。
- `OpenSteamKitten/version.json`: 本地/发布更新清单。

## 视觉方向

- 品牌：玉兔 SteamTools。
- 主色：玉绿色 `#21D07A`，背景深蓝黑 `#07111E`，强调色金色 `#D97706`。
- 图标：玉兔 + Steam/HUD 轨道元素，资源位于 `OpenSteamKitten/Resources/branding/`。

## 致谢

- [OpenSteamTool](https://github.com/OpenSteam001/OpenSteamTool)
- [@ErrorRua](https://github.com/ErrorRua)：贡献 [PR #2：悬浮窗从 Alt+Tab 切换列表中隐藏](https://github.com/justamokou/OpenSteam-Kitten/pull/2)

## 许可证

MIT License

## 免责声明

本项目仅供学习和研究使用。请遵守当地法律法规、平台服务条款和软件许可协议。
