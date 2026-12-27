# 第三轮维护记录

接续 [第二轮](round-2.md) 的本地提交 `b473637` 和 14 个未完成文件。仅用隔离数据。保留 2.4.0 程序版本号，以下均为本地构建，未推送或发布。测试目录与分发目录分开。

## 1. 嵌套目录、历史与快照

检查本地、其他游戏、备份和快照位置的相互包含关系，包括已暂停的游戏、导入批次内的条目、扩展路径和可解析的目录链接。禁止重叠复制和递归跟随目录链接。按实际选项恢复快照，同一秒同大小也可区分。仅清理格式匹配的快照。

新增定向测试先复现了监控中的恢复入口未拦截嵌套路径。修复后 Release 构建零警告零错误，Core 363 + App 15 = 378 项通过。首个可运行包 `build/round-3-paths/GameCloudSync.exe`。从独立副本实际执行 `--minimized`，启动自动恢复、快照原文、监控再上传、保留 1 份和嵌套存档拦截均通过。

## 2. WebDAV 下载与断网恢复

4 个用例先复现了返回成功但字节不足、列目录后文件更换、短传输没有重试和覆盖旧文件的问题。现在逐文件流式写入唯一临时文件，核对 HTTP 与目录提供的文件长度。支持强 ETag 的服务器会收到条件下载请求。中途断网可重试，取消、长度错误或版本变化均不替换原文件。保留合法空文件和只支持弱 ETag 的服务兼容性。

Release 零警告零错误，Core 372 + App 15 = 387 项通过。产物 `build/round-3-transfer/GameCloudSync.exe`。服务器不提供长度或版本时，无法用缺失的属性判断内容是否完整。这一轮网络异常由模拟服务提供。

## 复验命令

在仓库根目录使用 PowerShell 7 和 .NET 9 SDK。运行入口验证前需要没有其他 GameCloudSync 实例，脚本会自行检查。每次新建独立目录，结束时仅停止本次副本，保留测试记录。

```powershell
dotnet build GameCloudSync.CSharp/GameCloudSync.sln -c Release
dotnet test GameCloudSync.CSharp/GameCloudSync.sln -c Release --no-build
dotnet publish GameCloudSync.CSharp/src/GameCloudSync.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o build/round-3-paths
./scripts/test-portable.ps1 -Executable ./build/round-3-paths/GameCloudSync.exe
```

## 后续与验证范围

继续核对 WebDAV 不完整下载、断网与冲突、导入设置时的错误恢复。未连接真实云盘或 NAS，未使用用户存档。
