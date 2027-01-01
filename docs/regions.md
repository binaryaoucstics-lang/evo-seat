# EVO Seat 0.6.0

## Background work

Start a separate MCP client for each task. Call `seat_status`, then `seat_lease({action:"acquire"})` in Codex. The first client can explicitly select `mode:"layered",layerCount:45` for a fixed group. Other clients join without a count. An automatic layout grows through 2, 4, 12, 16, 24, 32, 40 and 45 regions. Each is 1600 × 900 at 100%. One Windows child session hosts all regions. The 45-region canvas is 8000 × 8100. Files, network, applications and the Windows account are shared.

Inspect `seat_capabilities`. Use `seat_run`, `seat_windows` and `seat_observe` for owned applications. Observe again after any layout expansion. Prefer concurrent `set_value` and `set_values` for supported fields. Check the actual value after writing. Focus, mouse and keyboard use short exclusive turns. Exclusive desktop features require the other background leases to finish. Use `seat_lease({action:"release"})` to close only your own region.

## Windows touch

Use `seat_touch` for a complete gesture inside an owned, visible, touch-aware window. Use the actual ID from `seat_windows`. Coordinates are in original local pixels.

```json
{
  "windowId":"w_...",
  "contacts":[
    {"points":[{"x":350,"y":420},{"x":650,"y":420}]},
    {"points":[{"x":1250,"y":420},{"x":950,"y":420}]}
  ],
  "durationMs":625
}
```

Use 1–5 fingers per gesture and 1–128 points per finger. An isolated point is a tap or hold. Multiple points form a path. Duration is approximate (40–5000 ms). Each finger is released by the same call. All samples must stay inside your exact target. Up to 90 contacts can be active at once. Additional independent gestures wait for capacity.

To press on the same frame, concurrent participants may add an identical `sync` object with a fresh random 32-hex `id` and `participants` from 2 to 45. Each lease submits once. The group must assemble within 3 seconds. An incomplete or oversized group is rejected before contact. Windows may coalesce movement. Inspect the receiving app and never automatically replay uncertain input.

## Administrator approval

The ordinary desktop stays at normal privilege. An explicit background lease is required for `seat_admin`. Never operate approval UI on the user's behalf. Request one read-only identity check with the following arguments.

```json
{"action":"request","scope":"once","reason":"Verify elevation and desktop identity","steps":[{"kind":"verify"}]}
```

Choose `scope:"task"` for a fixed, ordered list of 1–8 operations, each allowed once. The only kinds are `verify`, `program` (an installed, signed EXE under Program Files without arguments) and `install` (a signed local MSI installed quietly with restart suppressed). Both file operations require an absolute `path`. The user reviews the exact files, publishers and hashes. Signature verification requires a usable local trust decision. A trusted signature does not establish that a program is safe. Installations can affect the whole computer. Cancellation cannot undo existing changes and Windows Installer may continue. Exit code 3010 means restart required. Elevated windows may require manual interaction via the monitor because normal input stays subject to Windows integrity rules.

Each request automatically displays a single review window. The user can select **允许一次** for one operation, **允许本任务** for one task or **拒绝** to decline. Closing the window declines. Windows may then request UAC approval. View progress or revoke via **管理员授权…** in the system tray.

Query `action:"status"` using the same lease and returned `requestId`. When approved, use `action:"run"` with that ID and the one-based `step` from `nextStep`. A queued action still requires checking the resulting receipt. A completed plan may remain in `holding` while managed applications run. Save work and call `finish`. Use `cancel` or revoke in the tray to stop remaining operations. Pending review expires after 120 seconds. Approved tasks last up to ten minutes and end earlier on lease loss, disconnect or loss of verified ownership. Renew before long idle periods. There is no permanent grant or general elevated shell.

[简体中文说明](regions.zh-CN.md)
