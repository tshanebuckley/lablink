using System.Runtime.InteropServices;

namespace LabLink;

/// <summary>The core library's C interface (core/include/lablink.h). The library is "lablink_core"
/// (not "lablink": on Windows that name is this assembly's own, LabLink.dll):
/// lablink_core.dll, liblablink_core.so (Linux, Android) or liblablink_core.dylib, found by the usual rules
/// (beside the app; in an Android app, in its native libraries for each ABI).</summary>
internal static class Native
{
    private const string Lib = "lablink_core";

    [DllImport(Lib)] internal static extern uint lablink_version();
    [DllImport(Lib)] internal static extern void lablink_characteristic(int which, byte[] out16);
    [DllImport(Lib)] internal static extern IntPtr lablink_receiver_new(byte[] app, byte[] kinds, uint ttl, ulong now, byte[] err, nuint errCap);
    [DllImport(Lib)] internal static extern IntPtr lablink_sender_new(byte[] qr, ulong now, byte[] err, nuint errCap);
    [DllImport(Lib)] internal static extern void lablink_free(IntPtr h);
    [DllImport(Lib)] internal static extern int lablink_text(IntPtr h, int what, byte[] buf, nuint cap);
    [DllImport(Lib)] internal static extern void lablink_service_uuid(IntPtr h, byte[] out16);
    [DllImport(Lib)] internal static extern ulong lablink_expires(IntPtr h);
    [DllImport(Lib)] internal static extern int lablink_state(IntPtr h);
    [DllImport(Lib)] internal static extern void lablink_set_packet_size(IntPtr h, uint size);
    [DllImport(Lib)] internal static extern int lablink_start(IntPtr h, ulong now, byte[] err, nuint errCap);
    [DllImport(Lib)] internal static extern void lablink_feed(IntPtr h, byte[] packet, nuint len, ulong now);
    [DllImport(Lib)] internal static extern void lablink_tick(IntPtr h, ulong now);
    [DllImport(Lib)] internal static extern int lablink_send(IntPtr h, byte[] message, nuint len, byte[] err, nuint errCap);
    [DllImport(Lib)] internal static extern int lablink_reply(IntPtr h, int accepted, byte[] note, byte[] err, nuint errCap);
    [DllImport(Lib)] internal static extern void lablink_close(IntPtr h);
    [DllImport(Lib)] internal static extern int lablink_output_size(IntPtr h);
    [DllImport(Lib)] internal static extern int lablink_next_output(IntPtr h, byte[] buf, nuint cap);
    [DllImport(Lib)] internal static extern int lablink_event_size(IntPtr h);
    [DllImport(Lib)] internal static extern int lablink_next_event(IntPtr h, out int kind, out int flag, byte[] buf, nuint cap);
}
