# 羊村助手 · 双端迁移记录

## 边界与基线

- 原项目 `src/SheepAssistant.Desktop`（WPF）、`publish/SheepAssistant` 保留作回退，不替换原发布目录。开始时 main 领先 origin/main 两个提交，工作区已有 README、Core、WPF、tests 的未提交修改和未跟踪的 `MineExcavation.cs`、`MineExcavationChecks.cs`；不得重置或漏掉这些文件。
- 不使用真实账号，不执行真实写入；只用临时配置、假传输、DemoSession 和离线窗口测试。构建不等于真机或线上验证。
- 现有 `SheepAssistant.Core` 为 net10.0，无 WPF 依赖。直接使用 TaskRegistry 全部 5 个处理器、AccountSessions/QueueRunner、ForumLogin/AMF、DailySchedule、Frontline、SingleDispatch/TowerDispatch；不另写协议。WPF 的 MainWindow.* 还承担账号切换、保存、验证码和调度，不能只替换主窗口。

## 路线

1. 并列新增 `SheepAssistant.Client`（共享 Avalonia/MVVM）、`SheepAssistant.Windows`、`SheepAssistant.Android`。复用 ProfileStore、QueueExecutionService；平台层负责秘密保护、浏览器和进程生命周期。
2. 移植账号/任务编辑、离线/预览/执行、前线与派工、历史与定时；宽屏与窄屏分别适配。Windows 共享 v2 和 instance.lock，Android 沙箱独立。导入配置不继承授权。
3. 原回归 + 新增离线测试，独立输出 EXE、APK，检查包内容与签名，记录未验证项。

## 进度

- 已完成源码与本地工具链盘点。PATH 的 dotnet 仅有运行时；可用 SDK 是 `$HOME/.dotnet/dotnet.exe` 10.0.203，已为它安装 android workload 36.1.2。JDK 21 和 Android SDK 下载至仓库外 `E:/tmp/sheep-net10`。本机 `JavaSdkDirectory=E:/tmp/sheep-net10/jdk/jdk-21.0.13.1+2`、`AndroidSdkDirectory=E:/tmp/sheep-net10/sdk2`（platform 36、build-tools 36.0.0）。
- 已建立三项目、共享 ViewModel、宽/窄布局、Windows WebView2 和 Android WebView/Keystore。WPF 只给 `ProfileStore.cs` 增加可选保护器和共用解析入口，未改变 WPF 默认 DPAPI 格式。Core、WPF 原测试均通过。新增 `tests/SheepAssistant.Client.Tests` 在 Windows 通过 81 项离线断言，含 1180、392 和 360 宽度的 Avalonia Headless 页面构造与布局。
- 初版 Avalonia 11 的 SkiaSharp Android 报 XA0141，已升级全套 Avalonia 12.2.2，使用新的 `AvaloniaAndroidApplication` / `IActivityApplicationLifetime`。Windows 显式配置 HarfBuzz，解决实际启动报错。两个宿主应顺序构建，避免共享 PDB 锁冲突。
- 已修复系统文件选择器导致 Activity 暂停、取消导出的问题，增加本机配置目录覆盖保护；Windows 发布仅带 WebView2 原生控制器，不依赖 WPF UI。已新增 `SheepAssistant.Dual.slnx`（含 Android 设备测试共 9 个项目），使用 `dotnet sln ... list` 校验项目清单。未提交、未推送、未改原版 CI 发布通道。

## 功能对照与维护入口

| 原功能 | 双端入口及注意点 |
| --- | --- |
| MainWindow、账号配置、切换登录 | `Client/ViewModels/Accounts.cs`、`Services/Platform.cs`：登录核对 UID 后绑定或切换，队列不允许切换角色，自动登录遇验证码串行提示。缩写 Client 指 `src/SheepAssistant.Client`。 |
| 登录/凭据 | `Windows/EdgeLogin.cs` 链接原 PasswordLogin、BrowserConnection；`Android/MobileLogin.cs` 使用 Core HTTP 表单和手动 WebView；`Android/AndroidProtection.cs` 使用 Keystore AES-GCM，禁止明文降级，Android 沙箱不备份。 |
| 任务编辑 | `ViewModels/Items.cs`、`ShellViewModel.cs`、`Views/QueueView.axaml`：抓苦工、敲间谍狼、访问好友奖励、矿山加速及白名单、挖掘矿山（取消重开须确认）。校验草稿、500 ms 延时保存、撤销、复制、总览、排序、右键与触屏操作。总览以按任务分组的摘要代替 WPF 可点击表格列，点任务进入编辑。 |
| 队列与历史 | `ViewModels/Execution.cs` 链接原 QueueExecutionService，模拟与真实会话隔离。全队列、单任务和从此处运行，进度、停止、分账号日志、复制、v2 JSON 历史。界面列最近 200 条，Windows 可打开完整目录。 |
| 定时与派工 | 定时用原 DailySchedule、磁盘计划及按天独占 claim；另存 `avalonia-schedule.json`，不会只凭旧版授权启动联网执行。`ViewModels/Dispatch.cs` 复用 Frontline、SingleDispatch、TowerDispatch，塔地图/列表同步，派工绑定会话，不持久化。Android `RunService` 仅在联网队列和已确认的派工步骤运行时启动，普通切屏不再取消队列；后台不触发新定时或下一轮派工。已提交写入不撤回、不自动重发。 |
| 配置传输 | `ViewModels/Transfer.cs`：只导入/导出账号与任务，导入追加、不覆盖，重新生成 ID、默认关闭勾选与记住密码，拒绝重复 UID。配置含个人信息，严禁提交到 Git。定时去重只对本机有效。 |
| 更新 | `Services/ReleaseChannel.cs`：仅识别匹配平台的正式资产，不接受 WPF 包。Windows 复用 ReleaseUpdate 的 SHA256、路径、解压及版本校验；Android 跳转官方发布页，由用户及系统完成安装。当前测试 APK 不作为正式更新资产。 |

## 本机复现与验证结果

```powershell
$env:DOTNET_ROOT = "$HOME/.dotnet"
$env:SHEEP_RENDER_TESTS = 'E:/tmp/sheep-net10/visual' # 可选，只渲染测试数据
pwsh -NoProfile -File scripts/Publish-Dual.ps1 -DotNet "$HOME/.dotnet/dotnet.exe" -AndroidSdk E:/tmp/sheep-net10/sdk2 -JavaSdk E:/tmp/sheep-net10/jdk/jdk-21.0.13.1+2
```

### 1.0.5 · 任务与账号拖动反馈

- `MainView.Drag.cs` 补齐移动阶段：仅右侧「≡」捕获指针，拖起行高亮跟手；按原始行位置判断目标，相邻行让位。松手时才调用 `Reorder`，保留当前账号，按布局变化补偿位移并缓动落位。列表外松手、返回或丢失捕获时复位；切页、旋转和卸载清理变换。
- 新增 16 项触摸断言，旧版复现跟手失败，修复后客户端 161 项检查通过（独立运行及完整发布）。Core、WPF、Windows 离线启动、ZIP 解压启动、APK v3 签名和 16 KB 对齐检查通过。
- Android 15 专用模拟器 `SheepOfflineLab-7`，1.0.4 覆盖安装至 1.0.5。ARM64 转译与 x86_64 均通过包哈希核对、独立 Keystore 检查、冷启动、离线 5/5 和 HOME 恢复。x86_64 竖屏慢拖截图测得任务高亮中心 y=625、679，账号 y=536、596，松手后高亮消失且换位成功。另测列表外取消、普通滑动滚动、当前账号保留，已还原原始排序。未使用物理设备或真实账号。
- `publish/Dual/SheepAssistant-Android-test.apk` **1.0.5 / versionCode 6**，同一 Android Debug 测试证书，SHA256 `143C7F89556D0DA3B474AC8485B6508FB853EEB5ACFB203FED004F77F49E1785`。
- `publish/Dual/SheepAssistant-Avalonia-win-x64.zip` SHA256 `0BD9F10388ABC0313D2AFDAD706FC9E6CC402FCDAE2AAA169857F9AB9A2547E6`。

### 1.0.4 · 小高度队列与横屏回归

- 旧版在 640×336（1280×720、320 dpi 扣除状态栏）下任务列表可视高度为 0。`QueueView` 现依据可用高度压缩空白，宽度足够时把运行范围和按钮放到右侧；总览选项随任务滚动，极小分屏可滚动整页。编辑器和列表复用原命令与数据，桌面保留双栏。
- `tests/SheepAssistant.Client.Tests/Program.cs` 增加 64 项断言。依次改变同一窗口尺寸，验证渲染后任务与控件上中下三点能命中、总览末项可达、编辑与返回、分屏滚动和竖屏复位。修复后 640×336 和 568×296 的任务可视高度分别为 133 和 93 个逻辑单位。客户端共 145 项，两次运行均通过；`Publish-Dual.ps1` 退出码 0，Core、WPF、Windows EXE、ZIP 校验与解压启动、APK 签名和对齐均通过。
- Android 15 专用模拟器 `SheepOfflineLab-7`，1.0.3 → 1.0.4 覆盖安装，ARM64 转译和 x86_64 均核对设备 APK 哈希、Keystore 独立测试、冷启动、5/5 离线和 HOME 恢复。x86_64 在 1280×720 横屏实测列表可视区域 `[42,380][828,643]`，运行区从 x=864 开始；打开首项、滚到末项、打开挖掘参数、返回竖屏，进程、5 项勾选与离线结果保留。另测横屏冷启动和参数总览开关。未做物理设备或真实账号验证，见 [真机清单](ANDROID-CHECKLIST.md)。
- `publish/Dual/SheepAssistant-Android-test.apk` **1.0.4 / versionCode 5**，同一 Android Debug 测试证书，SHA256 `38CD76C879E29A840F92C6CD490C605327C37B64103CA4BEA41A1EEF4E8A18D5`。
- `publish/Dual/SheepAssistant-Avalonia-win-x64.zip` SHA256 `7FA2AA2C6286A427A1A8A19134E1F1BF05EC38D6434D983E4269389A3EF28D0C`。

### 1.0.3 · 历史构建记录（下列哈希仅供对照）

本轮双端发布脚本退出码 **0**，本机日志 `E:/tmp/sheep-net10/avd-lab/dual-103.log`，无编译警告或错误。运行了 Core 离线回归、原 WPF STA 存储与窗口测试、新客户端 81 项断言。新增测试包含旧配置拆分、DPAPI 和期限、实例锁、无效草稿、五类任务模拟、假会话只读预览、UID 不符拦截、拒绝执行与派工、取消验证码、定时授权和去重、文件选择器、导入和宽窄布局。另对实际 ZIP 做错误哈希拒绝、正确校验解压和启动验证。生成物在 Git 忽略的 `publish/Dual/` 下：

- `Windows/SheepAssistant.exe`：win-x64 自包含，需保留依赖。发布目录和解压后的 EXE 都通过 `--offline-smoke`（临时目录，自动运行 Demo，退出码 0）。未做 Authenticode 签名。
- `SheepAssistant-Avalonia-win-x64.zip` SHA256 `147ECBF58B50EA077278B3079112D66F8296AFDBFBECEC7FD3180DDAC1330D97`。
- `SheepAssistant-Android-test.apk` **1.0.3 / versionCode 4**，SHA256 `0BD1797AC0ECE5EE774F1EC42B19754AAEDA11C48EB32C654B47E2D2D44E2A6D`。Release 构建，**Android Debug 测试证书**，通过 apksigner v3、zipalign -P 16、aapt2 包名/入口/目标 API/ABI 检查。包名 `com.sheepassistant.mobile`，minSdk 28、targetSdk 36，arm64-v8a 与 x86_64。请勿将 unsigned APK 或测试证书用于正式发布。

## Android 1.0.3 / 双端按钮对齐

- `src/SheepAssistant.Client/App.axaml`：显式让按钮内容垂直居中，保留手机最小高度 44、桌面 38 和列表左对齐。按钮组改用 WrapPanel 的项间距和行间距，避免仅给按钮留底部空隙；复选框图标和文字居中对齐。`tests/SheepAssistant.Client.Tests/Program.cs` 按实际文字行而不是拉伸后的文本容器检查 6 个按钮；旧版在“全选”上复现失败，修复后 3 种宽度均通过。
- 本轮新建独立 Android 15 `SheepOfflineLab-1`（实例 1，创建时间 1797693962670452，专用 ADB 服务 15048，127.0.0.1:16416），只用新建的默认假配置。1.0.2 → 1.0.3 覆盖安装，x86_64 和 ARM64 转译均核对设备 APK 哈希、冷启动、2/2 离线、HOME 恢复和截图；独立 Keystore 进程读写通过。未使用日常设备或真实账号。
- 1440×3200、588 dpi：按 UIAutomator 按钮边界与截图字形比较，六个按钮高度均为 162 px，文字中心从偏上 13.5–15 px 改为偏下 3–4.5 px。720×1280、320 dpi 复测偏差 1 px。实际点“清空”及“全选”后两项任务分别全部取消和恢复勾选。对比图见 `publish/Dual/Button-alignment.png`；日志和原图在 `E:/tmp/sheep-net10/avd-lab/`：`103-smoke.log`、`buttons-*.log`、`layout-before-0.png`、`layout-after-0.png`。仍未验证用户手机上的特定字体、系统缩放。

## Android 1.0.2 主界面恢复截图

- 1.0.1 的 `MainActivity` 对整个窗口设置了 `FLAG_SECURE`。在 `SheepOfflineLab-7` 的同一假账号队列页，旧版 `adb exec-out screencap -p` 得到全黑 PNG，覆盖安装 1.0.2 后队列文字和按钮清晰可见。移除主窗口的禁截图标志，保留 `MobileLogin.cs` 浏览器登录弹窗的独立保护。Android 13+ 调用 `SetRecentsScreenshotEnabled(false)` 限制最近任务缩略图，不限制主动截图。未联机打开登录弹窗，未验证厂商最近任务实现。
- `scripts/Test-AndroidEmulator.ps1` 增加主窗口 SECURE 标志检查：在 1.0.1 上按预期报错，1.0.2 通过。Android 15 MuMu 的 x86_64 和 ARM64 转译模式下，已安装 `base.apk` SHA256 均匹配 1.0.2 交付包，冷启动、离线任务 5/5、HOME 后返回及日志截图均通过。独立 x86_64 Keystore 跨进程测试也通过。没有使用真实账号或日常设备。
- 本机证据：`E:/tmp/sheep-net10/avd-lab/` 下的 `shot-101-smoke.log`、`shot-102-smoke.log`、`shot-old.png`、`shot-102-queue.png`、`shot-102-log-x86_64.png`、`shot-102-log-arm64-v8a.png`。

## Android 1.0.1 闪退复现与修复

- 通过 MuMuManager `create` 新建 Android 15（API 35）`SheepOfflineLab-7`，不是复制原有实例。仅连接该实例的回环地址，使用独立 ADB 服务端口 15047、显式 `-s` 和实例创建时间核对。未连接或安装到日常设备。仅用 `.invalid` 假账号与合成数据，未提交登录请求。
- 原发布包 `2DEE3C00…` 可稳定触发启动异常。`am start -W` 报 `Status: ok` 但进程随即消失，logcat 为 `java.lang.UnsatisfiedLinkError: No implementation found for void ...MobileApplication.n_onCreate()`。证据 `E:/tmp/sheep-net10/avd-lab/baseline-crash.log`。原 Release 生成的 `ApplicationRegistration.registerApplications()` 为空，两个 ABI 的静态桥接表均无该入口。
- 仅用 `-p:AndroidEnableMarshalMethods=false` 独立重编译，生成的 `ApplicationRegistration.java` 已动态注册应用，冷启动正常。将其固定到 `src/SheepAssistant.Android/SheepAssistant.Android.csproj`。不依赖 Debug 构建，也没有关闭 Keystore 或屏幕保护。
- 实验包用系统 DocumentsUI 从 JSON 追加假账号 `LabFake-01`，验证默认禁用、不导入密码，勾选后离线五项全部完成。在账号页保存假密码，1.0.1 同签覆盖安装后仍显示“已记住密码”。发现 `profiles-export.json.json` 双后缀，改为 Android 仅提供文件名主体；1.0.1 单独构建实测重复 UID 拒绝导入。最终交付包复测导出名 `profiles-export.json`，读回 JSON 含两份配置和五种任务，无假密码、Cookie、会话或定时授权。再导入 `LabOffline-02` 提示“已追加 1 个未启用账号”，取消系统选择器后恢复“就绪”。
- 新增 `tests/SheepAssistant.Android.Tests`：独立包 `com.sheepassistant.offlinechecks`，无 INTERNET 权限，链接正式 `AndroidProtection.cs` 与共用 ProfileStore。实测写入后强停进程再启动读取，密码与模拟会话均恢复，错误 UID 被拒绝，私有文件未检出假明文。检查程序不打入交付 APK。

### 1.0.1 交付包的设备回归

- 以 `publish/Dual/SheepAssistant-Android-test.apk`（65,588,640 字节）分别指定 `--abi arm64-v8a`、`--abi x86_64` 安装，核对 `dumpsys package` 的 `primaryCpuAbi` 与版本，设备 `base.apk` 的 SHA256 均等于 1.0.1 哈希 `706576FEEF26587FDD70D39708E1F6A3A5A161016087C807C409A9E2E8D22192`。原 1.0.0 和 1.0.1 的包名及本机测试证书 SHA256 一致，`versionCode` 由 1 变为 2。没有用实验包的结果代替交付包验证。
- `scripts/Test-AndroidEmulator.ps1` 对交付包检查进程存活和 UI，不仅检查 `am start`。两个 ABI 均验证**冷启动 → 5/5 离线完成 → HOME → 同进程返回仍为 5/5**（转译 ARM64 PID 6897，x86_64 PID 7398）。另在 x86_64 上验证竖屏 720×1280 → 横屏 1280×720 → 竖屏，进程、选中账号、5/5 结果都保留，旋转策略已还原。独立 Keystore 测试包运行在 x86_64 上，读写阶段进程不同。
- 原始证据位于 `E:/tmp/sheep-net10/avd-lab`：`verified-smoke.log`、`rel-export.json`、`relimport.xml`、`relcancel.xml`、`rel-landscape.xml`、`rel-portrait.xml`。MuMu 的 `uiautomator` 输出 XML 后其自身退出时出现 SIGSEGV；`Cmdline: uiautomator`、PID 和助手 `dumpsys activity exit-info` 区分了该工具异常和原包启动异常。交付包回归没有出现新的助手进程崩溃。模拟器网络没有全局关闭，队列用 DemoSession，未做网络隔离断言；关闭了该测试配置的自动更新检查。

复测时先在仓库外构建存储测试包。脚本不负责安装，仅允许 `SheepOfflineLab-数字` 的专用测试实例。务必重新核实目标实例、创建时间及端口，不使用主实例、真机或含真实配置的环境。先在该实例安装交付 APK 和 `com.sheepassistant.offlinechecks-Signed.apk`。默认新建账号的任务数为 2；本轮将唯一勾选的五任务假账号移到首位，使用 `-ExpectedTasks 5`。已验证填错创建时间会被拒绝。

```powershell
$lab = 'E:/tmp/sheep-net10/avd-lab'
& "$HOME/.dotnet/dotnet.exe" publish tests/SheepAssistant.Android.Tests -c Release --artifacts-path "$lab/check-artifacts" -o "$lab/check" -p:AndroidSdkDirectory=E:/tmp/sheep-net10/sdk2 -p:JavaSdkDirectory=E:/tmp/sheep-net10/jdk/jdk-21.0.13.1+2
pwsh -NoProfile -File scripts/Test-AndroidEmulator.ps1 -Adb E:/tmp/sheep-net10/sdk2/platform-tools/adb.exe -ServerPort 15047 -Serial 127.0.0.1:16608 -MuMuManager D:/Games/MuMuPlayer/nx_main/MuMuManager.exe -MuMuIndex 7 -CreatedTimestamp 1797689548928497 -ExpectedTasks 5
```

## 未验证项与下次接续

1. 实测环境仅为 Android 15 MuMu，ARM64 通过模拟器原生桥转译，不等价于物理 ARM64 真机。尚未验证用户手机、API 28/36、各厂商软键盘、多窗口和低内存回收。
2. 未进行真实账号登录、真实联网预览、任何游戏写入或联机升级。后续联调仍需授权，尤其是 Android HTTP → 游戏同步、WebView 安全提问与会话清理、验证码以及派工回执。未逐项证明与 WPF 的所有交互完全等价。回退前关闭新助手，原版本位于 `publish/SheepAssistant/羊村助手.exe`；如原版已有定时计划，留意其授权仍可能生效。
3. 尚无正式签名和线上发布联调。正式发布前另配受控密钥、验证同签升级，再接入双端 CI。测试密钥不进 Git；不将正式 APK 覆盖安装到含有重要数据的测试环境。
