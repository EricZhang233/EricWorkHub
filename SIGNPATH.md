# SignPath Foundation 申请备忘

SignPath Foundation 为符合条件的开源项目提供免费的 Windows Authenticode 签名。证书登记在基金会名下，私钥由签名服务托管。通过审核后，可把签名接到现有 GitHub Actions 发布流程。

- [申请入口](https://signpath.org/apply)
- [开源项目审核条件](https://signpath.org/terms.html)
- [GitHub Actions 接入文档](https://docs.signpath.io/trusted-build-systems/github)

## 申请前

- 仓库已公开，许可证为 GPL-3.0。截至 2026-11-19，GitHub 尚无公开 Release。先按拟申请的格式发布一个可下载的 Windows x64 ZIP。 [项目 Release](https://github.com/EricZhang233/EricWorkHub/releases)
- 准备项目用途和维护记录。基金会会审核可验证的项目声誉，公开条款未列固定 Star 门槛。
- 准备 `Code signing policy` 并在项目首页和下载页面公开，列出维护者、审核者、签名批准者、服务归属和隐私说明。团队成员按要求为 GitHub 和 SignPath 启用多因素认证。

## 接入时

沿用 GitHub 托管 runner 构建并上传待签名产物，由 SignPath 验证来源。申请签名的目标为 `EricWorkHub.exe` 和 `EricWorkHub.dll`，接入时核对两者使用同一个产品版本。保留第三方依赖原有签名。

签名放在构建和 PE 文件修改之后。收到人工批准后的签名产物，核对 Authenticode 和最终 ZIP，再将该 ZIP 发到 GitHub Releases。
