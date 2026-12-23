using System.Runtime.InteropServices;

namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// Tells when the screen goes off and on (<c>GUID_CONSOLE_DISPLAY_STATE</c>).
/// Modern Standby, in which Windows freezes programs, begins with the screen
/// going off.
/// </summary>
internal sealed class DisplayState : IDisposable
{
    private readonly Action<bool> _changed;
    private readonly Notified _notified; // kept: Windows calls it
    private IntPtr _registration;

    private DisplayState(Action<bool> changed) => (_changed, _notified) = (changed, OnNotified);

    private delegate int Notified(IntPtr context, int type, IntPtr setting);

    /// <summary>
    /// Tells <paramref name="changed"/> now, and whenever the screen goes on
    /// (true; dimmed counts) or off. Null where Windows does not tell.
    /// </summary>
    public static IDisposable? Follow(Action<bool> changed, Action<string>? log)
    {
        var state = new DisplayState(changed);
        var setting = ConsoleDisplayState;
        var subscription = new Subscription { Callback = Marshal.GetFunctionPointerForDelegate(state._notified) };
        var error = PowerSettingRegisterNotification(ref setting, DeviceNotifyCallback, ref subscription, out state._registration);
        if (error != 0)
        {
            log?.Invoke($"Windows does not tell when the screen goes off ({error}).");
            return null;
        }

        return state;
    }

    private int OnNotified(IntPtr context, int type, IntPtr setting)
    {
        // POWERBROADCAST_SETTING: a GUID, the length, and the value.
        if (type == PowerSettingChange && setting != IntPtr.Zero && Marshal.ReadInt32(setting, 16) >= 4)
        {
            _changed(Marshal.ReadInt32(setting, 20) != 0);
        }

        return 0;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _registration, IntPtr.Zero) is var registration && registration != IntPtr.Zero)
        {
            PowerSettingUnregisterNotification(registration);
        }
    }

    private const int DeviceNotifyCallback = 2;
    private const int PowerSettingChange = 0x8013;
    private static readonly Guid ConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    [StructLayout(LayoutKind.Sequential)]
    private struct Subscription
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [DllImport("powrprof.dll")]
    private static extern int PowerSettingRegisterNotification(ref Guid setting, int flags, ref Subscription recipient, out IntPtr registration);

    [DllImport("powrprof.dll")]
    private static extern int PowerSettingUnregisterNotification(IntPtr registration);
}
