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
/// before touching the screen.</summary>
public sealed class AndroidSender : Java.Lang.Object
{
    private static readonly Java.Util.UUID Cccd = Java.Util.UUID.FromString("00002902-0000-1000-8000-00805f9b34fb")!;
    private readonly Context _context;
    private readonly Session _session;
    private readonly object _gate = new();
    private readonly Queue<byte[]> _toSend = new();
    private BluetoothManager? _manager;
    private BluetoothGattServer? _server;
    private BluetoothGattCharacteristic? _notify;
    private BluetoothLeAdvertiser? _advertiser;
    private Advertising? _advertising;
    private BluetoothDevice? _peer;
    private bool _subscribed, _sending, _over;
    private System.Threading.Timer? _timer;

    public event Action? Connected;
    public event Action<bool, string>? Reply;
    /// <summary>The session is over: done, expired, idle, bad proof, protocol error.</summary>
    public event Action<string>? Closed;

    public AndroidSender(Context context, Session session)
    {
        _context = context;
        _session = session;
    }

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

        _session.SetPacketSize(20);  // until the desktop asks for a larger MTU
        _server = _manager!.OpenGattServer(_context, new Server(this)) ?? throw new InvalidOperationException("The Bluetooth service could not be opened.");
        _server.AddService(service);

        var settings = new AdvertiseSettings.Builder()
            .SetAdvertiseMode(AdvertiseMode.LowLatency)!.SetConnectable(true)!.SetTimeout(0)!.Build();
        var data = new AdvertiseData.Builder()
            .SetIncludeDeviceName(false)!.AddServiceUuid(new ParcelUuid(serviceId))!.Build();
        _advertising = new Advertising(this);
        _advertiser.StartAdvertising(settings, data, _advertising);
        _timer = new System.Threading.Timer(_ => { lock (_gate) { if (!_over) { _session.Tick(); Drain(); } } }, null, 1000, 1000);
    }

    /// <summary>Send one message (YAML text); its answer arrives as <see cref="Reply"/>.</summary>
    public void Send(string text)
    {
        lock (_gate) { _session.Send(text); Drain(); }
    }

    /// <summary>End the session and tell the desktop.</summary>
    public void Close()
    {
        lock (_gate) { _session.Close(); Drain(); }
    }

    // under _gate: raise the session's events and push its packets
    private void Drain()
    {
        foreach (var p in _session.Outputs()) _toSend.Enqueue(p);
        Pump();
        foreach (var e in _session.Events().ToList())
        {
            switch (e)
            {
                case LabLink.Connected: ThreadPool.QueueUserWorkItem(_ => Connected?.Invoke()); break;
                case ReplyReceived r: ThreadPool.QueueUserWorkItem(_ => Reply?.Invoke(r.Accepted, r.Note)); break;
                case LabLink.Closed c:
                    _over = true;
                    ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(300); Stop(); Closed?.Invoke(c.Reason); });
                    break;
            }
        }
    }

    // under _gate: one notification at a time; the next goes when Android says this one left
    private void Pump()
    {
        if (_sending || !_subscribed || _peer is null || _server is null || _notify is null || _toSend.Count == 0) return;
        var packet = _toSend.Dequeue();
        _sending = true;
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu)
            _server.NotifyCharacteristicChanged(_peer, _notify, false, packet);
        else
        {
#pragma warning disable CA1422
            _notify.SetValue(packet);
            _server.NotifyCharacteristicChanged(_peer, _notify, false);
#pragma warning restore CA1422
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
        if (disposing) { _over = true; Stop(); _session.Dispose(); }
        base.Dispose(disposing);
    }

    private sealed class Advertising(AndroidSender owner) : AdvertiseCallback
    {
        public override void OnStartFailure(AdvertiseFailure errorCode)
        {
            owner._over = true;
            owner.Stop();
            owner.Closed?.Invoke($"the phone could not advertise ({errorCode})");
        }
    }

    private sealed class Server(AndroidSender owner) : BluetoothGattServerCallback
    {
        public override void OnConnectionStateChange(BluetoothDevice? device, ProfileState status, ProfileState newState)
        {
            lock (owner._gate)
            {
                if (newState == ProfileState.Connected && owner._peer is null) owner._peer = device;
                else if (newState == ProfileState.Disconnected && device is not null && device.Equals(owner._peer) && !owner._over)
                {
                    owner._session.Close();
                    owner.Drain();
                }
            }
        }

        public override void OnMtuChanged(BluetoothDevice? device, int mtu)
        {
            lock (owner._gate) owner._session.SetPacketSize(Math.Max(20, mtu - 3));
        }

        public override void OnDescriptorWriteRequest(BluetoothDevice? device, int requestId, BluetoothGattDescriptor? descriptor,
            bool preparedWrite, bool responseNeeded, int offset, byte[]? value)
        {
            if (responseNeeded) owner._server?.SendResponse(device, requestId, GattStatus.Success, offset, value);
            lock (owner._gate)
            {
                owner._subscribed = value is { Length: > 0 } && value[0] != 0;
                owner.Pump();
            }
        }

        public override void OnCharacteristicWriteRequest(BluetoothDevice? device, int requestId, BluetoothGattCharacteristic? characteristic,
            bool preparedWrite, bool responseNeeded, int offset, byte[]? value)
        {
            // packets fit one write (the desktop keeps them under the MTU): long writes are refused
            var ok = !preparedWrite && offset == 0 && value is not null && device is not null && device.Equals(owner._peer);
            if (responseNeeded) owner._server?.SendResponse(device, requestId, ok ? GattStatus.Success : GattStatus.RequestNotSupported, offset, null);
            if (!ok) return;
            lock (owner._gate)
            {
                owner._session.Feed(value!);
                owner.Drain();
            }
        }

        public override void OnNotificationSent(BluetoothDevice? device, GattStatus status)
        {
            lock (owner._gate)
            {
                owner._sending = false;
                owner.Pump();
            }
        }
    }
}
