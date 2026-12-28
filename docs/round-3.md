# 第三轮维护记录

接续 [第二轮](round-2.md) 的本地提交 `b473637` 和 14 个未完成文件。仅用隔离数据。保留 2.4.0 程序版本号，以下均为本地构建，未推送或发布。测试目录与分发目录分开。

## 1. 嵌套目录、历史与快照

检查本地、其他游戏、备份和快照位置的相互包含关系，包括已暂停的游戏、导入批次内的条目、扩展路径和可解析的目录链接。禁止重叠复制和递归跟随目录链接。按实际选项恢复快照，同一秒同大小也可区分。仅清理格式匹配的快照。

新增定向测试先复现了监控中的恢复入口未拦截嵌套路径。修复后 Release 构建零警告零错误，Core 363 + App 15 = 378 项通过。首个可运行包 `build/round-3-paths/GameCloudSync.exe`。从独立副本实际执行 `--minimized`，启动自动恢复、快照原文、监控再上传、保留 1 份和嵌套存档拦截均通过。

## 2. WebDAV 下载与断网恢复

4 个用例先复现了返回成功但字节不足、列目录后文件更换、短传输没有重试和覆盖旧文件的问题。现在逐文件流式写入唯一临时文件，核对 HTTP 与目录提供的文件长度。支持强 ETag 的服务器会收到条件下载请求。中途断网可重试，取消、长度错误或版本变化均不替换原文件。保留合法空文件和只支持弱 ETag 的服务兼容性。

Release 零警告零错误，Core 372 + App 15 = 387 项通过。产物 `build/round-3-transfer/GameCloudSync.exe`。服务器不提供长度或版本时，无法用缺失的属性判断内容是否完整。这一轮网络异常由模拟服务提供。

## 3. 手动回退后保护进度

用桌面命令复现了历史回退仍可被批量恢复覆盖，以及从快照撤销后启动时再次自动下载。现在从历史列表或快照回退时，替换前先在本机 `sync-state.json` 保存保护状态。回退失败撤销保护，写入失败不替换存档。成功后仅这款游戏等待人工选择。手动上传当前版本或从主窗口下载最新版本成功后恢复自动同步。旧版程序不识别这个状态。

Release 零警告零错误，Core 375 + App 18 = 393 项通过。产物 `build/round-3-rollback/GameCloudSync.exe`。真实程序入口验证本机第 1 章和云端第 9 章在重启时各自保留，另一款游戏仍自动恢复和上传。补充了 WebDAV 回退、更名、删除、磁盘写入失败、失败回滚、手动解除保护测试。

## 4. 恢复前复核内容

复现了下载进行时游戏改写同长度、同修改时间的槽位仍被替换。现在恢复前检查本机文件内容，并核对恢复前快照是否一致。单项下载、历史、快照、批量下载和启动冲突选择保留确认时的版本，复查本机与所选本地云盘副本，变化时中止。WebDAV 下载仍以服务端返回的版本信息为准。此检查会在恢复时增加磁盘读取量。常规状态判断仍使用文件时间，不会持续读取全部存档。

Release 零警告零错误，Core 376 + App 24 = 400 项通过。产物 `build/round-3-confirm/GameCloudSync.exe`。独立副本的 5 个入口检查通过。

## 5. 游戏配置的云端历史

修复同秒配置覆盖、未挂载 OneDrive 被重建为普通目录、同前缀私人文件被清理的问题。配置备份使用独立版本名，保留旧命名兼容。云端配置来源并行加载，空白或损坏的最新配置会显示较早可读版本和提示。预览按实际可导入游戏计数。网络或权限错误会显示原因，不会自动改用旧配置。

Release 零警告零错误，Core 387 + App 24 = 411 项通过。产物 `build/round-3-config/GameCloudSync.exe`。独立副本 5 项入口检查通过。覆盖 12 次连续写入保留 10 份、无关文件、云端路径校验、断开挂载、凭据不进入云端游戏列表和损坏回退。

## 6. 配置、凭据和导入失败回滚

导入先解析、验证批次中的路径、确认替换和服务器，再一次保存。全部跳过时不改默认值和密码。设置和云端合并仅在写入成功后更新界面。配置被占用时恢复原始加密凭据。旧版明文密码迁移失败会保留原文件并提示，不会继续覆盖配置。

Release 零警告零错误，Core 391 + App 28 = 419 项通过。产物 `build/round-3-import/GameCloudSync.exe`。通过文件占用、凭据写入失败、导入冲突、批次部分有效、迁移重试等测试。独立程序入口 6 项通过，新增的迁移检查使用虚构密码，确认主配置和备份都不再含该明文。配置与凭据是两个文件，无法保证两次写入之间突然断电也完成回滚。

## 7. 防止保留策略误删

定向测试复现了设备时钟偏差导致刚上传的备份被删，以及另一台电脑上传时误删对方版本。自动同步和监控上传会对照先前列表，新版本没有排在首位或出现并发变化时保留版本并提示人工核对，重启仍有效。WebDAV 发布成功但列表暂时看不到新版本时不清理。

Release 零警告零错误，Core 396 + App 28 = 424 项通过。产物 `build/round-3-retention/GameCloudSync.exe`。独立副本 6 项入口检查通过。

## 本地交付

最后一次程序改动为 `261b4c9`。远端 main 核对为 `ad427af`，与本地不同。保留原分发目录，最终包使用包含本记录和中英文 README 的提交构建。请使用 `build/round-3-delivery/` 下的 Windows x64 免安装包，先前按短提交号命名的候选包中程序属性仍指向较早的提交。

- `GameCloudSync.exe` 为自包含单文件，文件版本为 `2.4.0.0`，产品版本为 `2.4.0+` 加构建时的完整 Git 提交号。
- `GameCloudSync-win-x64.zip` 仅包含根目录下的 `GameCloudSync.exe`。发布原件、交付副本和解压副本的 SHA-256 必须一致。
- 构建后将完整提交号、版本、文件大小、散列和实际测试结果写入交付目录的 `verification.md` 和 `SHA256SUMS.txt`。这两个文件仅随本地构建保存，避免将构建自己的提交号写回源码。

回归基准为 Release 构建零警告零错误，Core 396 项、App 28 项，共 424 项，另有 3 项 Python 脚本测试。独立 EXE 和解压副本分别验证相同的 6 项行为，包括启动恢复、覆盖前快照、监控恢复与版本保留、嵌套路径拦截、回退保护和虚构旧密码迁移。

## 复验命令

在仓库根目录使用 PowerShell 7、.NET 9 SDK 和 Python 3。下面的命令在新目录复验，不覆盖交付包。运行入口验证前需要没有其他 GameCloudSync 实例，脚本会自行检查。每次新建独立目录，结束时仅停止本次副本，保留测试记录。

```powershell
dotnet build GameCloudSync.CSharp/GameCloudSync.sln -c Release
dotnet test GameCloudSync.CSharp/GameCloudSync.sln -c Release --no-build
python -B -m unittest discover -s scripts -p 'test_*.py'
$out = "build/recheck-$([guid]::NewGuid().ToString('N'))"
dotnet publish GameCloudSync.CSharp/src/GameCloudSync.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o "$out/publish"
$exe = "$out/publish/GameCloudSync.exe"
$zip = "$out/GameCloudSync-win-x64.zip"
if ((Get-Item $exe).VersionInfo.ProductVersion -cne "2.4.0+$(git rev-parse HEAD)") { throw '提交号不符' }
Compress-Archive -LiteralPath $exe -DestinationPath $zip -CompressionLevel NoCompression
Expand-Archive -LiteralPath $zip -DestinationPath "$out/extracted"
$copy = "$out/extracted/GameCloudSync.exe"
Get-FileHash -LiteralPath $exe,$copy,$zip -Algorithm SHA256
if ((Get-FileHash $exe).Hash -ne (Get-FileHash $copy).Hash) { throw '解压后散列不符' }
./scripts/test-portable.ps1 -Executable $exe
./scripts/test-portable.ps1 -Executable $copy
```

## 后续与验证范围

未连接真实云盘或 NAS，未使用用户存档。OneDrive 使用本地模拟目录，网络故障和并发响应使用模拟 WebDAV。实际入口验证使用托盘启动参数，窗口操作走桌面命令测试，没有逐个点击原生文件夹选择器、弹窗和托盘菜单。仍需真机双端长时间同步和不同 NAS 的兼容性验证。
