using System.Text;

namespace LabLink;

/// <summary>The core refused: not a lablink QR code, an expired session, a message out of turn or too large.</summary>
public sealed class LabLinkException(string message) : Exception(message);

/// <summary>What a session reports.</summary>
public abstract record LinkEvent;
/// <summary>Both sides proved they hold the key from the QR code: messages can flow.</summary>
public sealed record Connected : LinkEvent;
/// <summary>Receiver: a message arrived (its YAML text). Answer it with <see cref="Session.Reply"/>.</summary>
public sealed record MessageReceived(string Text) : LinkEvent;
/// <summary>Sender: the receiver's answer to the message sent before.</summary>
public sealed record ReplyReceived(bool Accepted, string Note) : LinkEvent;
/// <summary>The session is over. Reason: done, expired, idle, bad proof, protocol error.</summary>
public sealed record Closed(string Reason) : LinkEvent;

public enum LinkState { Waiting, Open, Closed }

/// <summary>One session, for either side. It does no input or output: give it the packets that
/// arrived (<see cref="Feed"/>) and send the packets it has waiting (<see cref="Outputs"/>);
/// <see cref="Events"/> says what happened. Use it from one thread at a time.</summary>
public sealed class Session : IDisposable
{
    private const int ErrCap = 256;
    private static readonly string[] Reasons = ["done", "expired", "idle", "bad proof", "protocol error"];
    private IntPtr _h;
    private readonly Func<DateTimeOffset> _clock;

    private Session(IntPtr h, Func<DateTimeOffset>? clock)
    {
        _h = h;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    private static byte[] Z(string s) => Encoding.UTF8.GetBytes(s + "\0");
    private static string Err(byte[] err) => Encoding.UTF8.GetString(err, 0, Math.Max(Array.IndexOf(err, (byte)0), 0));
    private ulong Now => (ulong)_clock().ToUnixTimeSeconds();
    private IntPtr H => _h != IntPtr.Zero ? _h : throw new ObjectDisposedException(nameof(Session));

    /// <summary>The protocol version of the core library (1).</summary>
    public static int Version => (int)Native.lablink_version();

    /// <summary>The characteristic the receiver writes to (receiver to sender).</summary>
    public static Guid ToSenderCharacteristic => Uuid(0);
    /// <summary>The characteristic the sender notifies on (sender to receiver).</summary>
    public static Guid ToReceiverCharacteristic => Uuid(1);

    private static Guid Uuid(int which)
    {
        var b = new byte[16];
        Native.lablink_characteristic(which, b);
        return new Guid(b, bigEndian: true);
    }

    /// <summary>The desktop side: a new session that accepts these message kinds, valid for
    /// ttlSeconds (0: five minutes; at most thirty). Show <see cref="QrText"/> as a QR code.</summary>
    public static Session Receiver(string app, IEnumerable<string> kinds, uint ttlSeconds = 0, Func<DateTimeOffset>? clock = null)
    {
        var now = (ulong)(clock ?? (() => DateTimeOffset.UtcNow))().ToUnixTimeSeconds();
        var err = new byte[ErrCap];
        var h = Native.lablink_receiver_new(Z(app), Z(string.Join(",", kinds)), ttlSeconds, now, err, ErrCap);
        return h != IntPtr.Zero ? new Session(h, clock) : throw new LabLinkException(Err(err));
    }

    /// <summary>The phone side: the session a scanned QR text describes. Throws if the text is not
    /// a lablink code or its session has expired.</summary>
    public static Session Sender(string qrText, Func<DateTimeOffset>? clock = null)
    {
        var now = (ulong)(clock ?? (() => DateTimeOffset.UtcNow))().ToUnixTimeSeconds();
        var err = new byte[ErrCap];
        var h = Native.lablink_sender_new(Z(qrText), now, err, ErrCap);
        return h != IntPtr.Zero ? new Session(h, clock) : throw new LabLinkException(Err(err));
    }

    private string Text(int what)
    {
        var buf = new byte[512];
        var n = Native.lablink_text(H, what, buf, (nuint)buf.Length);
        return Encoding.UTF8.GetString(buf, 0, Math.Max(n, 0));
    }

    public string QrText => Text(0);
    /// <summary>The receiving application's name, as its QR code says.</summary>
    public string App => Text(1);
    /// <summary>The message kinds the receiver accepts.</summary>
    public IReadOnlyList<string> Kinds => Text(2).Split(',', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The BLE service the sender advertises and the receiver looks for.</summary>
    public Guid ServiceUuid
    {
        get
        {
            var b = new byte[16];
            Native.lablink_service_uuid(H, b);
            return new Guid(b, bigEndian: true);
        }
    }

    public DateTimeOffset Expires => DateTimeOffset.FromUnixTimeSeconds((long)Native.lablink_expires(H));
    public LinkState State => (LinkState)Native.lablink_state(H);

    /// <summary>The largest packet the transport carries (BLE: the negotiated MTU minus 3).</summary>
    public void SetPacketSize(int size) => Native.lablink_set_packet_size(H, (uint)size);

    private static void Check(int rc, byte[] err)
    {
        if (rc < 0) throw new LabLinkException(Err(err));
    }

    /// <summary>Receiver: the transport is connected; say hello.</summary>
    public void Start()
    {
        var err = new byte[ErrCap];
        Check(Native.lablink_start(H, Now, err, ErrCap), err);
    }

    /// <summary>A packet arrived from the other side.</summary>
    public void Feed(byte[] packet) => Native.lablink_feed(H, packet, (nuint)packet.Length, Now);

    /// <summary>Time passed: closes the session if it expired or went quiet. Call about once a second.</summary>
    public void Tick() => Native.lablink_tick(H, Now);

    /// <summary>Sender: send one message (YAML text). Its answer arrives as <see cref="ReplyReceived"/>.</summary>
    public void Send(string text)
    {
        var data = Encoding.UTF8.GetBytes(text);
        var err = new byte[ErrCap];
        Check(Native.lablink_send(H, data, (nuint)data.Length, err, ErrCap), err);
    }

    /// <summary>Receiver: answer the message just received.</summary>
    public void Reply(bool accepted, string note = "")
    {
        var err = new byte[ErrCap];
        Check(Native.lablink_reply(H, accepted ? 1 : 0, Z(note), err, ErrCap), err);
    }

    /// <summary>End the session and tell the other side (send what <see cref="Outputs"/> then gives).</summary>
    public void Close() => Native.lablink_close(H);

    /// <summary>The packets waiting to be sent, in order.</summary>
    public IEnumerable<byte[]> Outputs()
    {
        int n;
        while ((n = Native.lablink_output_size(H)) >= 0)
        {
            var buf = new byte[Math.Max(n, 1)];
            Native.lablink_next_output(H, buf, (nuint)n);
            yield return buf.AsSpan(0, n).ToArray();
        }
    }

    /// <summary>What happened since the last call.</summary>
    public IEnumerable<LinkEvent> Events()
    {
        int n;
        while ((n = Native.lablink_event_size(H)) >= 0)
        {
            var buf = new byte[Math.Max(n, 1)];
            Native.lablink_next_event(H, out var kind, out var flag, buf, (nuint)n);
            var text = Encoding.UTF8.GetString(buf, 0, n);
            yield return kind switch
            {
                1 => new Connected(),
                2 => new MessageReceived(text),
                3 => new ReplyReceived(flag == 1, text),
                _ => new Closed(flag >= 0 && flag < Reasons.Length ? Reasons[flag] : "protocol error"),
            };
        }
    }

    /// <summary>Carry every waiting packet from each session to the other until nothing moves:
    /// an in-memory link, for tests and examples. Returns how many packets crossed.</summary>
    public static int Pump(Session a, Session b)
    {
        var n = 0;
        for (var moved = true; moved;)
        {
            moved = false;
            foreach (var (src, dst) in new[] { (a, b), (b, a) })
                foreach (var p in src.Outputs().ToList())
                {
                    dst.Feed(p);
                    n++;
                    moved = true;
                }
        }
        return n;
    }

    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _h, IntPtr.Zero);
        if (h != IntPtr.Zero) Native.lablink_free(h);
        GC.SuppressFinalize(this);
    }

    ~Session() => Dispose();
}
