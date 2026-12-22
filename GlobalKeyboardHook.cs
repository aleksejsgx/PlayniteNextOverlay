using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public class GlobalKeyboardHook : IDisposable
{
    private LowLevelKeyboardProc _proc;
    private IntPtr _hookID = IntPtr.Zero;

    public event Action<Keys, bool> KeyPressed;

    /// <summary>
    /// Optional fast synchronous filter called on key down: (key, altPressed, shiftPressed) -> true to swallow the key
    /// so it does not reach the foreground game window. Must never block or call Dispatcher.Invoke synchronously.
    /// </summary>
    public Func<Keys, bool, bool, bool> KeyFilter;

    public GlobalKeyboardHook()
    {
        _proc = HookCallback;
        _hookID = SetHook(_proc);
    }

    public void Dispose()
    {
        if (_hookID != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookID);
            _hookID = IntPtr.Zero;
        }
    }

    private IntPtr SetHook(LowLevelKeyboardProc proc)
    {
        using (var curProcess = System.Diagnostics.Process.GetCurrentProcess())
        using (var curModule = curProcess.MainModule)
        {
            return SetWindowsHookEx(WH_KEYBOARD_LL, proc, GetModuleHandle(curModule.ModuleName), 0);
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN))
        {
            int vkCode = Marshal.ReadInt32(lParam);
            var key = (Keys)vkCode;
            var mods = Control.ModifierKeys;
            bool altPressed = (mods & Keys.Alt) == Keys.Alt;
            bool shiftPressed = (mods & Keys.Shift) == Keys.Shift;

            var filter = KeyFilter;
            if (filter != null)
            {
                try
                {
                    if (filter(key, altPressed, shiftPressed))
                        return (IntPtr)1;
                }
                catch
                {
                }
            }

            KeyPressed?.Invoke(key, altPressed);
        }

        return CallNextHookEx(_hookID, nCode, wParam, lParam);
    }

    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);
}
