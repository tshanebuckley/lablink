using Android.Bluetooth;
using Android.Bluetooth.LE;
using Android.Content;
using Android.OS;

namespace LabLink.Maui;

/// <summary>The phone's side of a session over Bluetooth LE: after the QR code is scanned it
/// advertises the session's service, and the desktop connects, writes to one characteristic
/// and is notified on the other.
/// <code>
/// using var link = new AndroidSender(context, Session.Sender(qrText));
/// link.Connected += () => link.Send(document.Text());
/// link.Reply += (accepted, note) => { show(note); link.Close(); };
/// link.Closed += reason => ...;
/// link.Start();
/// </code>
/// The app needs BLUETOOTH_ADVERTISE and BLUETOOTH_CONNECT in its manifest, granted at run
/// time (Android 12 and later). Events are raised on a Bluetooth thread: go to the main thread
/// before touching the screen.
///
/// <para><b>Which device is the desktop.</b> Android reports every Bluetooth LE connection of the
/// phone to its GATT server, the app's own (a printer, a watch) included, and any nearby device
/// could subscribe to the advertised service. So no device is trusted for connecting, subscribing
/// or writing first: each device that writes gets a handshake of its own (a session made from the
/// same QR code), and the desktop is the device that completes it, i.e. proves it holds the code's
/// key. The other devices' attempts are dropped without ending the link; from then on only that
/// device is served. <see cref="Log"/> tells each Bluetooth step, for an app's own log.</para></summary>
public sealed class AndroidSender : Java.Lang.Object
{
    private static readonly Java.Util.UUID Cccd = Java.Util.UUID.FromString("00002902-0000-1000-8000-00805f9b34fb")!;
    private readonly Context _context;
    private readonly Session _session;   // the app's session: its clock until a desktop has proved the key
    private readonly string _qr;         // to give each device that writes a handshake of its own
    private readonly object _gate = new();
    private readonly Dictionary<string, Peer> _trying = new();   // devices in a handshake, by address
    private readonly Dictionary<string, int> _mtu = new();

    /// <summary>The packet a notification can carry: the MTU less its 3-byte header, and never more
    /// than 509 bytes. An attribute's value is at most 512 bytes whatever the MTU, and Android refuses
    /// a longer notification (an MTU of 517, usual with Windows, would give 514).</summary>
    internal static int PacketSize(int mtu) => Math.Clamp(mtu - 3, 20, 509);
    private Peer? _desktop;              // the device that proved the key
    private BluetoothManager? _manager;
    private BluetoothGattServer? _server;
    private BluetoothGattCharacteristic? _notify;
    private BluetoothLeAdvertiser? _advertiser;
    private Advertising? _advertising;
    private bool _sending, _over;
    private DateTime _sendingSince;
    private System.Threading.Timer? _timer;

    /// <summary>One device talking to the phone's service, with its own handshake.</summary>
    private sealed class Peer(BluetoothDevice device, Session session)
    {
        public readonly BluetoothDevice Device = device;
        public readonly Session Session = session;
        public readonly Queue<byte[]> ToSend = new();
        public byte[]? Retry;        // a notification Android didn't take: sent again first
        public bool Subscribed;
        public string Address => Device.Address ?? "?";
    }

    public event Action? Connected;
    public event Action<bool, string>? Reply;
    /// <summary>The session is over: done, expired, idle, bad proof, protocol error.</summary>
    public event Action<string>? Closed;
    /// <summary>What happens over Bluetooth, step by step (connections, handshakes, packets,
    /// refusals), for the app's log. Raised on Bluetooth threads; not needed to run the link.</summary>
    public event Action<string>? Log;

    public AndroidSender(Context context, Session session)
    {
        _context = context;
        _session = session;
        _qr = session.QrText;
    }

    private void Say(string text)
    {
        try { Log?.Invoke(text); } catch (Exception) { }
    }

    private static string Name(BluetoothDevice? d) => d?.Address ?? "?";

    /// <summary>Open the service and start advertising it. Throws if Bluetooth is off or the
    /// phone cannot advertise.</summary>
    public void Start()
    {
        _manager = (BluetoothManager?)_context.GetSystemService(Context.BluetoothService);
        var adapter = _manager?.Adapter;
        if (adapter is null || !adapter.IsEnabled) throw new InvalidOperationException("Bluetooth is off.");
        _advertiser = adapter.BluetoothLeAdvertiser ?? throw new InvalidOperationException("This phone cannot advertise over Bluetooth LE.");

        var serviceId = Java.Util.UUID.FromString(_session.ServiceUuid.ToString())!;
        var service = new BluetoothGattService(serviceId, GattServiceType.Primary);
        var write = new BluetoothGattCharacteristic(Java.Util.UUID.FromString(Session.ToSenderCharacteristic.ToString()),
            GattProperty.Write, GattPermission.Write);
        _notify = new BluetoothGattCharacteristic(Java.Util.UUID.FromString(Session.ToReceiverCharacteristic.ToString()),
            GattProperty.Notify, GattPermission.Read);
        _notify.AddDescriptor(new BluetoothGattDescriptor(Cccd, GattDescriptorPermission.Read | GattDescriptorPermission.Write));
        service.AddCharacteristic(write);
        service.AddCharacteristic(_notify);

        _server = _manager!.OpenGattServer(_context, new Server(this)) ?? throw new InvalidOperationException("The Bluetooth service could not be opened.");
        if (!_server.AddService(service)) throw new InvalidOperationException("The Bluetooth service could not be added.");
        Say($"GATT server open; service {serviceId} being added.");

        var settings = new AdvertiseSettings.Builder()
            .SetAdvertiseMode(AdvertiseMode.LowLatency)!.SetConnectable(true)!.SetTimeout(0)!.Build();
        var data = new AdvertiseData.Builder()
            .SetIncludeDeviceName(false)!.AddServiceUuid(new ParcelUuid(serviceId))!.Build();
        _advertising = new Advertising(this);
        _advertiser.StartAdvertising(settings, data, _advertising);
        _timer = new System.Threading.Timer(_ => Tick(), null, 1000, 1000);
    }

    /// <summary>Send one message (YAML text); its answer arrives as <see cref="Reply"/>.</summary>
    public void Send(string text)
    {
        lock (_gate)
        {
            var desktop = _desktop ?? throw new InvalidOperationException("No desktop is connected yet.");
            desktop.Session.Send(text);
            Drain(desktop);
        }
    }

    /// <summary>End the session and tell the desktop.</summary>
    public void Close()
    {
        lock (_gate)
        {
            if (_desktop is { } desktop) { desktop.Session.Close(); Drain(desktop); }
            else { _session.Close(); DrainApp(); }
        }
    }

    private void Tick()
    {
        lock (_gate)
        {
            if (_over) return;
            if (_sending && DateTime.UtcNow - _sendingSince > TimeSpan.FromSeconds(2))
            {
                Say("No word that the last notification left: going on.");
                _sending = false;
            }
            if (_desktop is { } desktop) { desktop.Session.Tick(); Drain(desktop); return; }
            _session.Tick();   // the code's lifetime
            DrainApp();
            foreach (var p in _trying.Values.ToList()) { p.Session.Tick(); Drain(p); }
            Pump();
        }
    }

    // under _gate, before a desktop proved the key: the app's session only ends (expired, closed)
    private void DrainApp()
    {
        foreach (var _ in _session.Outputs()) { }   // (a goodbye with nobody to tell)
        foreach (var e in _session.Events().ToList())
            if (e is LabLink.Closed c) End(c.Reason);
    }

    // under _gate: a device's packets to send, and what its handshake or session did
    private void Drain(Peer p)
    {
        foreach (var packet in p.Session.Outputs()) p.ToSend.Enqueue(packet);
        foreach (var e in p.Session.Events().ToList())
        {
            if (!ReferenceEquals(p, _desktop))
            {
                switch (e)
                {
                    case LabLink.Connected:
                        _desktop = p;
                        _trying.Remove(p.Address);
                        foreach (var other in _trying.Values) { Say($"{other.Address} dropped: {p.Address} proved the key first."); other.Session.Dispose(); }
                        _trying.Clear();
                        Say($"Handshake done with {p.Address}: it is the desktop.");
                        ThreadPool.QueueUserWorkItem(_ => Connected?.Invoke());
                        break;
                    case LabLink.Closed c:
                        // a device that did not prove the key (or broke the protocol): only its attempt ends
                        Say($"Handshake with {p.Address} failed ({c.Reason}): ignored, still waiting for the desktop.");
                        _trying.Remove(p.Address);
                        p.ToSend.Clear();
                        p.Session.Dispose();
                        return;
                }
                continue;
            }
            switch (e)
            {
                case ReplyReceived r: ThreadPool.QueueUserWorkItem(_ => Reply?.Invoke(r.Accepted, r.Note)); break;
                case LabLink.Closed c: End(c.Reason); break;
            }
        }
        Pump();
    }

    // under _gate: the link is over; the last packets (a goodbye) still go out
    private void End(string reason)
    {
        if (_over) return;
        _over = true;
        Say("Link closed: " + reason + ".");
        Pump();
        ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(300); Stop(); Closed?.Invoke(reason); });
    }

    // under _gate: one notification at a time; the next goes when Android says this one left.
    // A notification Android doesn't take (busy, not ready) is kept and tried again on the next tick.
    private void Pump()
    {
        if (_sending || _server is null || _notify is null) return;
        var p = _desktop is not null
            ? (_desktop.Subscribed && (_desktop.Retry is not null || _desktop.ToSend.Count > 0) ? _desktop : null)
            : _trying.Values.FirstOrDefault(t => t.Subscribed && (t.Retry is not null || t.ToSend.Count > 0));
        if (p is null) return;
        var packet = p.Retry ?? p.ToSend.Dequeue();
        p.Retry = null;
        bool ok;
        try
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu)
                ok = _server.NotifyCharacteristicChanged(p.Device, _notify, false, packet) == 0; // BluetoothStatusCodes.SUCCESS
            else
            {
#pragma warning disable CA1422
                _notify.SetValue(packet);
                ok = _server.NotifyCharacteristicChanged(p.Device, _notify, false);
#pragma warning restore CA1422
            }
        }
        catch (Exception e) { Say("Notification failed: " + e.Message); ok = false; }
        if (ok)
        {
            _sending = true;
            _sendingSince = DateTime.UtcNow;
            Say($"Sent {packet.Length} bytes to {p.Address} (packet type {packet[0]}).");
        }
        else
        {
            p.Retry = packet;
            Say($"Android did not take a {packet.Length}-byte notification to {p.Address}; trying again shortly.");
        }
    }

    private void Stop()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
            try { if (_advertising is not null) _advertiser?.StopAdvertising(_advertising); } catch (Exception) { }
            try { _server?.Close(); } catch (Exception) { }
            _server = null;
            _advertising = null;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _over = true;
            Stop();
            lock (_gate)
            {
                foreach (var p in _trying.Values) p.Session.Dispose();
                _trying.Clear();
                _desktop?.Session.Dispose();
                _session.Dispose();
            }
        }
        base.Dispose(disposing);
    }

    // under _gate: the device's own handshake, made when it first subscribes or writes; null when
    // it isn't served (a desktop already proved the key, or the code expired)
    private Peer? PeerFor(BluetoothDevice? device)
    {
        if (device is null || _over) return null;
        if (_desktop is not null) return device.Equals(_desktop.Device) ? _desktop : null;
        var address = device.Address ?? "?";
        if (_trying.TryGetValue(address, out var p)) return p;
        Session s;
        try { s = Session.Sender(_qr); }
        catch (Exception e) { Say($"No handshake for {address}: {e.Message}"); return null; }
        s.SetPacketSize(_mtu.TryGetValue(address, out var mtu) ? PacketSize(mtu) : 20);
        p = new Peer(device, s);
        _trying[address] = p;
        Say($"{address} is trying the link: handshake started.");
        return p;
    }

    private sealed class Advertising(AndroidSender owner) : AdvertiseCallback
    {
        public override void OnStartSuccess(AdvertiseSettings? settingsInEffect) => owner.Say("Advertising started.");

        public override void OnStartFailure(AdvertiseFailure errorCode)
        {
            owner.Say($"Advertising failed: {errorCode}.");
            lock (owner._gate) owner._over = true;
            owner.Stop();
            owner.Closed?.Invoke($"the phone could not advertise ({errorCode})");
        }
    }

    private sealed class Server(AndroidSender owner) : BluetoothGattServerCallback
    {
        public override void OnServiceAdded(GattStatus status, BluetoothGattService? service) =>
            owner.Say(status == GattStatus.Success ? "Service added." : $"Adding the service failed: {status}.");

        public override void OnConnectionStateChange(BluetoothDevice? device, ProfileState status, ProfileState newState)
        {
            var what = newState switch { ProfileState.Connected => "connection", ProfileState.Disconnected => "disconnection", _ => newState.ToString() };
            owner.Say($"Bluetooth LE {what}: {Name(device)} (status {status}).");
            if (newState != ProfileState.Disconnected || device is null) return;
            lock (owner._gate)
            {
                if (owner._desktop is { } desktop && device.Equals(desktop.Device) && !owner._over)
                {
                    owner.Say("The desktop disconnected: the link ends.");
                    desktop.Session.Close();
                    owner.Drain(desktop);
                }
                else if (owner._trying.Remove(device.Address ?? "?", out var p))
                {
                    owner.Say($"{p.Address} left before proving the key.");
                    p.Session.Dispose();
                }
            }
        }

        public override void OnMtuChanged(BluetoothDevice? device, int mtu)
        {
            owner.Say($"MTU {mtu} with {Name(device)}.");
            lock (owner._gate)
            {
                owner._mtu[device?.Address ?? "?"] = mtu;
                var p = owner._desktop is { } d && device is not null && device.Equals(d.Device) ? d
                    : owner._trying.GetValueOrDefault(device?.Address ?? "?");
                p?.Session.SetPacketSize(PacketSize(mtu));
            }
        }

        public override void OnDescriptorWriteRequest(BluetoothDevice? device, int requestId, BluetoothGattDescriptor? descriptor,
            bool preparedWrite, bool responseNeeded, int offset, byte[]? value)
        {
            Peer? p;
            lock (owner._gate) p = owner.PeerFor(device);
            if (responseNeeded) owner._server?.SendResponse(device, requestId, p is not null ? GattStatus.Success : GattStatus.RequestNotSupported, offset, value);
            if (p is null) { owner.Say($"Subscription from {Name(device)} refused (another device is the desktop)."); return; }
            lock (owner._gate)
            {
                p.Subscribed = value is { Length: > 0 } && value[0] != 0;
                owner.Say($"{p.Address} {(p.Subscribed ? "subscribed to" : "unsubscribed from")} notifications.");
                owner.Pump();
            }
        }

        public override void OnCharacteristicWriteRequest(BluetoothDevice? device, int requestId, BluetoothGattCharacteristic? characteristic,
            bool preparedWrite, bool responseNeeded, int offset, byte[]? value)
        {
            // packets fit one write (the desktop keeps them under the MTU): long writes are refused
            Peer? p = null;
            if (!preparedWrite && offset == 0 && value is { Length: > 0 })
                lock (owner._gate) p = owner.PeerFor(device);
            if (responseNeeded) owner._server?.SendResponse(device, requestId, p is not null ? GattStatus.Success : GattStatus.RequestNotSupported, offset, null);
            if (p is null)
            {
                owner.Say($"Write from {Name(device)} refused ({(preparedWrite || offset != 0 ? "a long write" : "another device is the desktop")}).");
                return;
            }
            owner.Say($"Received {value!.Length} bytes from {p.Address} (packet type {value[0]}).");
            lock (owner._gate)
            {
                p.Session.Feed(value!);
                owner.Drain(p);
            }
        }

        public override void OnNotificationSent(BluetoothDevice? device, GattStatus status)
        {
            if (status != GattStatus.Success) owner.Say($"A notification to {Name(device)} ended with {status}.");
            lock (owner._gate)
            {
                owner._sending = false;
                owner.Pump();
            }
        }
    }
}
