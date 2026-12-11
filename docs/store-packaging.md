# Microsoft Store 维护者发布指南

## 本地打包

在 Windows 11 x64 上安装 .NET 10 SDK 和 Windows SDK 10.0.26100.0 或更新版本，从仓库根目录运行。

```powershell
dotnet test
pwsh.exe -NoProfile -File .github/scripts/PackageStore.ps1 -OutputDirectory (Join-Path $env:TEMP 'eric/ericworkhub/store-output')
```

MSIX 的版本来自 `Version.cs`。商店包清单的第四段版本号保留为 `0`。后续更新沿用相同的 Partner Center 产品和包标识。

## Partner Center 提交

首次提交需在 Partner Center 上传 x64 MSIX，填写隐私政策 URL、商品说明并上传截图。审核备注可说明 `runFullTrust` 用于读取本机应用注册和最近项目、查询 Edge PDF 历史，以及通过 Windows Shell 打开选中的文件。Microsoft Store 负责签名和分发。[微软商店提交检查](https://learn.microsoft.com/en-us/windows/apps/publish/store-readiness-checklist)

如需在本机测试未签名包，可解包后使用开发注册。正式发布前，验证 Windows 11 24H2 上的启动、文档访问和更新，并运行 Windows 应用认证工具包。[微软本机测试说明](https://learn.microsoft.com/en-us/windows/msix/desktop/desktop-to-uwp-manual-conversion#test-your-application-before-packaging)

## GitHub Actions

首次上架后，推送与 `Version.cs` 匹配的 `v` 版本标签可触发 `EricWorkHub-BuildStore`，运行回归测试、构建 MSIX 并上传到 Partner Center 草稿。「此版本新增内容」来自该提交的 `.releasenote.md`，超过 1,500 字符时保留节选和完整原文链接。确认草稿后在 Partner Center 手动送审。

工作流通过 Microsoft Entra 应用访问 Partner Center。为该应用分配 Manager 角色，并在 **Settings → Secrets and variables → Actions** 配置下列值。[微软提交 API 配置说明](https://learn.microsoft.com/en-us/windows/uwp/monetize/create-and-manage-submissions-using-windows-store-services#how-to-associate-an-azure-ad-application-with-your-partner-center-account)

| Secret | 值 |
| --- | --- |
| `AZURE_AD_TENANT_ID` | Microsoft Entra 租户 ID |
| `AZURE_AD_APPLICATION_CLIENT_ID` | Entra 应用客户端 ID |
| `AZURE_AD_APPLICATION_SECRET` | Entra 客户端密钥值 |

只需要手动打包时，运行工作流并关闭 `upload_draft`。在 `.releasenote.md` 或 Git 附注标签说明中加入大小写不敏感的 `[no-publish]`，可跳过该次商店构建和上传。发布带 `v` 标签的 GitHub Release 时，`.releasenote.md` 会同步到 GitHub 正文。
