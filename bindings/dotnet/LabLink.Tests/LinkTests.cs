using LabLink;
using Xunit;

namespace LabLink.Tests;

public class LinkTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private static (Session receiver, Session sender) Pair(Func<DateTimeOffset>? clock = null)
    {
        clock ??= () => Now;
        var r = Session.Receiver("recap", ["recap.metadata"], clock: clock);
        var s = Session.Sender(r.QrText, clock);
        Assert.Equal(("recap", "recap.metadata", Now.AddSeconds(300)), (s.App, string.Join(",", s.Kinds), s.Expires));
        Assert.Equal(r.ServiceUuid, s.ServiceUuid);
        r.Start();
        Assert.Equal(3, Session.Pump(r, s));
        Assert.IsType<Connected>(Assert.Single(r.Events()));
        Assert.IsType<Connected>(Assert.Single(s.Events()));
        Assert.Equal((LinkState.Open, LinkState.Open), (r.State, s.State));
        return (r, s);
    }

    [Fact]
    public void A_message_with_its_documentation_crosses_and_is_answered()
    {
        var (r, s) = Pair();
        s.SetPacketSize(23);
        var doc = new Document("recap.metadata") { Description = "Slide metadata scanned at the microscope.", SentBy = "LabelForge 0.3" }
            .Add("viral_strain", "KOS", "Virus strain the culture was infected with.")
            .Add("moi", 1, "Multiplicity of infection.")
            .Add("ratio", 0.5)
            .Add("organoid_age_days", 79L, "Age of the organoid when it was fixed,\nin days.")
            .Add("treatment", null)
            .Add("note", "a # in text: kept")
            .Add("looks_like_a_number", "007")
            .Add("fixed", true);
        s.Send(doc.Text());
        Assert.Contains("wait for the reply", Assert.Throws<LabLinkException>(() => s.Send("x")).Message);
        Session.Pump(r, s);
        var got = Document.Parse(Assert.IsType<MessageReceived>(Assert.Single(r.Events())).Text);
        Assert.Equal(("recap.metadata", "LabelForge 0.3", "Slide metadata scanned at the microscope."), (got.Kind, got.SentBy, got.Description));
        Assert.Equal(new object?[] { "KOS", 1L, 0.5, 79L, null, "a # in text: kept", "007", true }, got.Fields.Select(f => f.Value).ToArray());
        Assert.Equal("Virus strain the culture was infected with.", got.Docs["viral_strain"]);
        Assert.Equal("Age of the organoid when it was fixed, in days.", got.Docs["organoid_age_days"]);
        Assert.False(got.Docs.ContainsKey("note"));
        r.Reply(true, "applied to img07.tif");
        Session.Pump(r, s);
        Assert.Equal(new ReplyReceived(true, "applied to img07.tif"), Assert.Single(s.Events()));
        s.Close();
        Session.Pump(r, s);
        Assert.Equal(new Closed("done"), Assert.Single(r.Events()));
    }

    [Fact]
    public void Errors_are_said_plainly()
    {
        Assert.Contains("not a lablink QR code", Assert.Throws<LabLinkException>(() => Session.Sender("https://example.com")).Message);
        var t = Now;
        var r = Session.Receiver("recap", ["k"], 10, () => t);
        t = t.AddSeconds(10);
        Assert.Contains("expired", Assert.Throws<LabLinkException>(() => Session.Sender(r.QrText, () => t)).Message);
        Assert.Throws<LabLinkException>(() => Session.Receiver("re cap", ["k"]));
        var clock = Now;
        var (rr, ss) = Pair(() => clock);
        Assert.Throws<LabLinkException>(() => rr.Reply(true));
        clock = clock.AddSeconds(60);
        ss.Tick();
        Assert.Equal(new Closed("idle"), Assert.Single(ss.Events()));
        Assert.Throws<MessageException>(() => Document.Parse("kind: x\n"));
        Assert.Throws<MessageException>(() => Document.Parse("lablink: 1\nkind: x\nfields:\n  a: [1]\n"));
        Assert.Equal(1, Session.Version);
        Assert.NotEqual(Session.ToSenderCharacteristic, Session.ToReceiverCharacteristic);
    }

    [Fact]
    public void Text_that_looks_like_a_date_stays_text()
    {
        // unquoted in someone else's message: text; written here: quoted, so that any YAML reader agrees
        var read = Document.Parse("lablink: 1\nkind: x\nfields:\n  day: 2026-12-18\n  n: 3\n");
        Assert.Equal(new object?[] { "2026-12-18", 3L }, read.Fields.Select(f => f.Value).ToArray());
        Assert.Contains("  day: '2026-12-18'", read.Text());
        Assert.Equal(read.Fields.Select(f => f.Value), Document.Parse(read.Text()).Fields.Select(f => f.Value));
    }

    [Fact]
    public void The_shared_test_vector_is_reproduced()
    {
        // test-vectors/message.yaml: written by the Python wrapper; both wrappers must read it alike
        var path = Path.Combine(AppContext.BaseDirectory, "message.yaml");
        var doc = Document.Parse(File.ReadAllText(path));
        Assert.Equal("recap.metadata", doc.Kind);
        Assert.Equal(new object?[] { "KOS", 1L, 79L, null, "a # in text: kept" }, doc.Fields.Select(f => f.Value).ToArray());
        Assert.Equal("Multiplicity of infection.", doc.Docs["moi"]);
        Assert.Equal("Slide metadata scanned at the microscope.", doc.Description);
        Assert.Equal(doc.Fields.Select(f => f.Value), Document.Parse(doc.Text()).Fields.Select(f => f.Value));
    }

    /// <summary>A message built to kill the parser is refused like any other bad message.</summary>
    /// <remarks>
    /// Before YamlDotNet 18.1.2, GetHashCode on a sequence or mapping node recursed without end
    /// (CVE-2026-142212). An anchored sequence that aliases itself, used as a mapping key, overflows
    /// the stack when anything hashes it -- and Parse hashes the root's keys on its very first lookup.
    /// A StackOverflowException cannot be caught in .NET, so the catch in Parse would not have run:
    /// the process would have died. Every message on the link goes through this parser, so the text
    /// is whatever the other end sends.
    /// </remarks>
    [Fact]
    public void A_message_built_to_kill_the_parser_is_only_refused()
    {
        var bomb = "&a [ *a ]: 1";
        var e = Assert.Throws<MessageException>(() => Document.Parse(bomb));
        Assert.Contains("lablink", e.Message);

        // The same shape inside a message that is otherwise well formed. There is no reason to refuse
        // this one -- a key the message has no use for is simply a key it has no use for -- and that
        // it comes back at all is the point: hashing its keys used to be what killed the process.
        var inside = "lablink: 1\nkind: recap.metadata\nvalues:\n  &b [ *b ]: 1\n";
        Assert.Equal("recap.metadata", Document.Parse(inside).Kind);
    }
}
