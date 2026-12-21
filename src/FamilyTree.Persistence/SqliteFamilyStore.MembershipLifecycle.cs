using Microsoft.Data.Sqlite;

namespace FamilyTree.Persistence;

public sealed partial class SqliteFamilyStore
{
    public void DeclineInvitation(Guid familyId, Guid inviteeId, Guid invitationId, DateTimeOffset now)
    {
        RequireIds(familyId, inviteeId, invitationId);
        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        if (Exec(con, tx, """
            UPDATE invitations SET state='Revoked'
            WHERE id=$id AND family_id=$f AND intended=$p AND state='Offered'
              AND expires_unix > $now;
            """, ("$id", invitationId.ToString("D")), ("$f", familyId.ToString("D")),
            ("$p", inviteeId.ToString("D")), ("$now", now.ToUnixTimeSeconds())) != 1)
            throw new UnauthorizedAccessException("Invitation cannot be declined.");
        Audit(con, tx, familyId, invitationId, inviteeId, "invitation-declined");
        tx.Commit();
    }

    public void DeclineMember(Guid familyId, Guid administratorId, Guid memberId)
    {
        RequireIds(familyId, administratorId, memberId);
        if (administratorId == memberId)
            throw new UnauthorizedAccessException("Self-decline denied.");
        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        RequireMember(con, tx, familyId, administratorId, administrator: true);
        if (ReadMembershipSuspension(con, tx, familyId, memberId) is not null)
            throw new UnauthorizedAccessException("Pending membership unavailable.");
        if (Exec(con, tx, """
            UPDATE memberships SET state='Left',administrator=0
            WHERE family_id=$f AND principal_id=$p AND state='Pending' AND administrator=0
            """, ("$f", familyId.ToString("D")), ("$p", memberId.ToString("D"))) != 1)
            throw new UnauthorizedAccessException("Pending membership unavailable.");
        RevokeOutstandingInvitations(con, tx, familyId, memberId);
        RevokePersonVisibility(con, tx, familyId, memberId);
        Audit(con, tx, familyId, memberId, administratorId, "member-declined");
        tx.Commit();
    }

    public void PauseMember(Guid familyId, Guid actorId, Guid memberId)
    {
        RequireIds(familyId, actorId, memberId);
        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        RequireMember(con, tx, familyId, actorId, administrator: actorId != memberId);
        var suspension = ReadMembershipSuspension(con, tx, familyId, memberId);
        var target = MemberState(con, tx, familyId, memberId);
        var administrator = actorId != memberId;
        if (target == "Active")
        {
            if (Exec(con, tx, """
                UPDATE memberships SET state='Pending' WHERE family_id=$f AND principal_id=$p
                  AND state='Active';
                """, ("$f", familyId.ToString("D")), ("$p", memberId.ToString("D"))) != 1)
                throw new UnauthorizedAccessException("Membership cannot be paused.");
        }
        else if (!administrator || target != "Pending" || suspension != false)
            throw new UnauthorizedAccessException("Membership cannot be paused.");

        Audit(con, tx, familyId, memberId, actorId, "member-paused");
        tx.Commit();
    }

    public void ResumeMember(Guid familyId, Guid memberId)
    {
        RequireIds(familyId, memberId);
        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        if (ReadMembershipSuspension(con, tx, familyId, memberId) != false ||
            Exec(con, tx, """
                UPDATE memberships SET state='Active' WHERE family_id=$f AND principal_id=$p
                  AND state='Pending';
                """, ("$f", familyId.ToString("D")), ("$p", memberId.ToString("D"))) != 1)
            throw new UnauthorizedAccessException("Membership cannot be resumed.");
        Audit(con, tx, familyId, memberId, memberId, "member-resumed");
        tx.Commit();
    }

    public void LeaveMember(Guid familyId, Guid memberId)
    {
        RequireIds(familyId, memberId);
        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        if (Scalar<long>(con, tx, """
            SELECT COUNT(*) FROM memberships WHERE family_id=$f AND principal_id=$p
              AND administrator=1 AND state IN ('Active','Pending');
            """, ("$f", familyId.ToString("D")), ("$p", memberId.ToString("D"))) != 0 &&
            Scalar<long>(con, tx, """
                SELECT COUNT(*) FROM memberships WHERE family_id=$f AND principal_id<>$p
                  AND administrator=1 AND state='Active';
                """, ("$f", familyId.ToString("D")), ("$p", memberId.ToString("D"))) == 0)
            throw new UnauthorizedAccessException("The last administrator cannot leave.");
        if (Exec(con, tx, """
            UPDATE memberships SET state='Left',administrator=0 WHERE family_id=$f
              AND principal_id=$p AND state IN ('Active','Pending');
            """, ("$f", familyId.ToString("D")), ("$p", memberId.ToString("D"))) != 1)
            throw new UnauthorizedAccessException("Membership cannot be left.");
        RevokeOutstandingInvitations(con, tx, familyId, memberId);
        RevokePersonVisibility(con, tx, familyId, memberId);
        Audit(con, tx, familyId, memberId, memberId, "member-left");
        tx.Commit();
    }

    private static bool? ReadMembershipSuspension(SqliteConnection con, SqliteTransaction tx,
        Guid familyId, Guid memberId)
    {
        // The existing Pending state is deliberately inactive. The latest
        // append-only membership decision distinguishes a pause without a
        // schema migration or allowing any reader to treat it as Active.
        using var cmd = Cmd(con, tx, """
            SELECT a.action,a.reviewer FROM audit a
            JOIN memberships m ON m.family_id=a.family_id AND m.principal_id=a.subject_id
            WHERE a.family_id=$f AND a.subject_id=$p AND m.state='Pending'
              AND a.action IN ('member-paused','member-approved','member-resumed',
                               'member-revoked','member-declined','member-left')
            ORDER BY a.seq DESC LIMIT 1;
            """, ("$f", familyId.ToString("D")), ("$p", memberId.ToString("D")));
        using var reader = cmd.ExecuteReader();
        return reader.Read() && reader.GetString(0) == "member-paused"
            ? reader.GetString(1) != memberId.ToString("D")
            : null;
    }

    private static string? MemberState(SqliteConnection con, SqliteTransaction tx,
        Guid familyId, Guid memberId) =>
        Scalar<string?>(con, tx, """
            SELECT state FROM memberships WHERE family_id=$f AND principal_id=$p;
            """, ("$f", familyId.ToString("D")), ("$p", memberId.ToString("D")));

    private static void RevokeOutstandingInvitations(SqliteConnection con, SqliteTransaction tx,
        Guid familyId, Guid memberId) =>
        Exec(con, tx, """
            UPDATE invitations SET state='Revoked' WHERE family_id=$f AND intended=$p
              AND state='Offered';
            """, ("$f", familyId.ToString("D")), ("$p", memberId.ToString("D")));

    private static void RevokePersonVisibility(SqliteConnection con, SqliteTransaction tx,
        Guid familyId, Guid memberId)
    {
        if (Scalar<long>(con, tx, """
            SELECT COUNT(*) FROM sqlite_master
            WHERE type='table' AND name='person_visibility';
            """) != 0)
            Exec(con, tx, """
                DELETE FROM person_visibility WHERE family_id=$f AND principal_id=$p;
                """, ("$f", familyId.ToString("D")), ("$p", memberId.ToString("D")));
    }
}
