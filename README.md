# EricWorkHub

Microsoft Office、Windows 文档处理应用与 ArtCraft 创作工具的启动器。自动识别已安装应用，集中查看本机记录过的文档，无需配置。

## 使用

EricWorkHub 需要 Windows 11 24H2（Build 26100）或更新的 x64 系统。

Microsoft Store 是 EricWorkHub 的安装和更新渠道。「更多 → 检查更新」打开 EricWorkHub 的商店商品页。GitHub Releases 提供源码和版本说明。[Microsoft Store 商品页](https://apps.microsoft.com/detail/9N7L931G375F) · [GitHub 发布记录](https://github.com/EricZhang233/EricWorkHub/releases)

左侧通过 **MsOffice / ArtCraft** 切换应用组，启动时默认 MsOffice。ArtCraft 页显示本机已安装的 Craft 应用，简介按 Windows 界面语言读取上游翻译，缺少翻译时使用官方英文。点击应用即可启动，点击右侧文档即可打开。前台每 7.5 秒刷新应用与文档，重新聚焦时立即刷新。单一来源暂不可读时保留其上次记录，成功返回空结果时清空，过期、已删除或不再有可用应用的记录继续过滤。

右键文档可打开所在位置、复制路径或链接；网络目标交给资源管理器，网页目标可打开网页目录。文档变化时后台更新可见缩略图，等待期间保留旧图。重复启动会唤醒已有窗口，后续进程退出。

Notepad、Paint、WordPad 排在 Word 之前，均使用英文应用名与系统图标；仅显示实际存在且可用的应用，系统已移除 WordPad 时自动隐藏。TXT 最近文档统一标为 Notepad，其他来源不会再为同一 TXT 添加 Word 标签。Paint 仅接入自身系统最近记录中的图片，不将所有图片误认为 Paint 历史。

单击未选中的分段切页。右键任一分段或单击已选中的分段，即可打开对应管理入口。MsOffice 优先唤醒现有安装或维护窗口，也可打开 Windows 的「已安装的应用」或 Office 官方安装指南。ArtCraft 会打开本机 Launcher。缺少 Launcher 时打开项目主页。

标题栏的铃铛用于查看公告。有未读公告时铃铛变红，展开公告正文后记为已读。「更多」中的「更新历史」显示 GitHub 上的版本、日期和更新说明。「隐私/权限」提供应用内说明和在线隐私政策。展开底部项目卡片可访问 **Microsoft Store**、**Github HomePage** 和 **问题反馈**。

可在设置中选择打开文档时优先使用当前标签页的应用，或使用 Windows 默认应用。用于 GitHub 发布历史查询的访问令牌为可选项，由 Windows 按当前用户加密保存。界面随 Windows 显示语言使用简体中文或英文。

拖动文档区左侧边框调整两栏宽度，悬停时显示水平调整光标，两栏之间不保留独立拖动柄或空白列。没有文档时保留空白文档区。窗口位置、普通窗口大小、最大化状态和栏宽会自动记忆；最小化关闭不会覆盖普通边界，兼容负坐标多屏与 DPI 变化。

## 最近文档

右侧使用一份全局列表，自动汇总所有来源，合并同一文档并保留关联的应用和来源：

- Office 的常规、账户和应用专用最近记录。
- Office 最近文件缓存和 Windows 最近项目。
- 各应用向 Windows 提供的最近文档跳转列表。
- 全部 Edge 用户配置中访问过的 PDF。
- 已安装 ArtCraft 应用的本机最近文件和项目。按完整路径匹配 Windows 最近项目的记录时间，找不到匹配时保留应用的最近顺序。

覆盖 Word、Excel、PowerPoint、Access、Publisher、Visio、Project、OneNote 的文档类型，以及保存到本机的 Outlook 邮件、模板、联系人和日历文件。OneDrive 目录内的最近文件会保留 OneDrive 关联。Teams、Microsoft 365 Copilot、Clipchamp、Skype for Business 等应用通过其可用的系统最近文档记录接入；是否有结果取决于应用是否向 Windows 提供了文档目标。

本工具不扫描全部文档目录、不读取邮箱内容、不登录云账户。仅存在于云端应用首页、没有写入本机记录的最近项不在本次覆盖范围内。OneNote 的已打开笔记本与带时间的最近访问记录会分别标明来源；没有访问时间时明确显示修改时间或时间未知。

本地已删除文件自动过滤；网络或暂不可访问的目标保留，打开时由系统检查。网址的路径、参数大小写保持不变，显示位置省略查询参数。

## 日志与权限

普通用户运行，无需管理员权限。Office 注册表和浏览器历史仅作读取，Edge 数据库使用只读连接，不复制完整浏览历史库。

商店版把窗口设置、公告已读状态和缓存保存在当前用户的包数据目录。日志位于缓存文件夹的 `log` 子目录，可通过「更多 → 设置 → 打开缓存文件夹」查看。

隐私说明见 [EricWorkHub 隐私政策](https://ericzhang233.github.io/EricWorkHub/)。

本地 Debug 构建使用默认 `bin\Debug` 目录。回归测试从仓库根目录运行 `dotnet test`。[开发规范](AGENTS.md)

## Microsoft Store 打包

`EricWorkHub-BuildStore` 在推送与 `Version.cs` 一致的 `v` 版本标签时运行测试、生成 x64 MSIX 并上传至 Partner Center 草稿。简体中文商品页的「此版本新增内容」来自该提交的 `.releasenote.md`。超过商店的 1,500 字符限制时，写入节选和完整说明链接。上传后在 Partner Center 手动送审。

在 `.releasenote.md` 或 Git 附注标签的说明中加入 `[no-publish]`，可跳过本次商店构建和上传。标记大小写不敏感。发布 GitHub Release 时，发布说明仍会同步到 GitHub。

在 GitHub 仓库的 **Settings → Secrets and variables → Actions** 中配置 `AZURE_AD_TENANT_ID`、`AZURE_AD_APPLICATION_CLIENT_ID` 和 `AZURE_AD_APPLICATION_SECRET`。这三个值分别是 Microsoft Entra 租户 ID、应用 ID 和客户端密钥值。将该 Entra 应用加入 Partner Center 用户管理并分配 Manager 角色。

首次提交通过 Partner Center 手动完成。可在 GitHub Actions 手动打包时关闭 `upload_draft`，也可在安装 .NET 10 SDK 和 Windows SDK 10.0.26100.0 或更新版本的 Windows 上本地打包。

发布说明保存在仓库根目录的 `.releasenote.md`。手动发布带 `v` 前缀标签的 GitHub Release 时，工作流会从该次发布对应的提交读取并同步正文。

```powershell
pwsh.exe -NoProfile -File .github/scripts/PackageStore.ps1 -OutputDirectory (Join-Path $env:TEMP 'eric/ericworkhub/store-output')
```

在 Partner Center 上传 `.msix`，填写公开隐私政策 URL，并准备与当前版本一致的截图及中英文商品说明。在商品说明开头说明 Office 和 ArtCraft 功能依赖本机安装的相应应用。包通过商店签名和分发。提交审核前，用签名测试包在干净的 Windows 11 24H2 环境验证启动、文档访问和应用升级，并运行 Windows 应用认证工具包。[微软商店提交检查](https://learn.microsoft.com/en-us/windows/apps/publish/store-readiness-checklist)

后续更新递增 `Version.cs` 的版本号，并沿用同一个 Partner Center 产品和包标识。提交包版本最后一段保留为 `0`。审核备注可说明 `runFullTrust` 用于读取本机应用注册和最近项目、查询 Edge PDF 历史，以及通过 Windows Shell 将文件交给已安装的桌面应用。

商店版使用包的 `LocalSettings` 保存窗口布局、偏好和加密令牌，使用 `LocalState` 保存公告已读状态，使用 `LocalCache` 保存缓存和诊断日志。商店版安装后从默认设置开始。同一包标识的更新沿用商店版自己的应用数据。

重复启动商店版时，Windows App SDK 将启动请求转交给已打开的窗口。启动已安装的商店应用时，EricWorkHub 使用其 Windows 应用列表条目。Windows 11 24H2 可以在 EricWorkHub 运行期间暂存更新，并在应用退出后注册更新包。[WinUI 单实例](https://learn.microsoft.com/en-us/windows/apps/windows-app-sdk/applifecycle/applifecycle-single-instance) · [在用更新](https://learn.microsoft.com/en-us/uwp/schemas/appxpackage/uapmanifestschema/element-uap17-updatewhileinuse)

## 许可证

见 [LICENSE](LICENSE)。作者 [EricZhang233](https://github.com/EricZhang233)。
