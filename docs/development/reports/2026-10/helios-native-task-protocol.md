# Helios native task protocol qualification — 2026-10-26

Verdict: **Success** for the protocol gap exposed by the demo-polish browser tests.

Helios polls `/api/helios/author/local/pairing-status`, but the server had no such
endpoint. Authenticated MCP calls succeeded while the UI permanently said the
client was disconnected. The endpoint now projects last-seen activity only to
the pairing's owner, behind the existing local/session/install and CSRF checks.
Only authorized native MCP traffic marks a pairing seen; browser polling and
pairing creation do not fabricate connectivity. Revoked/expired/foreign tokens
expose no presence timestamp.

`task_context` now preserves the current task, whether it originates in Helios or
native chat, project identities, engineering requirements, time budget and
application/review policy already sent by Helios. The server validates mode and
budget and enforces the latter within its existing cancellation lifetime. The
compiler-backed browser candidate still owns edits, builds and final application.

Pairings retain Completed/Cancelled/Failed after the candidate is released, so a
native agent's next call receives an actionable terminal status rather than a
context-free no-active-task error. Rejected simultaneous starts now close their
unused candidate lifetime. No inference provider, protocol framework or global
state machine was added.

Evidence:

- Full `Leviathan.Server.Tests` Release suite: **81 passed**.
- Added tests cover owner-bound presence/revocation, native-chat task context and
  cancellation outcome before candidate release; existing build-before-finish
  and in-flight cancellation tests remain green.
- Paired Helios real-browser author suite: **6 passed**. Claude Code, Claude
  Desktop (actual stdio bridge process) and Antigravity each connect, edit,
  build, checkpoint, cancel, report cancellation, start a native-chat task and
  revoke the token. Codex fixture and failed/held process cleanup also pass.
- These are offline protocol/transaction tests. Real vendor authentication and
  subscription inference are explicitly not claimed.

Evidence logs: ignored `artifacts/local/demo-polish/server-tests.log` here and
`artifacts/local/demo-polish-author-qualified.log` in HeliosCAD. Browser-owned test
hosts exit at suite teardown. No service or startup hook was installed.
