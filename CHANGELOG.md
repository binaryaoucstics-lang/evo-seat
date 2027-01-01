# EVO Seat 更新日志 · Changelog

## [v0.6.0](https://github.com/binaryaoucstics-lang/evo-seat/releases/tag/v0.6.0) · 2027-01-02

### 简体中文

从 v0.5.0 升级后，后台分区上限从 12 路提高到 **45 路**。每路固定 **1600 × 900**，支持 Windows 多点触控和按需管理员授权。

**并发与输入**

- 省略 `layerCount` 时，布局按 2、4、12、16、24、32、40、45 路增长。固定 45 路时使用 5 列 × 9 行的 8000 × 8100 画布。每路需要独立的 MCP 客户端和租约。
- 新增 `seat_touch`。每个手势支持 1 至 5 指，每指最多 128 个点，总计最多 90 个同时触点。多个分区可用 `sync` 同帧按下。同步组超过容量或 3 秒内没有到齐时，整组不发送输入。
- 截图、控件读取、独立字段写入和触控可以重叠。传统键鼠仍共享 Windows 焦点，需要轮流操作。所有分区共享同一后台会话、账户和文件，分区数不会增加上层 Agent 的配额。
- 扩容时保留分区位置，并尝试恢复原窗口位置。旧观察引用会失效，操作前请重新观察。

**授权与操作回执**

- 新增 `seat_admin`。申请会自动弹出完整清单，用户可以直接允许一次、允许本任务或拒绝。普通分区保留普通权限，Windows 仍可能要求 UAC 确认。
- `once` 只允许一步，`task` 允许顺序执行 1 至 8 个预先列明的步骤，每步一次。支持只读核验、启动已安装的签名 EXE 和安装签名 MSI。授权最长 10 分钟，释放分区时提前结束，也可以从系统托盘撤销。已生效的安装不会自动回滚。
- 新增 `seat_sequence`，可对一个已核对的窗口执行最多 64 步。逐步回执、选择器冲突提示和关闭窗口的核验结果，方便中断后判断下一步，避免重复提交。控件操作还可用 `observeAfter` 获取操作后的快照。

**验证与升级**

Windows 专用测试窗口实测 45 路双指同时移动。另一次分流测试中，15 路持续滑动期间，另 15 路写完 30 个字段，其余 15 路完成截图。实际管理员验收仅使用只读核验。应用需要支持对应的触控或控件接口，实际吞吐量取决于设备和应用。

下载 `evo-seat-windows-x64.zip` 和 `SHA256SUMS`，校验后解压到新目录。按安装指南执行 `npm ci --ignore-scripts`。等旧任务结束后退出旧版后台，更新 MCP 入口并重新连接。保留旧目录即可切回旧版。

[安装与升级](docs/codex.zh-CN.md) · [分区、触控与授权](docs/regions.zh-CN.md) · [操作序列](docs/sequences.md)

### English

**Background regions and Windows input**

- The background limit rises from 12 to **45 regions**, each at **1600 × 900**. Automatic layouts grow through 2, 4, 12, 16, 24, 32, 40 and 45 regions. A full grid occupies 8000 × 8100 pixels in one Windows child session. Each task needs an independent MCP client and lease.
- `seat_touch` supports 1–5 fingers per gesture, 128 points per finger and 90 simultaneous contacts across regions. Use `sync` to start on the same frame. Oversized groups and groups that fail to assemble within three seconds send no input.
- Touch, independent field writes, observation and capture can overlap. Traditional mouse and keyboard input takes turns. All regions share the Windows account and files. The host agent limit is separate.
- Layout growth preserves region positions and attempts to restore window placement. Observe again before acting on a resized desktop.

**Consent and action receipts**

- `seat_admin` opens a review window automatically. The user can approve one step with `once`, approve a fixed list of 1–8 ordered steps with `task`, or decline. Windows may still show UAC. Other regions keep normal privileges.
- Supported steps verify elevation, launch a signed installed EXE without arguments, or install a signed local MSI. Each step runs once. Consent expires after ten minutes at most, ends on lease release and can be revoked in the tray. Revocation cannot undo completed changes.
- `seat_sequence` supports up to 64 actions on one verified window. Per-step receipts, ambiguous selector diagnostics and separate closure checks help clients resume after an interruption. Request `observeAfter` on supported control actions for a fresh snapshot.

**Validation and upgrade**

Windows test apps received simultaneous two-finger gestures across 45 regions. In a separate mixed run, 15 regions wrote 30 fields and 15 captured screenshots while 15 gestures were active. Live administrator validation used only the read-only identity check. Actual throughput depends on the hardware and target applications.

Verify the Windows x64 ZIP against `SHA256SUMS`, extract into a new directory and run `npm ci --ignore-scripts`. Let existing tasks finish, quit the previous background seat, update the MCP entry and reconnect. Keep the old directory for rollback.

[Install or upgrade](docs/codex.md) · [Regions, touch and consent](docs/regions.md) · [Sequences](docs/sequences.md) · [Compare with v0.5.0](https://github.com/binaryaoucstics-lang/evo-seat/compare/v0.5.0...v0.6.0)
