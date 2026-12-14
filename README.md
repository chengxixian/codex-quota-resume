# Codex 额度续跑

[![License: MIT](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)

一个小巧的 Windows 工具：**Codex 用量重置后，在设定时间自动续跑原来的会话**。单文件 EXE，不需要安装运行时，也不会上传或收集任何数据。

![界面截图](screenshot.png)

## 功能

- 在“额度重置时间 + 延迟分钟数”到点后，用官方 Codex CLI 的 `exec resume` 继续**原会话**，而不是新开对话。
- 可修改日期时间、延迟分钟数、任务来源、提示词、工作目录和 `codex.exe` 路径，以后改时间不用重新编译。
- 关闭窗口缩到系统托盘继续计时；单实例；支持阻止空闲睡眠、睡眠唤醒后补跑一次。
- 到期时若原会话被 Codex 桌面应用占用，会先请求关闭 Codex 并确认会话写锁释放，再启动续跑；若 Codex 只是缩到托盘仍占锁，会结束本机的 Codex 桌面相关进程。
- 写入本地运行记录，保存退出码、成功/失败状态与耗时；同一计划不会重复发送，失败也不会自动无限重试。

## 下载

从 [Releases](https://github.com/chengxixian/codex-quota-resume/releases/latest) 下载最新的 `CodexQuotaResume.exe`，双击即可运行。

要求：Windows 10/11 x64；已安装并登录 Codex 桌面应用或 Codex CLI（需要支持 `codex exec resume` 和 `--skip-git-repo-check` 的版本）。

## 快速开始

1. 打开 `CodexQuotaResume.exe`。首次运行不会自动排程，状态是“已暂停”。
2. 在“最近任务”里选一个 Codex 会话，或直接粘贴会话 UUID。最近任务来自 `%USERPROFILE%\.codex\session_index.jsonl`；Codex 更新路径后可用“选择…”重新指定程序。
3. 选择该任务的**工作目录**，确认“Codex 程序”和“续跑提示词”。
4. 填真实的**额度重置时间**和**重置后延迟**（例如重置 `02:50`、延迟 `1` 分钟 → 预计 `02:51:00` 续跑），点击 **保存并启用**。
5. 保持软件运行（可收进托盘）。到点后的输出会出现在“运行记录”里。

> 软件不能知道你的额度什么时候重置：重置时间请按 Codex 界面上的提示填写。它不会绕过额度，只负责在指定时间调用 Codex CLI。

## 到点后发生了什么

计划到达时，程序执行：

```text
codex.exe exec resume --skip-git-repo-check [--dangerously-bypass-approvals-and-sandbox] <会话 UUID> "<提示词>"
```

- `exec resume` 继续同一个会话历史和上下文。
- 原会话可能被 Codex 桌面应用持有一个会话写锁。程序会检测 `%USERPROFILE%\.codex\thread-writer-locks\<UUID>.lock`：如果被占用且勾选了“到点时自动关闭正在占用会话的 Codex 桌面应用”，先请求关闭 Codex 窗口；若等几秒仍占锁，则结束 Codex 桌面相关进程，再启动 CLI。
- 勾选“完全访问”时加上 `--dangerously-bypass-approvals-and-sandbox`，以无审批、无沙盒的方式运行，适合要改代码/文件的自动化任务。**这会允许模型无审批执行命令和修改文件**；不需要时请取消勾选，让 Codex 使用默认的只读权限。
- 续跑在后台进行，不保证弹出 Codex 桌面窗口；结束后可自行打开 Codex 查看同一会话的新进展。

### 自动关闭 Codex 的注意事项

- 会关闭所有 Codex 桌面窗口，不只是目标会话；**未发送的草稿不会保留**。
- 不想自动关闭，请取消勾选“到点自动关闭…”，并在续跑前完全退出 Codex（包括托盘进程）。
- 如果目标会话被另一个 CLI 占用，或 Codex 更新后锁机制变化，程序会记录失败并停止本次计划；请在日志里确认原因，释放占用后点“立即续跑”。

## 以后改时间

1. 再次双击 EXE（不会开第二个实例，而是调出已有窗口），或在托盘点图标。
2. 修改“额度重置时间”和“重置后延迟”。左下的“预计自动续跑”只是实时预览；看到“有未保存的修改”说明还没生效。
3. 点击 **保存并启用**。新的时间会写入配置并重新倒计时。
4. 如果新时间已经过去，保存会被拒绝，避免误触发现场续跑；请改到未来，或使用“立即续跑”。

其他行为：

- **暂停 / 启用**：暂停或恢复已保存计划；启用已过点且未执行的计划前会二次确认。
- **立即续跑**：马上向已保存的会话发送一次提示词。有未保存修改时仍使用已保存设置；到期前的立即续跑不会取消原定计划。请只在确实要现在运行时确认。
- **关闭窗口（X）**：缩到系统托盘，计时继续；左下“退出程序”才真正退出。续跑进程运行时不能退出。
- **睡眠 / 重启**：等待期间可阻止空闲睡眠，但合盖或手动睡眠仍可能暂停；唤醒后未到点会继续倒计时，过点且尚未触发会补跑一次。重启后不会自动启动软件，需要重新打开；只要配置仍为“已启用”且该计划没有触发过，过点打开会补跑。
- 修改提示词、工作目录、Codex 程序、两个勾选项不会改变计划键；对已执行的同一时间点保存不会自动再发。要重排请改重置时间；要重试请点“立即续跑”。

## 配置、状态与日志

默认放在 EXE 同目录的 `data` 文件夹：

```text
data/config.json    # 界面设置
data/state.json     # 是否已触发、上次结果/退出码
data/logs/          # 运行日志，续跑输出在 resume-YYYYMMDD.log
```

- 如果 EXE 所在目录不可写，会自动改用 `%LOCALAPPDATA%\CodexQuotaResume`。
- 可用 `--data-dir "D:\some-dir"` 启动一个隔离实例做测试，不会影响正式配置。
- 配置文件可能包含本机的会话 ID、目录和提示词；**不要把自己的 `data` 目录提交到公开仓库**（`.gitignore` 已排除）。

## 常见问题

**提示“目标会话正被 Codex 桌面应用占用” / 日志里有 `active writer`？**
加 Codex 的占用锁还没有释放。勾选自动关闭选项后重试，或完全退出 Codex（托盘也要退出），再点“立即续跑”。

**“最近任务”是空的？**
最近任务列表读取 `%USERPROFILE%\.codex\session_index.jsonl`。没有记录时直接粘贴完整会话 UUID；也可以先打开过一次 Codex 会话让它写入索引。

**找不到 Codex 程序？**
在“Codex 程序”旁点“选择…”，指向安装里的 `codex.exe`。也可以设置环境变量 `CODEX_EXE` 后重启软件作为默认值。

**到点没有运行？**
确认界面状态为“已排程 · 等待中”，电脑没有休眠/关机，且软件还在托盘。看“打开日志文件夹”里的日志；如果上次计划失败，修正后点“立即续跑”。

**Windows SmartScreen 提示未知发布者？**
单文件 EXE 没有商业代码签名证书。可以选择“更多信息 → 仍要运行”，或按下面的步骤从源码自行编译。

## 从源码构建

需要 Windows 自带的 .NET Framework 4.x C# 编译器（`csc.exe`，在 `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\`），不需要安装 .NET SDK 或任何第三方包。

```powershell
# 在项目根目录，或在已解压的位置
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\test-harness.ps1
```

`build.ps1` 产出 `CodexQuotaResume.exe`，`test-harness.ps1` 用假 `codex.exe` 在隔离目录里验证，不会消耗真实额度，也不会碰 `data` 配置目录。当前测试共 27 项断言；错误排查可看 `test-artifacts\test-report.txt`。

### 目录结构

```text
CodexQuotaResume.cs   主程序（WinForms，C# 5 / .NET Framework 4.x）
build.ps1             单文件构建脚本
make-icon.ps1         生成 app.ico
app.manifest          DPI 兼容与权限清单（asInvoker）
mock-codex.cs        假 CLI：记录参数与工作目录
test-harness.ps1     隔离端到端测试
screenshot.png       界面示例
LICENSE              MIT
```

## 隐私与限制

- 本工具不是 OpenAI 官方产品。问题请在本仓库提出，不要向 OpenAI 报告为本工具的问题。
- 程序自身不联网、不收集遥测；所有配置、日志都在本地。续跑步骤会运行 Codex CLI，联网和账号行为由 Codex 决定。
- 定时只在软件运行时生效；本地时间按系统时区计算。休眠/重启后的补跑取决于软件是否仍在运行以及配置是否未触发。
- 使用“完全访问”模式或未经确认的提示词时，请自行确认任务会话和目录；不要让不信任的提示词操作重要文件。
- 依赖 Codex CLI 的会话锁和 `exec resume` 行为；若 Codex 未来改接口，程序会记录失败，不会绕过限制。

## License

[MIT](LICENSE)
