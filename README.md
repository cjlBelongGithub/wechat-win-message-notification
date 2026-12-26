# 微信通知助手（WxToastNotifier）

面向 Windows 微信的桌面通知助手，将本地微信新消息显示为 Windows 系统通知。此仓库基于 [上游项目](https://github.com/TerminatorForMHT/wechat-message-assistant-windows) 的 fork 继续维护，针对实际使用中遇到的消息过滤、头像、通知行为和安装问题进行了调整。

## 功能

- 单聊和群聊分别设置提醒方式，可选择跟随微信免打扰、全部提醒或全部静音。
- 尽量识别并过滤自己发送的消息。群消息显示发送人和群名，便于与单聊区分。
- 通知展示联系人头像。优先读取本地头像，必要时下载并缓存，失败后可重试或手动刷新。
- 点击消息通知唤起微信。微信未运行时尝试启动微信。当前版本不会自动定位到指定聊天。
- 通过文件系统事件监听数据库变化，定期校验文件状态以应对遗漏事件。
- 可选堆叠消息横幅，最多显示四条，最新消息在顶部。默认关闭，开启后仍保留系统通知中心记录。横幅使用与主窗口相同的 Windows Mica 材质及滑入淡入、滑出淡出动画。应用横幅可能不遵循 Windows 勿扰模式。
- 支持图片和表情包消息提醒。表情包摘要为空时显示「[表情包]」。
- 支持 Windows 开机启动和后台监听，开机启动时静默运行。关闭设置窗口后可继续在托盘运行。
- 可选的通知中心概览汇总本次运行收到的消息，**默认关闭**。开启后可在设置中清空概览。

Windows 通知顶部的应用名称由系统管理。可在“通知布局”中选择群名优先（默认）、发送人＋群名或原始布局。群名优先将群名放在第一行，发送人和正文放在第二行，便于在折叠状态阅读。设置自动保存，对后续系统通知生效；已有通知和堆叠横幅保持原样。单聊始终显示发送人和正文。

## 环境要求

- Windows 10 1809（10.0.17763）及以上，或 Windows 11。
- Windows 微信 4.1+，已登录并运行。数据库结构和密钥提取方式可能随微信版本变化，部分版本可能无法使用。
- 从源码安装需要 .NET 11 SDK。安装脚本可尝试通过 winget 安装 SDK。
- 安装脚本需要管理员 PowerShell，用于导入本机签名证书并安装 MSIX。首次构建需要访问 NuGet。

## 安装发布包

解压 x64 发布包，在管理员 PowerShell 中运行：

~~~powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1
~~~

安装需要 x64 .NET 11 Runtime。脚本在缺少运行时时尝试通过 winget 安装，并校验 MSIX 与证书的摘要及签名匹配。自签名证书会导入本机 TrustedPeople，请先核实发布来源和证书指纹。安装包内已包含 Windows App SDK。

## 从源码安装

在项目目录打开管理员 PowerShell，执行

~~~powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1
~~~

脚本还原依赖、生成或复用本机签名证书、构建 MSIX 并安装。再次运行会根据已安装版本生成较高的包版本，便于更新。签名证书导入本机 TrustedPeople 证书存储区。请仅运行你已审阅的脚本。

NuGet 直连适合代理导致 SSL EOF 的环境

~~~powershell
.\install.ps1 -NoProxyForNuGet
~~~

也可以指定可信的 NuGet 源

~~~powershell
.\install.ps1 -NuGetSource "https://你的源/v3/index.json"
~~~

## 使用

1. 登录 Windows 微信，打开开始菜单中的「微信消息」。
2. 默认自动查找当前账号的 `db_storage` 并尝试启动监听。存在多个账号时在界面选择要监听的账号；自动识别失败时可点击“重新检测”或使用“选择文件夹”。
3. 分别设置单聊和群聊提醒方式。通知中心概览默认关闭，可按需开启。
4. 使用「发送测试通知」检查系统通知；遇到头像问题可使用「刷新头像缓存」。
5. 可在设置中管理开机启动。Windows 可能通过系统启动应用设置限制启用状态。

开机启动和监听自动启动是两个独立设置。手动打开应用可查看设置和日志。点击通知只尝试唤起微信，能否将窗口置于前台受 Windows 和微信状态影响。

## 常见问题

### NuGet 报 NU1301、SSL EOF 或 NU1900

检查网络和代理

~~~powershell
dotnet nuget list source
curl.exe -I https://api.nuget.org/v3/index.json
~~~

若代理影响访问，尝试 `-NoProxyForNuGet`。该选项仅在还原期间调整当前进程的 `no_proxy`。也可使用可访问的可信源。不要关闭 TLS 证书验证。

### MSIX 提示 0x80073CFB

相同包标识和版本号的内容发生变化时，Windows 可能拒绝安装。请通过最新的 `install.ps1` 构建安装，脚本会递增版本。若仍失败，检查 AppX 部署事件日志和已安装包版本。

### 收不到通知或头像不显示

确认微信已登录、监听已启动，并检查 Windows 的通知权限、勿扰模式以及单聊和群聊提醒设置。可通过测试通知区分系统通知问题和微信数据读取问题。头像下载失败时会重试，也可手动刷新。部分微信版本的数据结构变化可能导致识别失败，请附上脱敏日志和微信版本提交问题。

## 工作原理与隐私

安装在启用 EFS 的驱动器时，通知可能无法读取加密头像。程序会为系统通知创建临时未加密图片副本，原缓存保持原样。使用此方式的通知在一天后过期，临时副本超过两天后会在后续使用时清理。副本位于当前用户临时目录的 `WxToastNotifierToastImages`，请留意其隐私风险。

程序通过本地微信数据识别会话变化，读取数据库所需的密钥可能从微信进程内存中提取。数据库解密结果写入临时目录，原始数据库不应被修改。头像缺失时可能通过微信提供的地址请求图片。

数据库、密钥、配置和头像缓存可能包含个人信息。默认日志只记录运行状态、计数和错误类型，不记录聊天正文、联系人名称、群名或账号标识；请勿将这些文件提交到仓库或公开上传。使用前请自行评估微信服务条款及相关风险。此工具为个人使用提供，不保证适配所有微信版本。

## 开发与测试

项目使用 C#、WinUI 3、Windows App SDK 和 MSIX。主要代码位于 `WxToastNotifier/`，安装辅助脚本位于 `scripts/`。

~~~powershell
dotnet run --project .\tests\RulesTests
dotnet run --project .\tests\SourceCheck
dotnet build .\WxToastNotifier\WxToastNotifier.csproj -c Release --runtime win-x64 --self-contained false -p:Platform=x64 -p:GenerateAppxPackageOnBuild=false
~~~

实际通知、启动任务和微信窗口唤起需要在 Windows 上安装后验证。

## 构建签名发布包

使用具有私钥的 CN=WxToastNotifier 代码签名证书，并指定 Windows SDK 的 signtool.exe。版本取自 Package.appxmanifest。

~~~powershell
.\scripts\Build-Release.ps1 -CertificateThumbprint "证书指纹" -SignToolPath "C:\路径\signtool.exe"
~~~

发布文件写入 artifacts 下的版本目录。相同版本目录已存在时脚本会停止，以免覆盖已有发布文件。

## 致谢与许可

感谢[上游项目](https://github.com/TerminatorForMHT/wechat-message-assistant-windows)及其贡献者的工作。此 fork 在上游代码基础上维护，使用 [MIT License](LICENSE)。

