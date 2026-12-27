# 第一轮维护记录

## 基线

DELL，Windows x64，.NET SDK 9.0.316。开始时本地 main 与 GitHub main 均为 `ad427af`（2.4.0），工作区干净。近期已加入离线查找存档、自动更新、监控、冲突提示、快照和深色仪表板。未找到独立待办文件。按中英文 README、现有测试和 CI 核对行为，保留 WPF、MVVM 和 Core 分层。

在项目根目录运行 `dotnet build GameCloudSync.CSharp/GameCloudSync.sln -c Release` 和 `dotnet test GameCloudSync.CSharp/GameCloudSync.sln -c Release --no-build`，构建 0 警告、0 错误，299/299 通过。所有演练仅使用临时目录、模拟 WebDAV 或独立便携副本，不接入真实存档或网盘。

## 增量 1 · 备份与恢复

6 个用例先在基线上全部复现问题，修复后 Release 测试 305/305 通过。拒绝空目录备份、空 OneDrive 和空快照恢复。复制重试后仍不稳定时不发布。记录本地文件名、长度和写入时间，在替换前及旧目录改名后复查，下载期间新增或改写存档会中止。快照复制完成才可见。此检查不能识别刻意保持长度和时间完全相同的改写。

## 待验证

- 历史版本下载到同名文件夹、删除失败与加载失败。
- 发布重名、版本保留、断网和双端冲突处理。
- 用独立配置启动打包后的程序，核对用户可见的结果。
