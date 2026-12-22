using System.Runtime.CompilerServices;
using FamilyTree.Domain;
internal static class GratitudePrivacyAssertions
{
    [ModuleInitializer]
    internal static void Run()
    {
        var message = new Gratitude(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "fictional");
        Check(message.Visibility == Visibility.PersonAndRecipient, "private default");
        Check(!GratitudePrivacyGate.CanRead(message, false,false,false,true,true,true,true,revoked: false),
              "branch member cannot see recipient-private text");
        Check(GratitudePrivacyGate.CanRead(message, false,true,false,false,false,false,false,revoked: false),
              "recipient can read");
        var shared = message with { Visibility = Visibility.BranchMembers };
        Check(!GratitudePrivacyGate.CanRead(shared,false,false,false,true,true,false,true,revoked: false),
              "both sides must consent");
        Check(!GratitudePrivacyGate.CanRead(shared,false,false,false,true,true,true,false,revoked: false),
              "moderation required");
        Check(GratitudePrivacyGate.CanRead(shared,false,false,false,true,true,true,true,revoked: false),
              "consent and moderation permit branch view");
        Check(!GratitudePrivacyGate.CanRead(shared,false,false,false,false,true,true,true,revoked: false),
              "branch authorization is required even without revocation");
        Check(!GratitudePrivacyGate.CanRead(shared,false,false,false,true,true,true,true,revoked: true),
              "revoked broader gratitude cannot be read by branch members");
        Check(GratitudePrivacyGate.CanRead(shared,true,false,false,false,false,false,false,revoked: true) &&
              GratitudePrivacyGate.CanRead(shared,false,true,false,false,false,false,false,revoked: true),
              "revoking broader display does not revoke sender or recipient private access");
        Check(GratitudePrivacyGate.CanRead(message,false,true,false,false,false,false,false,revoked: true),
              "recipient remains able to read private gratitude after broader revocation");
        Check(!GratitudePrivacyGate.CanPublishMedia(true,true,true,true,true,false,true),
              "minor media needs guardian consent");
        Check(!GratitudePrivacyGate.CanPublishMedia(true,true,false,true,false,false,true),
              "no media without moderation");
        Check(!GratitudePrivacyGate.CanPublishMedia(true,true,true,true,false,false,false),
              "media requires a clean trusted scan");
        Console.WriteLine("PASS gratitude and media privacy consent checks");
    }
    static void Check(bool value, string reason) { if (!value) throw new Exception(reason); }
}