# Collaboration safety gates (#14)

## Isolated domain behavior

- `MemberContribution` accepts life events, stories, and opaque photo asset
  references; it defaults to recipient-private and pending review. The trusted
  submitter can read their own private text. An independent moderator in the
  same family can preview pending narrative for moderation; self-review,
  cross-family review, unprivileged review, and preview after a final decision
  are denied. Photo publication also requires a caller-supplied clean scan
  flag. The narrative is not a public serializable property. No photo bytes
  are accepted or scanned in this contract.
- `GratitudePrivacyGate` defaults gratitude to sender/recipient-private.
  Broader branch display requires both consents and independent moderation.
  Revoking broader access denies branch-member reads but leaves sender and
  recipient private access intact. Repeating consent after an approved
  broader display does not withdraw that display or erase the moderator.
  A caller must supply revocation state from trusted server-side workflow
  state explicitly; there is no default.
- Sourced photos stay hidden from branch viewers until a trusted scanner who
  is not the contributor records `MediaScanVerdict.Clean`. A rejected or
  missing verdict fails closed. Stories and life events do not use that gate.
  The verdict is stored inside the encrypted payload, not as a new table
  column, and the workflow does not accept or inspect bytes. Moderator
  preview is limited to pending review; a decided contribution follows the
  same consent and scan gates as any other viewer.
- An abuse rejection blocks that member from submitting more feedback in the
  same family until the policy block expires. The block is derived from the
  existing feedback row and does not add a table.
- In-app feedback exposes `FeedbackReceipt` with receipt id, topic, severity,
  and status only. Private prose and member identifiers stay off that receipt
  and off public escalation drafts.
- `PrivateFeedback` is local intake/triage: it prepares canned public drafts
  from a fixed topic vocabulary only, after independent moderation and explicit
  submitter consent. It never submits a GitHub issue or includes private prose,
  member identifiers, contacts, or attachments.

These isolated contracts do not enable uploads, media serving, live feedback
escalation, or authenticated API/UI wiring. `SourcedContribution`,
`GratitudeWorkflowEntry`, and the collaboration persistence workflow are
separate feature surfaces; they are not activated by this isolated contract
work. The corresponding domain assertions use fictional records only.

## Remaining owner and integration gates

- M02 private-family MVP acceptance (`#90`) and verified branch/media
  authorization (`#10`) must precede live API/UI wiring or media storage.
- Independent privacy review must cover live media consent/authorization,
  gratitude revocation, and sanitized public feedback escalation.
- Accessible gesture/E2E tests and abuse controls are separate product
  acceptance gates; isolated domain assertions do not claim to satisfy them.
- No real family data, live media, or public GitHub feedback submissions are
  enabled; product version remains `0.1.0`.
