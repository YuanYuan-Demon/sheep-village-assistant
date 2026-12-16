# 羊村助手 · .NET 10

Windows 桌面工具，基于 C# / WPF / .NET 10，不需要 Node.js。迁移自项目附件中的 .NET Framework 4.8 + TypeScript 工具。参考 [MAA](https://github.com/MaaAssistantArknights/MaaAssistantArknights) dev-v2 的 WPF 前端、任务队列与启动账号切换的设计，独立实现羊村的 HTTP/AMF 通信与账号队列，不复制 MAA C++ 或 UI 源码。

## 功能

- 账号配置：各自的论坛用户名、确认过的游戏 UID、启用状态与任务列表；可调整账号执行顺序。
- 每个账号拥有单独的 CookieContainer / HttpClient / RPC 会话。每次切换及任务开始时再次核对 UID，不匹配立即停止。
- 论坛登录支持原有表单和手动验证码。登录后确认角色。密码默认不保存，可选择 Windows DPAPI CurrentUser 加密保存，按账号分别存储。
- 任务编排：好友综合任务、抓苦工、敲狼；添加、删除、勾选、上下移动或拖拽行头排序；每项任务独立参数。
- 联网预览不发写请求；联网执行需确认；离线模拟完全独立、不连接服务器。抓苦工保留原策略、预算、预留、最小力量、上限和价格复核；敲狼只处理好友和间谍狼名单的交集。
- 顺序执行全部勾选账号的勾选任务；未登录、UID 不符、任务异常或停止时不继续；写请求不自动重发，停止后仍需核对在途写入回执。
- 配置位于 `%LOCALAPPDATA%/SheepAssistant/v2/profiles.json`，密码独立加密保存；不会保存登录 Cookie 或会话令牌。每次重启必须重新验证账号。原版 forum.bin 不自动读取或覆盖。

## 运行和验证

Windows x64，安装 .NET 10 SDK，在仓库根目录运行：

```powershell
dotnet run --project src/SheepAssistant.Desktop
dotnet run --project tests/SheepAssistant.Tests
dotnet publish src/SheepAssistant.Desktop -c Release -r win-x64 --self-contained true -o publish
```

打开 publish/SheepAssistant.exe（保留同目录依赖）。CI 进行 Windows Release 构建、离线测试及发布产物上传。

## 使用流程

1. 新增账号，填写配置名和论坛账号，应用账号信息。
2. 获取验证码，输入密码、验证码并登录，首次绑定需确认游戏 UID。
3. 选择账号配置，增加任务并配置参数；多个账号分别登录后，勾选需要运行的账号。
4. 先离线模拟，再联网预览。核对任务顺序、角色和预算后才执行联网操作。
5. 若服务器返回写入错误或回执异常，先手动核对游戏状态，不盲目重复执行。

预算和次数上限为**每个任务**而非整个账号的累计限额；多个相同任务会分别消耗额度。离线模拟每次重置；联网预览不会修改服务器状态，因此重复任务的预览不代表累计结果。

## 迁移状态和限制

此分支为迁移候选，需通过 Windows CI 和实际客户端联调后方可替换原版本。原版 Edge 专用登录路径、论坛安全提问、会话过期后自动恢复、每日定时启动、原版完整测试集和 GUI 自动化测试尚未迁移。验证码不自动破解；账号切换只在本次程序内已经验证的独立会话之间进行。不含 MAA 的图像识别/ADB/游戏截图逻辑，因为羊村现有工具直接使用 HTTP/AMF。未执行真实账号登录或真实写请求。
