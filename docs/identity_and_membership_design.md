# Identity and Membership Contract (Issue #9)

**Partial local foundations only; not production-ready.** The genealogy Person record is independent of the application User identity and family membership. A relative can remain documented without ever registering.

The local `VerifiedFamilyMembership` seam reads only a protected, verified OIDC
cookie, looks up the exact provider/issuer/subject in the durable principal
registry, and checks current SQLite membership. Registration alone grants no
membership. Invite acceptance, independent approval and revocation use the
store's transactions; a fresh invitation and approval are required to rejoin.
No private HTTP route is enabled by this seam itself. Opt-in loopback
composition can call it for invite, accept, decline, approve, pause, resume,
leave, revoke, and administrator promotion. Promotion requires a different
active administrator and an active non-administrator in the same family.
Self-promotion is denied. Promotion does not grant graph access.

For #10, an active-membership check is not a graph grant or a durable
authorization lease: every private operation must enforce current membership
and applicable persisted graph grants together with the data access, so that
revocation cannot race a previously cached check. Live Google and Microsoft
callbacks, an owner walkthrough of invite, independent approval, promotion,
profile claim, and revocation, plus security review and #90 acceptance, are
still required before issue #9 can be accepted.

The profile-claim store keeps claims in the existing family SQLite database. Proposals require
active claimant membership and explicit branch/person visibility. Inbox, audit
reads and decisions require active administrator membership and the reviewer's
own current branch/person visibility within the same transaction. Approval also
rechecks the claimant's membership and visibility; an independent reviewer may
reject a stale claim to release its reservation. Proposal/review/withdrawal events
are recorded in the existing audit table. The
`ProfileClaimService` binds the actor through the verified-cookie membership
bridge; it accepts no principal ID from callers.
The pending inbox returns at most 100 claims ordered by claim ID with an opaque
cursor bound to the family and reviewer. Every page rechecks active administrator
membership and current visibility, including the cursor anchor; a revoked or
unknown anchor is denied. A full page may lead to an empty final page. Concurrent
inserts before the cursor require restarting the listing.

This slice remains unaccepted as an integrated feature. Opt-in loopback routes
require the `person_visibility` schema in the same database, map forbidden and
unknown claims to the same empty 404, and preserve these transactional checks.
Live provider callbacks, an owner walkthrough, deployment and key review, and
independent security review remain outstanding. A green synthetic harness is
not acceptance of #9 or #90.

## Membership lifecycle and permitted transitions

Invitations and membership records are distinct objects. Invitation expiry or decline does not affect the underlying Person genealogy record.

| From | To | Trigger and required authorization |
|---|---|---|
| No membership | Invited | Family administrator creates a scoped, expiring invitation |
| Invited | PendingApproval | Invitee opts in, authenticates with an allowed OIDC identity, and accepts the membership terms |
| Invited | No membership | Invitee declines or invitation expires; retain only necessary invite audit data |
| PendingApproval | Active | Independent authorized family administrator approves requested scope |
| PendingApproval | No membership | Authorized administrator rejects, or applicant withdraws; preserve a safe audit record |
| Active | Paused | Member requests temporary pause, or administrator suspends access |
| Active | Left | Member voluntarily leaves, or an authorized administrator revokes membership |
| Paused | Active | Member requests resumption; allowed only when prior grants remain valid and no admin suspension is active, otherwise require new approval |
| Paused | Left | Member chooses to leave or administrator revokes membership |
| Left | PendingApproval | Former member presents a **fresh, valid, administrator-issued invitation** and submits a new application; no direct reapplication is permitted, and previous grants are not automatically restored |

**All access-losing transitions must invalidate effective permissions and cached authorization decisions immediately.** No token can authorize a revoked grant merely because its signature and expiration remain valid. An identity linked to multiple families or branches loses only the grants for the affected membership.

An active administrator may promote another active non-administrator in the same family. Self-promotion is denied. Promotion does not change membership state or restore graph grants.

Rejoining requires a fresh administrator-issued invitation followed by independent administrator approval; nobody can self-approve access or profile claims. The membership-request endpoint rejects requests that cannot prove a valid, unused invitation. A member's historical genealogy identity is preserved subject to data-rights processes.


## Authorization
OIDC identity + PKCE where applicable; API validates issuer, audience, expiry, signature and group membership. An authenticated login alone never grants record access. Use explicit tenant/family/branch grants; deny by default.

## Profile claim
A member can propose claiming an existing Person; claim remains pending until an independent authorized administrator verifies evidence. Self approval is forbidden. Audits record claim state transitions without storing uploaded evidence publicly.

## Proposed endpoints
- POST /api/v1/invitations/accept: accepts authenticated invite and requests membership.
- POST /api/v1/membership-requests: creates pending opt-in request.
- GET /api/v1/me/memberships: lists only caller's memberships.
- POST /api/v1/profile-claims: proposes a claim.
- POST /api/v1/admin/profile-claims/{id}/decisions: approved/rejected by authorized nonclaimant.
- POST /api/v1/me/memberships/{id}/leave: revoke access and invalidate sessions.
No endpoint above should be enabled before authentication and authorization are implemented.

## Key tests
U01–U06, U20, U33; expired invitation, duplicate claim, self approval, unauthenticated request, revoked membership, unauthorized cross-tenant claim, safe audit.
