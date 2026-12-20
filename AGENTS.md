# 本地交付约定

- 每次完成程序修改后，运行 `scripts/Publish-Dual.ps1` 测试并打包 Windows 和 Android。构建工具路径见 `PROGRESS.md`。
- 复用 `publish/Windows/SheepAssistant.exe`、`publish/SheepAssistant-Avalonia-win-x64.zip` 和 `publish/SheepAssistant-Android-test.apk`，不按功能、日期或版本另建交付目录。
- 如果本项目的助手已打开，使用发布脚本正常关闭后再覆盖。不要强杀进程或跳过未保存提示。
