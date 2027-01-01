# Ordered desktop actions

`seat_sequence` accepts one observed `windowId` and 1–64 ordered steps in a background region. It validates the entire request before input. Individual input operations take ordinary turns; a wait or a series of drags does not reserve the physical pointer. Exclusive and foreground modes do not provide this tool's region targeting guarantees.

Example: change a setting only when needed, then wait for the application and submit.

```json
{
  "windowId": "w_from_seat_windows",
  "steps": [
    {"op":"element","target":{"automationId":"Preview"},"action":"toggle","skipIf":"on"},
    {"op":"element","target":{"automationId":"Name"},"action":"set_value","value":"Draft","skipIf":"equal"},
    {"op":"wait","automationId":"Apply","state":"enabled","waitMs":3000},
    {"op":"element","target":{"automationId":"Apply"},"action":"invoke"}
  ]
}
```

Also supported: `click` with both coordinates, `key`, `type`, and `drag` (endpoints or 2–128 path points). Coordinates are full-resolution pixels relative to the region, even after a screenshot is resized. Each drag lifts the button. Element steps resolve one exact accessible selector in a fresh observation. An ambiguous selector stops the batch. Range values use the provider's numeric scale; `range.displayText` carries the provider's visible text when available.

Use a final `{"op":"wait_closed","waitMs":3000}` to verify that the original window closed, e.g. after submitting a file dialog. Closure does not by itself verify the file contents. Start a new sequence with a newly observed ID when intentionally switching windows.

Read each zero-based receipt: `acknowledged` means the action was dispatched, `verified` means a wait condition matched, and `skipped` means the requested state was already observed. Failures carry `progress.stoppedAt`, receipts for the entire request, and, when available, `candidateWindows` from this region only. A `not_started` step sent no mutation; `outcome_unknown` requires observation before retry. Do not automatically replay the batch. If the transport itself disconnects and no receipt arrives, inspect the application before resuming.

Windows list entries have a role and, if its Win32 owner is also in the returned set, an `ownerWindowId`. Recovery candidates are scoped to the original launch and lease. If that association cannot be established, enumerate and observe again; the server never selects a replacement by title. References in active use renew their idle lifetime, but a closed window or new lease still invalidates the old target.

If an element step matches several controls, it stops before sending input. Read `progress.steps[stoppedAt].selectorIssue`: it contains the total number of matches and up to six candidates, with controls offering the requested action shown first. A candidate's `suggestedTarget` is an exact selector verified to be unique across **all** matches in the observation. For example, a file-name field and an address bar may both have ID `1001`; use the file-name candidate's `{"automationId":"1001","role":"Edit"}` if that is the intended field. Resume at the stopped step. If the available fields cannot distinguish a candidate, there is no suggested target. `no_match` means there were no matches.

When a submit loses keyboard focus before its acknowledgement, a requested final `wait_closed` can still succeed. The top-level summary says what was verified (window closure) and what to check (the application result). `completed: true` describes execution of the steps. If an action has an uncertain outcome, `review.actionStep` identifies it and `review.nextAction` is `verify_application_result_before_retry`. If the next step checks closure, `review.closureStep` and `review.windowClosure` report that evidence separately. For a stopped sequence, read `progress.review`. The original per-step receipts are preserved; the input is never sent twice.
