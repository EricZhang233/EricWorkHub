<div align="center">

<img src=".github/readme_res/app-icon.png" width="64" height="64" alt="EricWorkHub 图标" />
<h1>EricWorkHub</h1>
<p><strong>启动办公和创作应用，集中查看最近文档</strong></p>

<p>
<a href="https://github.com/EricZhang233/EricWorkHub/releases/latest"><img alt="最新版本" src="https://img.shields.io/github/v/release/EricZhang233/EricWorkHub?label=version&amp;color=512BD4" /></a>
<a href="https://github.com/EricZhang233/EricWorkHub/stargazers"><img alt="GitHub Stars" src="https://img.shields.io/github/stars/EricZhang233/EricWorkHub?label=stars&amp;color=E3B341" /></a>
<a href="https://www.microsoft.com/windows"><img alt="Windows 11 24H2 及以上 x64" src="https://img.shields.io/badge/Windows-11%2024H2%2B%20x64-0078D4" /></a>
</p>

<p>
<a href="https://dotnet.microsoft.com/"><img alt=".NET 10" src="https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet" /></a>
<a href="https://github.com/microsoft/microsoft-ui-xaml"><img alt="WinUI 3" src="https://img.shields.io/badge/UI-WinUI%203-0078D4" /></a>
<a href="LICENSE"><img alt="GPL-3.0" src="https://img.shields.io/badge/License-GPL--3.0-blue?logo=gnu" /></a>
</p>

<p>
<a href="#highlights">亮点速览</a> · <a href="#quickstart">快速开始</a> · <a href="#recent">最近文档</a> · <a href="#settings">设置与隐私</a> · <a href="#feedback">更新与反馈</a>
</p>

<img src=".github/readme_res/banner.png" width="88%" alt="EricWorkHub 宣传头图，蓝紫色应用图标与半透明文档层叠" />

</div>

---

<a name="highlights"></a>

## 亮点速览

- **应用启动**　自动识别本机安装的 Microsoft Office、Windows 文档工具和 ArtCraft 应用。
- **最近文档**　把 Office、Windows、ArtCraft 的本机近期记录和 Edge 中访问过的 PDF 集中在一个列表。
- **文档操作**　右键可跳到文件位置或网页目录，也可复制路径或链接。打开时可优先使用当前标签页的应用，或交给 Windows 默认应用。
- **窗口布局**　拖动文档区左边缘调整两栏宽度，应用会记住窗口位置、大小和栏宽。再次启动会唤醒现有窗口。

<a name="quickstart"></a>

## 快速开始

1. 在 Windows 11 24H2（Build 26100）及以上 x64 系统上，安装 x64 .NET 10 和 Windows App SDK 1.8 运行时。
2. 从发布页下载并运行 `EricWorkHub_Setup_<版本>.exe`。发布页暂时没有安装包时，可从源码[构建安装包](#构建安装包)。 [GitHub Releases](https://github.com/EricZhang233/EricWorkHub/releases)
3. 从开始菜单启动 EricWorkHub，在左侧选择 **MsOffice** 或 **ArtCraft**。列表会显示本机已安装且可启动的应用。再次单击当前标签，或右键标签，可打开对应的管理入口。
4. 在右侧打开最近文档。应用会在前台自动刷新列表，切回窗口时也会刷新。

Office 和 ArtCraft 相关功能依赖本机安装的相应应用。

## 构建安装包

安装包使用 EricSoftInstaller 构建。需要 Git、PowerShell 7.3 或以上版本、.NET 10 SDK、Visual Studio C++ x64 构建工具和 Windows SDK。[EricSoftInstaller 项目](https://github.com/EricZhang233/EricSoftInstaller)

在仓库根目录运行以下命令以构建安装包。

```powershell
pwsh.exe -NoProfile -File .\installer\build.ps1 -DestinationDirectory .\artifacts
```

脚本在系统临时目录构建 Release 并拉取锁定版本的 ESI，输出 `artifacts\EricWorkHub_Setup_<版本>.exe`。版本来自 `Version.cs`。传入 `-VerifyRecovery` 可额外验证安装恢复流程。传入 `-SignCertificateThumbprint` 可让 ESI 为安装包签名。

<a name="recent"></a>

## 最近文档

| 来源 | 读取范围 |
| --- | --- |
| Microsoft Office | 本机记录的最近文档，包括 Word、Excel、PowerPoint、Access、Publisher、Visio、Project、OneNote 和保存到本机的 Outlook 文件 |
| Windows | 系统最近项目及应用的跳转列表，包括 Notepad、Paint 和系统中仍安装的 WordPad |
| Microsoft Edge | 本机 Edge 用户配置中访问过的 PDF，以只读方式查询 |
| ArtCraft | 本机已安装应用记录的最近文件和项目 |

相同文档会合并，并保留关联应用。只有写入本机近期记录的项目才会进入列表。

<a name="settings"></a>

## 设置与隐私

「更多 → 设置」可调整文档打开方式，也可打开缓存文件夹。窗口设置保存在当前用户的注册表中，公告已读状态、缓存和日志保存在本机临时目录。界面随 Windows 语言显示简体中文或英文。

近期记录在本机处理，应用不含遥测或广告追踪。可通过「更多 → 隐私/权限」查看说明。[隐私政策](PRIVACY.md)

<a name="feedback"></a>

## 更新与反馈

标题栏铃铛提供公告，有未读公告时会变红。「更多 → 更新历史」显示已发布版本的更新说明。应用内更新需要已登记的安装和可用的正式安装包。展开「更多」底部的项目卡片，可打开 GitHub 项目主页或问题反馈入口。[GitHub 更新日志](https://github.com/EricZhang233/EricWorkHub/releases) · [提交问题反馈](https://github.com/EricZhang233/EricWorkHub/issues/new)

## 许可证

EricWorkHub 由 EricSoft 开发，采用 GPL-3.0 许可证。[许可证](LICENSE) · [GitHub 联系方式](https://github.com/EricZhang233)
