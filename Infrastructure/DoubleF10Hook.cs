using System.Runtime.InteropServices;

namespace RouteMapper.Infrastructure;

public class DoubleF10Hook : IDisposable
{
    private readonly NativeMethods.LowLevelKeyboardProc _proc;
    private IntPtr _hookId = IntPtr.Zero;

    private bool _f10Down;
    private bool _suppressNextUp;
    private long _firstDownTicks;
    private const int ThresholdMs = 450;

    public event Action? DoubleF10Pressed;
    public bool IsActive => _hookId != IntPtr.Zero;

    public DoubleF10Hook()
    {
        _proc = HookCallback;
    }

    public bool Start()
    {
        if (_hookId != IntPtr.Zero) return true;

        // نکته مهم: برای WH_KEYBOARD_LL در WinExe/SingleFile باید null پاس داده شود
        IntPtr hMod = NativeMethods.GetModuleHandle(null);
        _hookId = NativeMethods.SetWindowsHookEx(
            NativeMethods.WH_KEYBOARD_LL, _proc, hMod, 0);

        return _hookId != IntPtr.Zero;
    }

    public void Stop()
    {
        if (_hookId != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }
        _f10Down = false;
        _suppressNextUp = false;
        _firstDownTicks = 0;
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var kb = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
            if (kb.vkCode == NativeMethods.VK_F10)
            {
                int msg = wParam.ToInt32();
                bool isDown = msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN;
                bool isUp = msg == NativeMethods.WM_KEYUP || msg == NativeMethods.WM_SYSKEYUP;

                if (isDown)
                {
                    if (_f10Down)
                        return NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);

                    _f10Down = true;
                    long now = Environment.TickCount64;

                    if (_firstDownTicks > 0 && (now - _firstDownTicks) <= ThresholdMs)
                    {
                        _firstDownTicks = 0;
                        _suppressNextUp = true;
                        DoubleF10Pressed?.Invoke();
                        return (IntPtr)1;
                    }
                    else
                    {
                        _firstDownTicks = now;
                    }
                }
                else if (isUp)
                {
                    _f10Down = false;
                    if (_suppressNextUp)
                    {
                        _suppressNextUp = false;
                        return (IntPtr)1;
                    }
                    if (_firstDownTicks > 0 &&
                        (Environment.TickCount64 - _firstDownTicks) > ThresholdMs)
                    {
                        _firstDownTicks = 0;
                    }
                }
            }
        }

        return NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    public void Dispose() => Stop();
}