using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Devlight;

// A hidden top-level native window receives broadcasts; message-only windows do not.
internal sealed class DisplayEventWindow : NativeWindow, IDisposable
{
    internal static readonly Guid SessionDisplayStatus = new("2b84c20e-ad23-4ddf-93db-05ffbd7efca5");
    private static readonly Guid MonitorInterface = new("e6f07b5f-ee97-4a90-b076-33f57bf4eaa7");
    private IntPtr _powerRegistration;
    private IntPtr _deviceRegistration;
    private System.Windows.Forms.Timer? _sessionRetry;
    private bool _sessionRegistered;
    private bool _disposed;
    internal event Action<string>? AvailabilityChanged;

    internal DisplayEventWindow()
    {
        CreateHandle(new CreateParams { Caption = "Devlight display events" });
        var powerGuid = SessionDisplayStatus;
        _powerRegistration = NativeMethods.RegisterPowerSettingNotification(Handle, ref powerGuid, 0);
        if (_powerRegistration == IntPtr.Zero) LogNative("RegisterPowerSettingNotification");
        var filter = new NativeMethods.DeviceInterfaceFilter
        {
            Size = (uint)Marshal.SizeOf<NativeMethods.DeviceInterfaceFilter>(), DeviceType = 5, ClassGuid = MonitorInterface
        };
        _deviceRegistration = NativeMethods.RegisterDeviceNotification(Handle, ref filter, 0);
        if (_deviceRegistration == IntPtr.Zero) LogNative("RegisterDeviceNotification");

        if (!RegisterSession())
        {
            // The session service can still be starting when Devlight launches at login.
            _sessionRetry = new System.Windows.Forms.Timer { Interval = 30_000 };
            int attemptsRemaining = 4;
            _sessionRetry.Tick += (_, _) =>
            {
                if (RegisterSession() || --attemptsRemaining == 0) StopSessionRetry();
            };
            _sessionRetry.Start();
        }
    }

    protected override void WndProc(ref Message message)
    {
        string? trigger = message.Msg == 0x007E ? "Windows display change" : null;
        if (message.Msg == 0x0219) // WM_DEVICECHANGE: topology/monitor device arrival or removal
        {
            long kind = message.WParam.ToInt64();
            if (kind == 0x0007) trigger = "Windows device topology change";
            if (kind is 0x8000 or 0x8004 && message.LParam != IntPtr.Zero
                && Marshal.ReadInt32(message.LParam) >= 28 && Marshal.ReadInt32(message.LParam, 4) == 5
                && Marshal.PtrToStructure<Guid>(IntPtr.Add(message.LParam, 12)) == MonitorInterface)
                trigger = kind == 0x8000 ? "Windows monitor arrival" : "Windows monitor removal";
        }
        if (message.Msg == 0x0218) // WM_POWERBROADCAST
        {
            long kind = message.WParam.ToInt64();
            if (kind is 0x0006 or 0x0007 or 0x0012) trigger = "Windows resume";
            if (kind == 0x8013 && message.LParam != IntPtr.Zero
                && Marshal.PtrToStructure<Guid>(message.LParam) == SessionDisplayStatus
                && Marshal.ReadInt32(message.LParam, 16) == 4 && Marshal.ReadInt32(message.LParam, 20) == 1)
                trigger = "Windows session display on";
        }
        if (message.Msg == 0x02B1) // WM_WTSSESSION_CHANGE
            trigger = message.WParam.ToInt64() switch
            {
                0x0001 => "Windows console connect",
                0x0005 => "Windows session logon",
                0x0008 => "Windows session unlock",
                _ => null
            };
        if (trigger is not null && !_disposed) AvailabilityChanged?.Invoke(trigger);
        base.WndProc(ref message);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        AvailabilityChanged = null;
        StopSessionRetry();
        if (_sessionRegistered && !NativeMethods.WTSUnRegisterSessionNotification(Handle))
            LogNative("WTSUnRegisterSessionNotification");
        if (_powerRegistration != IntPtr.Zero && !NativeMethods.UnregisterPowerSettingNotification(_powerRegistration))
            LogNative("UnregisterPowerSettingNotification");
        if (_deviceRegistration != IntPtr.Zero && !NativeMethods.UnregisterDeviceNotification(_deviceRegistration))
            LogNative("UnregisterDeviceNotification");
        DestroyHandle();
    }

    private bool RegisterSession()
    {
        _sessionRegistered = NativeMethods.WTSRegisterSessionNotification(Handle, 0); // NOTIFY_FOR_THIS_SESSION
        if (!_sessionRegistered) LogNative("WTSRegisterSessionNotification");
        return _sessionRegistered;
    }

    private void StopSessionRetry()
    {
        _sessionRetry?.Dispose();
        _sessionRetry = null;
    }

    private static void LogNative(string operation)
    {
        int error = Marshal.GetLastWin32Error();
        _ = Task.Run(() => RecoveryLog.Write($"{operation}: 0x{error:X8} {new Win32Exception(error).Message}"));
    }
}
