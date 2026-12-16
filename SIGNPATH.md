# SignPath Foundation 申请备忘

SignPath Foundation 为符合条件的开源项目提供免费的 Windows Authenticode 签名。证书登记在基金会名下，私钥由签名服务托管。通过审核后，可把签名接到现有 GitHub Actions 发布流程。

- [申请入口](https://signpath.org/apply)
- [开源项目审核条件](https://signpath.org/terms.html)
- [GitHub Actions 接入文档](https://docs.signpath.io/trusted-build-systems/github)

## 申请前

- 仓库已公开，许可证为 GPL-3.0。使用 EricSoftInstaller 生成可下载的 Windows x64 安装包。 [项目 Release](https://github.com/EricZhang233/EricWorkHub/releases)
- 准备项目用途和维护记录。基金会会审核可验证的项目声誉，公开条款未列固定 Star 门槛。
- 准备 `Code signing policy` 并在项目首页和下载页面公开，列出维护者、审核者、签名批准者、服务归属和隐私说明。团队成员按要求为 GitHub 和 SignPath 启用多因素认证。

## 接入时

若采用 GitHub 托管 runner，可由 SignPath 验证待签名产物的来源。申请签名的目标为 `EricWorkHub.exe`、`EricWorkHub.dll` 和 ESI 生成的安装包。接入时核对三者使用同一个产品版本，保留第三方依赖原有签名。

签名放在构建和 PE 文件修改之后。收到人工批准后的签名产物，由新版安装器的发布流程核对 Authenticode 和最终产物。
